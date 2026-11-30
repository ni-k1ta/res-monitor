using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ResMonitor.Services;

internal static class Native
{
    // ---------- CPU ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    public static bool TryGetCpuTimes(out ulong idle, out ulong kernel, out ulong user)
    {
        if (GetSystemTimes(out var i, out var k, out var u))
        {
            idle = i.Value;
            kernel = k.Value;
            user = u.Value;
            return true;
        }

        idle = kernel = user = 0;
        return false;
    }

    // ---------- RAM ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static bool TryGetMemory(out ulong totalBytes, out ulong availableBytes, out double loadPercent)
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            totalBytes = status.ullTotalPhys;
            availableBytes = status.ullAvailPhys;
            loadPercent = status.dwMemoryLoad;
            return true;
        }

        totalBytes = availableBytes = 0;
        loadPercent = 0;
        return false;
    }

    // ---------- Windows services ----------

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const int SC_STATUS_PROCESS_INFO = 0;
    private const int SERVICE_CONTROL_STOP = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel,
        ref SERVICE_STATUS_PROCESS buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartService(IntPtr service, int argCount, string[]? arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, int control, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public static string ServiceStateName(uint state) => state switch
    {
        1 => "Stopped",
        2 => "Starting",
        3 => "Stopping",
        4 => "Running",
        5 => "Resuming",
        6 => "Pausing",
        7 => "Paused",
        _ => "Unknown"
    };

    public static (uint State, uint ProcessId) QueryService(string name)
    {
        var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var service = OpenService(scm, name, SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                var status = new SERVICE_STATUS_PROCESS();
                if (!QueryServiceStatusEx(service, SC_STATUS_PROCESS_INFO, ref status,
                        Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                return (status.dwCurrentState, status.dwProcessId);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static void WithService(string name, uint access, Func<IntPtr, bool> action)
    {
        var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var service = OpenService(scm, name, access);
            if (service == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                if (!action(service))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static void StartServiceByName(string name)
        => WithService(name, SERVICE_START | SERVICE_QUERY_STATUS, h => StartService(h, 0, null));

    public static void StopServiceByName(string name)
        => WithService(name, SERVICE_STOP | SERVICE_QUERY_STATUS, h =>
        {
            var status = new SERVICE_STATUS();
            return ControlService(h, SERVICE_CONTROL_STOP, ref status);
        });

    // ---------- misc ----------

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr handle);
}
