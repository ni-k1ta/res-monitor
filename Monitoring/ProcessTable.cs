using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResMonitor.Monitoring;

/// <summary>
/// Shared snapshot of all processes for the "top processes" lists: one NtQuerySystemInformation call
/// (the source Task Manager uses), no per-process handles, so protected processes are included too.
/// Processes are grouped by image name (all chrome.exe → one "chrome" row). CPU and RAM tiles share
/// the snapshot; it is refreshed at most every <see cref="MinAgeMs"/>.
/// </summary>
internal static class ProcessTable
{
    /// <summary>Cpu: % of the whole machine (all cores). PrivateBytes: private working set, like Task Manager's "Memory".</summary>
    public sealed record App(string Name, int Count, double Cpu, long PrivateBytes);

    public sealed class Snapshot
    {
        public static readonly Snapshot Empty = new(Array.Empty<App>(), new Dictionary<int, string>(), false);

        public Snapshot(IReadOnlyList<App> apps, IReadOnlyDictionary<int, string> names, bool hasCpu)
        {
            Apps = apps;
            Names = names;
            HasCpu = hasCpu;
        }

        public IReadOnlyList<App> Apps { get; }

        /// <summary>pid → name (without .exe).</summary>
        public IReadOnlyDictionary<int, string> Names { get; }

        /// <summary>False on the very first snapshot: CPU needs two samples.</summary>
        public bool HasCpu { get; }
    }

    private const int MinAgeMs = 700;

    private static readonly object Gate = new();
    private static Snapshot _last = Snapshot.Empty;
    private static long _takenAt;
    private static Dictionary<(int Pid, long Created), long> _prevTimes = new();
    private static IntPtr _buffer;
    private static int _bufferSize;

    public static Snapshot Get()
    {
        lock (Gate)
        {
            if (_takenAt != 0 && Stopwatch.GetElapsedTime(_takenAt).TotalMilliseconds < MinAgeMs)
                return _last;

            var now = Stopwatch.GetTimestamp();
            if (!Query())
                return _last;

            var seconds = _takenAt == 0 ? 0 : Stopwatch.GetElapsedTime(_takenAt, now).TotalSeconds;
            _takenAt = now;
            _last = Parse(seconds);
            return _last;
        }
    }

    private static Snapshot Parse(double seconds)
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        var times = new Dictionary<(int, long), long>(_prevTimes.Count + 16);
        var names = new Dictionary<int, string>();
        var apps = new Dictionary<string, (string Name, int Count, double Cpu, long Mem)>(StringComparer.OrdinalIgnoreCase);

        var offset = 0;
        while (true)
        {
            var info = Marshal.PtrToStructure<SYSTEM_PROCESS_INFORMATION>(_buffer + offset);
            var pid = (int)(long)info.UniqueProcessId;

            // pid 0 is the "System Idle Process": its CPU time is idle time.
            if (pid != 0)
            {
                var name = NameOf(info.ImageName);
                names[pid] = name;

                var key = (pid, info.CreateTime);
                var cpuTime = info.UserTime + info.KernelTime; // 100 ns units
                times[key] = cpuTime;

                var cpu = 0d;
                if (seconds > 0 && _prevTimes.TryGetValue(key, out var prev))
                    cpu = Math.Max(0, cpuTime - prev) / 1e7 / seconds / cores * 100.0;

                apps[name] = apps.TryGetValue(name, out var a)
                    ? (a.Name, a.Count + 1, a.Cpu + cpu, a.Mem + info.WorkingSetPrivateSize)
                    : (name, 1, cpu, info.WorkingSetPrivateSize);
            }

            if (info.NextEntryOffset == 0) break;
            offset += (int)info.NextEntryOffset;
            if (offset <= 0 || offset >= _bufferSize) break;
        }

        _prevTimes = times;
        var list = apps.Values
            .Select(a => new App(a.Name, a.Count, Math.Min(100, a.Cpu), a.Mem))
            .ToList();
        return new Snapshot(list, names, seconds > 0);
    }

    private static string NameOf(UNICODE_STRING s)
    {
        if (s.Buffer == IntPtr.Zero || s.Length == 0) return "System";
        var name = Marshal.PtrToStringUni(s.Buffer, s.Length / 2);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static bool Query()
    {
        if (_buffer == IntPtr.Zero)
        {
            _bufferSize = 1024 * 1024;
            _buffer = Marshal.AllocHGlobal(_bufferSize);
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var status = NtQuerySystemInformation(SystemProcessInformation, _buffer, _bufferSize, out var needed);
            if (status == 0) return true;
            if (status != StatusInfoLengthMismatch) return false;

            Marshal.FreeHGlobal(_buffer);
            _bufferSize = Math.Max(_bufferSize * 2, needed + 64 * 1024);
            _buffer = Marshal.AllocHGlobal(_bufferSize);
        }

        return false;
    }

    // --------------------------------------------------------------- interop

    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length; // bytes
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    /// <summary>Leading part of SYSTEM_PROCESS_INFORMATION (winternl.h / ntexapi.h); only these fields are read.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESS_INFORMATION
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public UNICODE_STRING ImageName;
        public int BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public UIntPtr UniqueProcessKey;
        public UIntPtr PeakVirtualSize;
        public UIntPtr VirtualSize;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);
}
