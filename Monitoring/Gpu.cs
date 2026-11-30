using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResMonitor.Monitoring;

/// <summary>
/// Vendor-neutral GPU telemetry (AMD, NVIDIA, Intel) — the same sources Task Manager uses:
/// <list type="bullet">
/// <item>adapters, VRAM size, temperature, fan, power: D3DKMT kernel thunks in gdi32 (WDDM 2.5+ drivers);</item>
/// <item>engine utilization and VRAM usage: "GPU Engine" / "GPU Adapter Memory" performance counters via PDH.</item>
/// </list>
/// </summary>
public static class Gpu
{
    public sealed record Adapter(string Name, uint LuidLow, int LuidHigh, ulong Dedicated, ulong Shared)
    {
        public string Key => $"luid_0x{(uint)LuidHigh:x8}_0x{LuidLow:x8}";
    }

    public sealed record Snapshot(
        Adapter Adapter,
        double? Utilization,
        string? TopEngine,
        ulong? DedicatedUsed,
        ulong? SharedUsed,
        double? TemperatureC,
        uint? FanRpm,
        double? PowerPercent,
        IReadOnlyList<(int Pid, double Util)> Processes);

    private static readonly object Gate = new();
    private static List<Adapter>? _adapters;
    private static string? _initError;

    private static IntPtr _query;
    private static IntPtr _engineCounter;
    private static IntPtr _dedicatedCounter;
    private static IntPtr _sharedCounter;
    private static bool _pdhReady;
    private static long _collectedAt;
    private static Dictionary<string, (double Util, string Engine)> _util = new();
    private static Dictionary<string, double> _dedicated = new();
    private static Dictionary<string, double> _shared = new();
    private static Dictionary<string, (int Pid, double Util)[]> _procUtil = new();

    private static readonly Dictionary<string, uint> Handles = new();

    public static Snapshot Read(string? target)
    {
        lock (Gate)
        {
            EnsureInit();
            if (_adapters is null || _adapters.Count == 0)
                throw new InvalidOperationException(_initError ?? "no GPU found");

            var adapter = Pick(target) ?? throw new InvalidOperationException($"GPU '{target}' not found");

            if (_collectedAt == 0 || Stopwatch.GetElapsedTime(_collectedAt).TotalMilliseconds > 700)
                Collect();

            var key = adapter.Key;
            double? util = null;
            string? engine = null;
            if (_util.TryGetValue(key, out var u))
            {
                util = Math.Clamp(u.Util, 0, 100);
                engine = u.Engine;
            }
            else if (_pdhReady)
            {
                util = 0; // counters work, the adapter is just idle
            }

            ulong? dedicated = _dedicated.TryGetValue(key, out var d) ? (ulong)d : null;
            ulong? shared = _shared.TryGetValue(key, out var s) ? (ulong)s : null;

            double? temp = null;
            uint? fan = null;
            double? power = null;
            if (TryPerfData(adapter, out var perf))
            {
                if (perf.Temperature > 0) temp = perf.Temperature / 10.0;
                if (perf.FanRPM > 0) fan = perf.FanRPM;
                if (perf.Power > 0) power = perf.Power / 10.0;
            }

            var processes = _procUtil.TryGetValue(key, out var p) ? p : Array.Empty<(int, double)>();

            return new Snapshot(adapter, util, engine, dedicated, shared, temp, fan, power, processes);
        }
    }

    private static Adapter? Pick(string? target)
    {
        var list = _adapters!;
        if (!string.IsNullOrWhiteSpace(target))
        {
            if (int.TryParse(target, out var index))
                return index >= 0 && index < list.Count ? list[index] : null;

            return list.FirstOrDefault(a => a.Name.Contains(target.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        // Default: the adapter with the most dedicated memory (the discrete card if there is one).
        return list.OrderByDescending(a => a.Dedicated).ThenByDescending(a => a.Shared).First();
    }

    // ------------------------------------------------------------- adapters

    private static void EnsureInit()
    {
        if (_adapters is not null) return;

        var list = new List<Adapter>();
        try
        {
            var enumArgs = new D3DKMT_ENUMADAPTERS2();
            D3DKMTEnumAdapters2(ref enumArgs); // first call only reports the count
            if (enumArgs.NumAdapters == 0)
                throw new InvalidOperationException("no GPU adapters");

            var itemSize = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
            var buffer = Marshal.AllocHGlobal(itemSize * (int)enumArgs.NumAdapters);
            try
            {
                enumArgs.pAdapters = buffer;
                if (D3DKMTEnumAdapters2(ref enumArgs) != 0)
                    throw new InvalidOperationException("D3DKMTEnumAdapters2 failed");

                var seen = new HashSet<(uint, int)>();
                for (var i = 0; i < enumArgs.NumAdapters; i++)
                {
                    var info = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(buffer + i * itemSize);
                    try
                    {
                        if (!seen.Add((info.AdapterLuid.Low, info.AdapterLuid.High))) continue;

                        var name = QueryAdapterName(info.hAdapter) ?? $"GPU {i}";
                        if (name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)) continue;

                        var segments = new D3DKMT_SEGMENTSIZEINFO();
                        Query(info.hAdapter, KMTQAITYPE_GETSEGMENTSIZE, ref segments);

                        list.Add(new Adapter(name.Trim(), info.AdapterLuid.Low, info.AdapterLuid.High,
                            segments.DedicatedVideoMemorySize, segments.SharedSystemMemorySize));
                    }
                    finally
                    {
                        var close = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                        D3DKMTCloseAdapter(ref close);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
        }

        _adapters = list;
        InitPdh();
    }

    private static string? QueryAdapterName(uint adapter)
    {
        // D3DKMT_ADAPTERREGISTRYINFO: 4 x WCHAR[MAX_PATH]; the first one is the marketing name.
        const int size = 4 * 260 * 2;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            var q = new D3DKMT_QUERYADAPTERINFO
            {
                hAdapter = adapter,
                Type = KMTQAITYPE_ADAPTERREGISTRYINFO,
                pPrivateDriverData = buffer,
                PrivateDriverDataSize = size
            };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return null;
            var name = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryPerfData(Adapter adapter, out D3DKMT_ADAPTER_PERFDATA perf)
    {
        perf = default;
        if (!Handles.TryGetValue(adapter.Key, out var handle))
        {
            var open = new D3DKMT_OPENADAPTERFROMLUID
            {
                AdapterLuid = new LUID { Low = adapter.LuidLow, High = adapter.LuidHigh }
            };
            if (D3DKMTOpenAdapterFromLuid(ref open) != 0) return false;
            handle = open.hAdapter;
            Handles[adapter.Key] = handle;
        }

        perf.PhysicalAdapterIndex = 0;
        return Query(handle, KMTQAITYPE_ADAPTERPERFDATA, ref perf);
    }

    private static bool Query<T>(uint adapter, int type, ref T data) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(data, buffer, false);
            var q = new D3DKMT_QUERYADAPTERINFO
            {
                hAdapter = adapter,
                Type = type,
                pPrivateDriverData = buffer,
                PrivateDriverDataSize = (uint)size
            };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return false;
            data = Marshal.PtrToStructure<T>(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ------------------------------------------------------------------ PDH

    private static void InitPdh()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) return;
            var a = PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _engineCounter);
            PdhAddEnglishCounterW(_query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _dedicatedCounter);
            PdhAddEnglishCounterW(_query, @"\GPU Adapter Memory(*)\Shared Usage", IntPtr.Zero, out _sharedCounter);
            _pdhReady = a == 0;
            PdhCollectQueryData(_query); // prime rate counters
        }
        catch
        {
            _pdhReady = false;
        }
    }

    private static void Collect()
    {
        _collectedAt = Stopwatch.GetTimestamp();
        if (_query == IntPtr.Zero) return;
        if (PdhCollectQueryData(_query) != 0) return;

        if (_engineCounter != IntPtr.Zero && ReadArray(_engineCounter) is { } engines)
        {
            // Sum per (adapter, engine) across processes, then take the busiest engine (Task Manager logic).
            var perEngine = new Dictionary<(string Luid, string Engine), (double Sum, string Type)>();
            // Per process: utilization of each engine it uses; Task Manager shows the busiest one.
            var perProcess = new Dictionary<(string Luid, int Pid, string Engine), double>();
            foreach (var (name, value) in engines)
            {
                var luid = LuidOf(name);
                var engIdx = name.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
                var typeIdx = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
                if (luid is null || engIdx < 0 || typeIdx < engIdx) continue;

                var engine = name[(engIdx + 5)..typeIdx];
                var type = name[(typeIdx + 9)..];
                var key = (luid, engine);
                perEngine[key] = perEngine.TryGetValue(key, out var prev) ? (prev.Sum + value, type) : (value, type);

                if (PidOf(name) is { } pid)
                {
                    var pk = (luid, pid, engine);
                    perProcess[pk] = perProcess.TryGetValue(pk, out var pv) ? pv + value : value;
                }
            }

            _procUtil = perProcess
                .GroupBy(p => (p.Key.Luid, p.Key.Pid))
                .Select(g => (g.Key.Luid, g.Key.Pid, Util: g.Max(p => p.Value)))
                .Where(p => p.Util > 0)
                .GroupBy(p => p.Luid)
                .ToDictionary(g => g.Key, g => g
                    .OrderByDescending(p => p.Util)
                    .Select(p => (p.Pid, Math.Min(100, p.Util)))
                    .ToArray());

            _util = perEngine
                .GroupBy(p => p.Key.Luid)
                .ToDictionary(g => g.Key, g =>
                {
                    var top = g.MaxBy(p => p.Value.Sum);
                    return (top.Value.Sum, top.Value.Type);
                });
        }

        if (_dedicatedCounter != IntPtr.Zero && ReadArray(_dedicatedCounter) is { } dedicated)
            _dedicated = SumByLuid(dedicated);

        if (_sharedCounter != IntPtr.Zero && ReadArray(_sharedCounter) is { } shared)
            _shared = SumByLuid(shared);
    }

    private static Dictionary<string, double> SumByLuid(List<(string Name, double Value)> items)
    {
        var map = new Dictionary<string, double>();
        foreach (var (name, value) in items)
        {
            var luid = LuidOf(name);
            if (luid is null) continue;
            map[luid] = map.TryGetValue(luid, out var prev) ? prev + value : value;
        }

        return map;
    }

    /// <summary>"pid_12_luid_0x00000000_0x0000D1C3_phys_0_eng_0_engtype_3D" → "luid_0x00000000_0x0000d1c3".</summary>
    private static string? LuidOf(string instance)
    {
        var start = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        var end = instance.IndexOf("_phys", start, StringComparison.OrdinalIgnoreCase);
        return (end > start ? instance[start..end] : instance[start..]).ToLowerInvariant();
    }

    /// <summary>"pid_1234_luid_..." → 1234.</summary>
    internal static int? PidOf(string instance)
    {
        if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return null;
        var end = instance.IndexOf('_', 4);
        return end > 4 && int.TryParse(instance.AsSpan(4, end - 4), out var pid) && pid > 0 ? pid : null;
    }

    private static List<(string Name, double Value)>? ReadArray(IntPtr counter)
    {
        const uint format = PDH_FMT_DOUBLE | PDH_FMT_NOCAP100;
        uint size = 0;
        var status = PdhGetFormattedCounterArrayW(counter, format, ref size, out _, IntPtr.Zero);
        if (status != PDH_MORE_DATA || size == 0) return null;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, format, ref size, out var count, buffer);
            if (status != 0) return null;

            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            var list = new List<(string, double)>((int)count);
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buffer + i * itemSize);
                if (item.CStatus is not (PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA)) continue;
                var name = Marshal.PtrToStringUni(item.Name);
                if (name is not null) list.Add((name, item.Value));
            }

            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // --------------------------------------------------------------- interop

    private const int KMTQAITYPE_GETSEGMENTSIZE = 3;
    private const int KMTQAITYPE_ADAPTERREGISTRYINFO = 8;
    private const int KMTQAITYPE_ADAPTERPERFDATA = 62;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTERINFO
    {
        public uint hAdapter;
        public LUID AdapterLuid;
        public uint NumOfSources;
        public int bPrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ENUMADAPTERS2
    {
        public uint NumAdapters;
        public IntPtr pAdapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_QUERYADAPTERINFO
    {
        public uint hAdapter;
        public int Type;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_OPENADAPTERFROMLUID
    {
        public LUID AdapterLuid;
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_CLOSEADAPTER
    {
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_SEGMENTSIZEINFO
    {
        public ulong DedicatedVideoMemorySize;
        public ulong DedicatedSystemMemorySize;
        public ulong SharedSystemMemorySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTER_PERFDATA
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOC;
        public ulong MemoryBandwidth;
        public ulong PCIEBandwidth;
        public uint FanRPM;
        public uint Power;        // tenths of a percent
        public uint Temperature;  // deci-Celsius
        public byte PowerStateOverride;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 args);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO args);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTOpenAdapterFromLuid(ref D3DKMT_OPENADAPTERFROMLUID args);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER args);

    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_FMT_NOCAP100 = 0x00008000;
    private const uint PDH_MORE_DATA = 0x800007D2;
    private const uint PDH_CSTATUS_VALID_DATA = 0;
    private const uint PDH_CSTATUS_NEW_DATA = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr Name;
        public uint CStatus;
        public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize,
        out uint itemCount, IntPtr itemBuffer);
}
