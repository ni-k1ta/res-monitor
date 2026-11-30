using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ResMonitor.Models;
using ResMonitor.Services;

namespace ResMonitor.Monitoring;

public enum TileStatus
{
    Idle,
    Ok,
    Warn,
    Crit,
    Down
}

public sealed class TileReading
{
    public string Value { get; init; } = "—";
    public string Unit { get; init; } = "";
    public string Sub { get; init; } = "";
    public double? Percent { get; init; }
    public TileStatus Status { get; init; } = TileStatus.Idle;
    public double? Spark { get; init; }

    /// <summary>Optional fill bar 0..100 (VRAM in the GPU tile, disk usage).</summary>
    public double? Meter { get; init; }

    /// <summary>Optional caption above a meter when the tile has no sparkline.</summary>
    public string MeterLeft { get; init; } = "";
    public string MeterRight { get; init; } = "";

    /// <summary>Small note stacked above the unit (the busiest GPU engine: "3D", "decode"...).</summary>
    public string UnitNote { get; init; } = "";

    /// <summary>Top processes shown inside the tile (cpu / ram / gpu); null = none.</summary>
    public IReadOnlyList<TopItem>? Top { get; init; }
}

/// <summary>One row of the in-tile "top processes" list.</summary>
public sealed record TopItem(string Name, string Value);

internal static class TopList
{
    public const int Max = 5;

    /// <summary>Rows of the top list for a tile: "top" from config (default 3) for cpu / ram / gpu, otherwise 0.</summary>
    public static int RowsFor(TileConfig cfg)
        => cfg.Type.Trim().ToLowerInvariant() is "cpu" or "ram" or "memory" or "mem" or "gpu"
            ? Math.Clamp(cfg.Top ?? 3, 0, Max)
            : 0;

    /// <summary>"12%", "3.4%", "0.1%".</summary>
    public static string Percent(double pct)
        => pct >= 9.95 ? Fmt.Number(pct, "0") + "%" : Fmt.Number(pct, "0.0") + "%";

    /// <summary>Compact memory: "1.2G", "845M".</summary>
    public static string Memory(long bytes)
        => bytes >= 1000L * 1024 * 1024
            ? Fmt.Number(bytes / Fmt.Gb, "0.0") + "G"
            : Fmt.Number(bytes / 1024d / 1024, "0") + "M";

    public static IReadOnlyList<TopItem> Cpu(int rows)
    {
        if (rows <= 0) return Array.Empty<TopItem>();
        var snapshot = ProcessTable.Get();
        if (!snapshot.HasCpu) return Array.Empty<TopItem>();

        return snapshot.Apps
            .Where(a => a.Cpu >= 0.05)
            .OrderByDescending(a => a.Cpu)
            .Take(rows)
            .Select(a => new TopItem(a.Name, Percent(a.Cpu)))
            .ToArray();
    }

    public static IReadOnlyList<TopItem> Ram(int rows)
    {
        if (rows <= 0) return Array.Empty<TopItem>();

        return ProcessTable.Get().Apps
            .Where(a => a.PrivateBytes > 0)
            .OrderByDescending(a => a.PrivateBytes)
            .Take(rows)
            .Select(a => new TopItem(a.Name, Memory(a.PrivateBytes)))
            .ToArray();
    }

    /// <summary>GPU usage per app (busiest engine per process, summed over processes with the same name).</summary>
    public static IReadOnlyList<TopItem> Gpu(int rows, IReadOnlyList<(int Pid, double Util)> processes)
    {
        if (rows <= 0 || processes.Count == 0) return Array.Empty<TopItem>();

        var names = ProcessTable.Get().Names;
        return processes
            .GroupBy(p => names.TryGetValue(p.Pid, out var n) ? n : $"pid {p.Pid}", StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Util: Math.Min(100, g.Sum(p => p.Util))))
            .Where(a => a.Util >= 0.05)
            .OrderByDescending(a => a.Util)
            .Take(rows)
            .Select(a => new TopItem(a.Name, Percent(a.Util)))
            .ToArray();
    }
}

public interface ITileSampler
{
    TileReading Sample(CancellationToken ct);
}

internal static class Fmt
{
    public const double Gb = 1024d * 1024 * 1024;

    public static string Number(double value, string format = "0.#")
        => value.ToString(format, CultureInfo.InvariantCulture);

    public static string Ms(double ms) => ms < 1 ? "<1" : Number(ms, ms < 10 ? "0.#" : "0");

    public static string Duration(TimeSpan t) => t.TotalDays >= 1
        ? $"{(int)t.TotalDays}d {t.Hours}h"
        : t.TotalHours >= 1
            ? $"{t.Hours}h {t.Minutes}m"
            : $"{t.Minutes}m";

    public static (string Value, string Unit) Bytes(double bytes)
    {
        const double kb = 1024d, mb = kb * 1024, gb = mb * 1024;
        if (bytes >= gb) return (Number(bytes / gb, "0.0"), "GB");
        if (bytes >= mb) return (Number(bytes / mb, "0"), "MB");
        if (bytes >= kb) return (Number(bytes / kb, "0"), "KB");
        return (Number(bytes, "0"), "B");
    }

    public static string PerSecond(double bytesPerSecond)
    {
        const double mb = 1024d * 1024;
        if (bytesPerSecond >= mb) return Number(bytesPerSecond / mb, "0.0") + " MB/s";
        if (bytesPerSecond >= 1024) return Number(bytesPerSecond / 1024, "0") + " KB/s";
        return Number(bytesPerSecond, "0") + " B/s";
    }
}

internal static class Thresholds
{
    public static TileStatus Eval(double value, double? warn, double? crit)
    {
        if (crit.HasValue && value >= crit.Value) return TileStatus.Crit;
        if (warn.HasValue && value >= warn.Value) return TileStatus.Warn;
        return TileStatus.Ok;
    }
}

public static class SamplerFactory
{
    public static ITileSampler Create(TileConfig cfg) => cfg.Type.Trim().ToLowerInvariant() switch
    {
        "cpu" => new CpuSampler(cfg),
        "ram" or "memory" or "mem" => new RamSampler(cfg),
        "disk" or "drive" => new DiskSampler(cfg),
        "network" or "net" => new NetworkSampler(cfg),
        "service" or "svc" => new ServiceSampler(cfg),
        "process" or "proc" => new ProcessSampler(cfg),
        "ping" or "icmp" => new NetSampler(cfg, "ping"),
        "tcp" or "port" => new NetSampler(cfg, "tcp"),
        "host" or "server" => new NetSampler(cfg, "host"),
        "gpu" => new GpuSampler(cfg),
        "vram" or "gpumem" => new VramSampler(cfg),
        "gputemp" => new GpuTempSampler(cfg),
        "vm" or "hyperv" => new VmSampler(cfg),
        "http" or "https" or "url" => new HttpSampler(cfg),
        "uptime" => new UptimeSampler(cfg),
        _ => new UnknownSampler(cfg)
    };
}

internal sealed class CpuSampler(TileConfig cfg) : ITileSampler
{
    private readonly int _top = TopList.RowsFor(cfg);
    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevious;

    public TileReading Sample(CancellationToken ct)
    {
        if (!Native.TryGetCpuTimes(out var idle, out var kernel, out var user))
            return new TileReading { Value = "n/a", Status = TileStatus.Down };

        var pct = 0d;
        if (_hasPrevious)
        {
            var dIdle = idle - _prevIdle;
            var dKernel = kernel - _prevKernel;
            var dUser = user - _prevUser;
            var total = dKernel + dUser;
            if (total > 0)
                pct = (total - dIdle) * 100.0 / total;
        }

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;
        _hasPrevious = true;

        pct = Math.Clamp(pct, 0, 100);
        return new TileReading
        {
            Value = Fmt.Number(pct, "0"),
            Unit = "%",
            Sub = $"{Environment.ProcessorCount} logical cores",
            Percent = pct,
            Spark = pct,
            Status = Thresholds.Eval(pct, cfg.Warn ?? 75, cfg.Crit ?? 90),
            Top = _top > 0 ? TopList.Cpu(_top) : null
        };
    }
}

internal sealed class RamSampler(TileConfig cfg) : ITileSampler
{
    private readonly int _top = TopList.RowsFor(cfg);

    public TileReading Sample(CancellationToken ct)
    {
        if (!Native.TryGetMemory(out var total, out var available, out var load))
            return new TileReading { Value = "n/a", Status = TileStatus.Down };

        var used = total - available;
        var usedGb = used / 1024d / 1024 / 1024;
        var totalGb = total / 1024d / 1024 / 1024;

        return new TileReading
        {
            Value = Fmt.Number(load, "0"),
            Unit = "%",
            Sub = $"{Fmt.Number(usedGb, "0.0")} / {Fmt.Number(totalGb, "0.0")} GB used",
            Percent = load,
            Spark = load,
            Status = Thresholds.Eval(load, cfg.Warn ?? 80, cfg.Crit ?? 92),
            Top = _top > 0 ? TopList.Ram(_top) : null
        };
    }
}

internal sealed class DiskSampler(TileConfig cfg) : ITileSampler
{
    private readonly string _drive = string.IsNullOrWhiteSpace(cfg.Target)
        ? Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\"
        : cfg.Target!.TrimEnd('\\') + (cfg.Target!.Contains(':') ? "\\" : "");

    public TileReading Sample(CancellationToken ct)
    {
        try
        {
            var info = new DriveInfo(_drive);
            if (!info.IsReady)
                return new TileReading { Value = "n/a", Sub = $"{_drive} not ready", Status = TileStatus.Down };

            var total = info.TotalSize;
            var free = info.AvailableFreeSpace;
            var usedPct = 100.0 * (total - free) / total;

            var label = string.IsNullOrWhiteSpace(info.VolumeLabel) ? "Local Disk" : info.VolumeLabel;
            return new TileReading
            {
                Value = Fmt.Number(free / Fmt.Gb, free > 100L * 1024 * 1024 * 1024 ? "0" : "0.0"),
                Unit = "GB free",
                Sub = $"{label} • {info.DriveFormat}",
                Percent = usedPct,
                Meter = usedPct,
                MeterLeft = $"{Fmt.Number(usedPct, "0")}% used",
                MeterRight = TotalText(total),
                Status = Thresholds.Eval(usedPct, cfg.Warn ?? 85, cfg.Crit ?? 95)
            };
        }
        catch (Exception ex)
        {
            return new TileReading { Value = "n/a", Sub = ex.Message, Status = TileStatus.Down };
        }
    }

    private static string TotalText(long bytes) => bytes >= 1024L * 1024 * 1024 * 1024
        ? $"{Fmt.Number(bytes / Fmt.Gb / 1024, "0.#")} TB"
        : $"{Fmt.Number(bytes / Fmt.Gb, "0")} GB";
}

internal sealed class NetworkSampler : ITileSampler
{
    private long _prevReceived, _prevSent;
    private long _prevTimestamp;
    private bool _hasPrevious;

    public NetworkSampler(TileConfig cfg)
    {
    }

    public TileReading Sample(CancellationToken ct)
    {
        long received = 0, sent = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            try
            {
                var stats = nic.GetIPStatistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
            catch
            {
                // Some virtual adapters throw; ignore them.
            }
        }

        var now = Stopwatch.GetTimestamp();
        double downPerSec = 0, upPerSec = 0;
        if (_hasPrevious)
        {
            var seconds = (now - _prevTimestamp) / (double)Stopwatch.Frequency;
            if (seconds > 0.05)
            {
                downPerSec = Math.Max(0, received - _prevReceived) / seconds;
                upPerSec = Math.Max(0, sent - _prevSent) / seconds;
            }
        }

        _prevReceived = received;
        _prevSent = sent;
        _prevTimestamp = now;
        _hasPrevious = true;

        var (downValue, downUnit) = Fmt.Bytes(downPerSec);
        downUnit += "/s";

        return new TileReading
        {
            Value = downValue,
            Unit = downUnit,
            Sub = $"↑ {Fmt.PerSecond(upPerSec)} • Σ {Fmt.Number(sent / 1024d / 1024 / 1024, "0.0")} GB",
            Spark = downPerSec,
            Status = TileStatus.Ok
        };
    }
}

internal sealed class ServiceSampler(TileConfig cfg) : ITileSampler
{
    private readonly string _name = string.IsNullOrWhiteSpace(cfg.Target) ? "Spooler" : cfg.Target!;
    private readonly string _expect = string.IsNullOrWhiteSpace(cfg.Expect) ? "Running" : cfg.Expect!;

    public TileReading Sample(CancellationToken ct)
    {
        try
        {
            var (state, pid) = Native.QueryService(_name);
            var stateName = Native.ServiceStateName(state);
            var ok = string.Equals(stateName, _expect, StringComparison.OrdinalIgnoreCase);

            return new TileReading
            {
                Value = stateName,
                Sub = pid > 0 ? $"PID {pid}" : _name,
                Status = ok ? TileStatus.Ok : TileStatus.Down
            };
        }
        catch (Exception ex)
        {
            return new TileReading
            {
                Value = "missing",
                Sub = ex.Message.Length > 42 ? ex.Message[..42] : ex.Message,
                Status = TileStatus.Down
            };
        }
    }
}

internal sealed class ProcessSampler(TileConfig cfg) : ITileSampler
{
    private readonly string _name = (cfg.Target ?? "explorer").Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
    private TimeSpan _prevCpu;
    private long _prevTimestamp;
    private bool _hasPrevious;

    public TileReading Sample(CancellationToken ct)
    {
        var processes = Process.GetProcessesByName(_name);
        try
        {
            if (processes.Length == 0)
            {
                _hasPrevious = false;
                return new TileReading
                {
                    Value = "0",
                    Unit = "MB",
                    Sub = "not running",
                    Status = TileStatus.Down
                };
            }

            long workingSet = 0;
            var cpu = TimeSpan.Zero;
            foreach (var p in processes)
            {
                try
                {
                    workingSet += p.WorkingSet64;
                    cpu += p.TotalProcessorTime;
                }
                catch
                {
                    // Process exited between enumeration and read.
                }
            }

            var now = Stopwatch.GetTimestamp();
            var cpuPct = 0d;
            if (_hasPrevious)
            {
                var seconds = (now - _prevTimestamp) / (double)Stopwatch.Frequency;
                if (seconds > 0.05)
                    cpuPct = (cpu - _prevCpu).TotalSeconds / seconds / Environment.ProcessorCount * 100.0;
            }

            _prevCpu = cpu;
            _prevTimestamp = now;
            _hasPrevious = true;

            var mb = workingSet / 1024d / 1024;
            var (value, unit) = Fmt.Bytes(workingSet);

            return new TileReading
            {
                Value = value,
                Unit = unit,
                Sub = $"{processes.Length} inst • {Fmt.Number(Math.Max(0, cpuPct), "0.0")}% CPU",
                Spark = mb,
                Status = Thresholds.Eval(mb, cfg.Warn, cfg.Crit)
            };
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }
}

/// <summary>
/// ping / tcp / host tiles. Runs a probe chain (first success wins), optionally pinned to the
/// physical adapter so the result does not depend on whether the VPN/TUN is up.
/// </summary>
internal sealed class NetSampler : ITileSampler
{
    private readonly TileConfig _cfg;
    private readonly string _host;
    private readonly List<Probe> _probes;
    private readonly bool _statusMode;
    private readonly int _timeout;
    private readonly double? _warn;
    private readonly double? _crit;

    // flow: an extra data-flow check on top of the liveness chain (see FlowCheck).
    private readonly Probe? _flow;
    private readonly FlowOptions? _flowOptions; // null when flowSni is missing
    private readonly int _flowIntervalMs;
    private Task? _flowTask;
    private long _flowLastStart;
    private FlowResult? _flowResult; // written by the flow task, read by Sample
    private string? _flowLogKey;
    private int _flowGeneration; // bumped when the host goes down so an in-flight result is discarded

    public NetSampler(TileConfig cfg, string type)
    {
        _cfg = cfg;
        _timeout = Math.Clamp(cfg.TimeoutMs ?? 1500, 100, 30000);
        Probe? flow = null;
        var target = string.IsNullOrWhiteSpace(cfg.Target) ? "1.1.1.1" : cfg.Target!.Trim();

        switch (type)
        {
            case "tcp":
            {
                var port = 443;
                var idx = target.LastIndexOf(':');
                if (idx > 0 && int.TryParse(target[(idx + 1)..], out var p))
                {
                    port = p;
                    target = target[..idx];
                }

                _probes = Probe.ParseChain(cfg.Probe, new Probe(ProbeKind.Tcp, port), out flow);
                _warn = cfg.Warn ?? 300;
                _crit = cfg.Crit ?? 900;
                break;
            }
            case "host":
                _statusMode = true;
                _probes = Probe.ParseChain(cfg.Probe, new Probe(ProbeKind.Icmp, 0), out flow);
                _warn = cfg.Warn;
                _crit = cfg.Crit;
                break;
            default: // ping
                _probes = Probe.ParseChain(cfg.Probe, new Probe(ProbeKind.Icmp, 0), out flow);
                _warn = cfg.Warn ?? 80;
                _crit = cfg.Crit ?? 200;
                break;
        }

        _host = target;

        _flow = flow;
        _flowIntervalMs = Math.Clamp(cfg.FlowIntervalMs ?? 30000, 5000, 3_600_000);
        if (flow is not null && !string.IsNullOrWhiteSpace(cfg.FlowSni))
        {
            var path = string.IsNullOrWhiteSpace(cfg.FlowPath) ? "/" : cfg.FlowPath.Trim();
            if (!path.StartsWith('/')) path = "/" + path;

            _flowOptions = new FlowOptions(
                cfg.FlowSni.Trim(),
                path,
                Math.Clamp(cfg.FlowBytes ?? 150_000, 1024, 100L * 1024 * 1024),
                Math.Clamp(cfg.FlowStallMs ?? 4000, 500, 60_000),
                cfg.TimeoutMs is > 3000 and var t ? Math.Min(t, 300_000) : 10_000);
        }
    }

    public TileReading Sample(CancellationToken ct)
    {
        IPAddress ip;
        try
        {
            ip = NetPath.ResolveHost(_host);
        }
        catch (Exception ex)
        {
            return Fail($"dns: {Short(ex.Message)}", "system");
        }

        if (NetPath.IsFakeIp(ip) && !NetPath.IsSystem(_cfg.Via))
            return Fail("fake-ip DNS: use an IP address", "—");

        LocalInterface? via;
        try
        {
            via = NetPath.Resolve(_cfg.Via, ip);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, "—");
        }

        var path = via?.Name ?? "system";
        var notes = new List<string>();
        foreach (var probe in _probes)
        {
            ct.ThrowIfCancellationRequested();
            ProbeResult result;
            try
            {
                result = Probes.Run(probe, ip, via, _timeout, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new ProbeResult(false, 0, Short(ex.Message));
            }

            if (result.Ok)
                return WithFlow(Success(result, path), ip, via, ct);

            notes.Add(result.Note);
        }

        // Host is down: flow is skipped, and its old verdict no longer describes the current link.
        Volatile.Write(ref _flowResult, null);
        Interlocked.Increment(ref _flowGeneration);
        _flowLastStart = 0;
        return Fail(string.Join(", ", notes.Distinct()), path);
    }

    // ------------------------------------------------------------------ flow

    /// <summary>Overlays the latest flow verdict on a successful liveness reading; starts a new check when due.</summary>
    private TileReading WithFlow(TileReading reading, IPAddress ip, LocalInterface? via, CancellationToken ct)
    {
        if (_flow is not { } flow) return reading;

        if (_flowOptions is null)
            return Overlay(reading, "flow: set flowSni", TileStatus.Warn, prefix: true);

        StartFlowIfDue(flow.Port, _flowOptions, ip, via, ct);

        // Until the first flow check finishes the tile reflects the light probes only.
        return Volatile.Read(ref _flowResult) switch
        {
            null => reading,
            { Outcome: FlowOutcome.Ok } r => Overlay(reading, $"flow {Fmt.PerSecond(r.BytesPerSecond)}", reading.Status, prefix: true),
            { Outcome: FlowOutcome.Short } => Overlay(reading, "flow response too small, change path", TileStatus.Warn, prefix: true),
            var r => Overlay(reading, $"cut at ~{r.Kb} KB · {r.Reason}", TileStatus.Crit, prefix: true)
        };
    }

    private void StartFlowIfDue(int port, FlowOptions options, IPAddress ip, LocalInterface? via, CancellationToken ct)
    {
        if (_flowTask is { IsCompleted: false }) return;
        if (_flowLastStart != 0 && Stopwatch.GetElapsedTime(_flowLastStart).TotalMilliseconds < _flowIntervalMs) return;

        _flowLastStart = Stopwatch.GetTimestamp();
        _flowTask = Task.Run(() => RunFlowAsync(port, options, ip, via, ct), ct);
    }

    private async Task RunFlowAsync(int port, FlowOptions options, IPAddress ip, LocalInterface? via, CancellationToken ct)
    {
        var generation = Volatile.Read(ref _flowGeneration);
        try
        {
            var result = await FlowCheck.RunAsync(ip, port, via, options, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _flowGeneration)) return;

            Volatile.Write(ref _flowResult, result);
            LogFlow(result, ip, port, via, options);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Config reload / exit.
        }
        catch (Exception ex)
        {
            // A bug, not a network verdict: log it and keep the tile on the light probes (no false alarm).
            Log.Write($"flow [{_cfg.Title}] {ip}:{port}: unexpected error: {ex}");
        }
    }

    /// <summary>Every non-OK result is logged (the cut point is the useful part); OK only when it changes.</summary>
    private void LogFlow(FlowResult r, IPAddress ip, int port, LocalInterface? via, FlowOptions o)
    {
        var key = $"{r.Outcome}|{r.Reason}";
        if (r.Outcome == FlowOutcome.Ok && key == _flowLogKey) return;
        _flowLogKey = key;

        var http = r.HttpStatus is { } code ? $"HTTP {code}" : "no HTTP response";
        Log.Write($"flow [{_cfg.Title}] {ip}:{port} via {via?.Name ?? "system"} sni={o.Sni} path={o.Path}: " +
                  $"{r.Outcome.ToString().ToUpperInvariant()} {r.RawBytes}/{o.Bytes} B in {r.Seconds:0.00} s" +
                  (r.Reason.Length > 0 ? $", {r.Reason}" : "") + $", {http}");
    }

    private static TileReading Overlay(TileReading r, string note, TileStatus atLeast, bool prefix) => new()
    {
        Value = r.Value,
        Unit = r.Unit,
        Sub = prefix ? $"{note} • {r.Sub}" : $"{r.Sub} • {note}",
        Percent = r.Percent,
        Spark = r.Spark,
        Meter = r.Meter,
        MeterLeft = r.MeterLeft,
        MeterRight = r.MeterRight,
        UnitNote = r.UnitNote,
        Top = r.Top,
        Status = (TileStatus)Math.Max((int)r.Status, (int)atLeast)
    };

    private TileReading Success(ProbeResult r, string path)
    {
        var ms = Fmt.Ms(r.Ms);
        if (_statusMode)
        {
            return new TileReading
            {
                Value = "online",
                Sub = $"{ms} ms • {r.Note} • {path}",
                Spark = r.Ms,
                Status = Thresholds.Eval(r.Ms, _warn, _crit)
            };
        }

        return new TileReading
        {
            Value = ms,
            Unit = "ms",
            Sub = $"{r.Note} • {path}",
            Spark = r.Ms,
            Status = Thresholds.Eval(r.Ms, _warn, _crit)
        };
    }

    private TileReading Fail(string why, string path) => new()
    {
        Value = _statusMode ? "offline" : "—",
        Unit = _statusMode ? "" : "ms",
        Sub = path is "—" ? why : $"{why} • {path}",
        Status = TileStatus.Down
    };

    private static string Short(string s) => s.Length > 40 ? s[..40] : s;
}

internal sealed class GpuSampler(TileConfig cfg) : ITileSampler
{
    private readonly int _top = TopList.RowsFor(cfg);

    public TileReading Sample(CancellationToken ct)
    {
        Gpu.Snapshot s;
        try
        {
            s = Gpu.Read(cfg.Target);
        }
        catch (Exception ex)
        {
            return new TileReading { Value = "n/a", Sub = ex.Message, Status = TileStatus.Idle };
        }

        // One tile for the whole card: load (value + chart), VRAM (bar + caption) and temperature.
        var parts = new List<string>();
        double? vramPct = null;
        if (s.DedicatedUsed is { } used && s.Adapter.Dedicated > 0)
        {
            vramPct = Math.Clamp(100.0 * used / s.Adapter.Dedicated, 0, 100);
            parts.Add($"VRAM {Fmt.Number(used / Fmt.Gb, "0.0")}/{Fmt.Number(s.Adapter.Dedicated / Fmt.Gb, "0")} GB");
        }

        if (s.TemperatureC is { } t) parts.Add($"{Fmt.Number(t, "0")}°C");
        if (parts.Count == 0) parts.Add(s.Adapter.Name);

        if (s.Utilization is not { } util)
            return new TileReading { Value = "n/a", Sub = string.Join(" • ", parts), Meter = vramPct, Status = TileStatus.Idle };

        var status = Thresholds.Eval(util, cfg.Warn ?? 90, cfg.Crit ?? 98);
        if (vramPct is { } vp)
            status = (TileStatus)Math.Max((int)status, (int)Thresholds.Eval(vp, 90, 97));

        return new TileReading
        {
            Value = Fmt.Number(util, "0"),
            // The engine sits above the "%" instead of after it, leaving room for the top list.
            Unit = "%",
            UnitNote = s.TopEngine is { Length: > 0 } engine && util >= 1 ? EngineName(engine) : "",
            Sub = string.Join(" • ", parts),
            Percent = util,
            Spark = util,
            Meter = vramPct,
            Status = status,
            Top = _top > 0 ? TopList.Gpu(_top, s.Processes) : null
        };
    }

    private static string EngineName(string raw)
    {
        var lower = raw.ToLowerInvariant();
        if (lower.StartsWith("3d")) return "3D";
        if (lower.Contains("decode")) return "decode";
        if (lower.Contains("encode")) return "encode";
        if (lower.Contains("videoprocessing")) return "video";
        if (lower.StartsWith("compute")) return "compute";
        if (lower.StartsWith("copy")) return "copy";
        return raw.Length > 8 ? raw[..8] : raw;
    }
}

internal sealed class VramSampler(TileConfig cfg) : ITileSampler
{
    public TileReading Sample(CancellationToken ct)
    {
        Gpu.Snapshot s;
        try
        {
            s = Gpu.Read(cfg.Target);
        }
        catch (Exception ex)
        {
            return new TileReading { Value = "n/a", Sub = ex.Message, Status = TileStatus.Idle };
        }

        if (s.DedicatedUsed is not { } used)
            return new TileReading { Value = "n/a", Sub = s.Adapter.Name, Status = TileStatus.Idle };

        var total = s.Adapter.Dedicated;
        var pct = total > 0 ? 100.0 * used / total : 0;
        var sub = total > 0 ? $"of {Fmt.Number(total / Fmt.Gb, "0.#")} GB • {Fmt.Number(pct, "0")}%" : s.Adapter.Name;
        if (s.SharedUsed is { } shared && shared > 256UL * 1024 * 1024)
            sub += $" • sh {Fmt.Number(shared / Fmt.Gb, "0.0")}";

        return new TileReading
        {
            Value = Fmt.Number(used / Fmt.Gb, "0.0"),
            Unit = "GB",
            Sub = sub,
            Percent = pct,
            Spark = pct,
            Status = Thresholds.Eval(pct, cfg.Warn ?? 85, cfg.Crit ?? 95)
        };
    }
}

internal sealed class GpuTempSampler(TileConfig cfg) : ITileSampler
{
    public TileReading Sample(CancellationToken ct)
    {
        Gpu.Snapshot s;
        try
        {
            s = Gpu.Read(cfg.Target);
        }
        catch (Exception ex)
        {
            return new TileReading { Value = "n/a", Sub = ex.Message, Status = TileStatus.Idle };
        }

        if (s.TemperatureC is not { } temp)
            return new TileReading { Value = "n/a", Sub = "driver reports no sensor", Status = TileStatus.Idle };

        var parts = new List<string>();
        if (s.FanRpm is { } fan) parts.Add($"{fan} rpm");
        if (s.PowerPercent is { } power) parts.Add($"{Fmt.Number(power, "0")}% power");
        if (parts.Count == 0) parts.Add(s.Adapter.Name);

        return new TileReading
        {
            Value = Fmt.Number(temp, "0"),
            Unit = "°C",
            Sub = string.Join(" • ", parts),
            Spark = temp,
            Status = Thresholds.Eval(temp, cfg.Warn ?? 80, cfg.Crit ?? 90)
        };
    }
}

/// <summary>Hyper-V VM: state + guest heartbeat, read locally from Hyper-V (no network).</summary>
internal sealed class VmSampler(TileConfig cfg) : ITileSampler
{
    private readonly string _name = cfg.Target?.Trim() ?? cfg.Title;

    public TileReading Sample(CancellationToken ct)
    {
        var (vm, error) = HyperV.Find(_name);
        if (error is not null)
        {
            return error == HyperV.AccessDenied
                ? new TileReading { Value = "no access", Sub = "join 'Hyper-V Administrators'", Status = TileStatus.Idle }
                : new TileReading { Value = "n/a", Sub = error, Status = TileStatus.Idle };
        }

        if (vm is null)
        {
            // Without effective Hyper-V rights WMI silently returns an empty list instead of "access denied".
            var known = HyperV.KnownNames();
            return known.Count == 0
                ? new TileReading
                {
                    Value = "no VMs",
                    Sub = "none visible: sign out/in after joining Hyper-V Admins",
                    Status = TileStatus.Idle
                }
                : new TileReading
                {
                    Value = "missing",
                    Sub = $"have: {string.Join(", ", known)}",
                    Status = TileStatus.Down
                };
        }

        var state = HyperV.StateName(vm.State);
        var up = Fmt.Duration(TimeSpan.FromMilliseconds(vm.OnTimeMs));

        if (vm.State != 2)
        {
            var transitional = vm.State is 4 or 10 or 11 or 32770 or 32771 or 32773 or 32774 or 32776 or 32777;
            return new TileReading
            {
                Value = state,
                Sub = transitional ? "in transition" : "not running",
                Status = transitional ? TileStatus.Warn : TileStatus.Down
            };
        }

        // Heartbeat integration service: 2 OK, 3 degraded (IC outdated), 12 no contact, 13 lost communication.
        var (sub, status) = vm.Heartbeat switch
        {
            2 or 3 => ($"heartbeat ok • up {up}", TileStatus.Ok),
            12 when vm.OnTimeMs < 180_000 => ($"booting • up {up}", TileStatus.Warn),
            12 => ($"no heartbeat • up {up}", TileStatus.Warn),
            13 => ("guest not responding", TileStatus.Crit),
            0 => ($"up {up}", TileStatus.Ok),
            _ => ($"heartbeat {vm.Heartbeat} • up {up}", TileStatus.Warn)
        };

        return new TileReading { Value = state, Sub = sub, Status = status };
    }
}

internal sealed class HttpSampler(TileConfig cfg) : ITileSampler
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(6) };
    private readonly string _url = string.IsNullOrWhiteSpace(cfg.Target) ? "https://www.google.com/generate_204" : cfg.Target!;

    public TileReading Sample(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            using var response = Client.Send(request, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();

            var code = (int)response.StatusCode;
            var ms = sw.ElapsedMilliseconds;

            var status = code switch
            {
                >= 500 => TileStatus.Crit,
                >= 400 => TileStatus.Warn,
                _ => TileStatus.Ok
            };

            if (status == TileStatus.Ok)
                status = Thresholds.Eval(ms, cfg.Warn, cfg.Crit);

            return new TileReading
            {
                Value = ms.ToString(CultureInfo.InvariantCulture),
                Unit = "ms",
                Sub = $"{code} {response.ReasonPhrase}",
                Spark = ms,
                Status = status
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            var message = ex is TaskCanceledException ? "timeout" : ex.Message;
            return new TileReading
            {
                Value = "—",
                Unit = "ms",
                Sub = message.Length > 40 ? message[..40] : message,
                Status = TileStatus.Down
            };
        }
    }
}

internal sealed class UptimeSampler : ITileSampler
{
    public UptimeSampler(TileConfig cfg)
    {
    }

    public TileReading Sample(CancellationToken ct)
    {
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);

        return new TileReading
        {
            Value = Fmt.Duration(uptime),
            Sub = $"up since {DateTime.Now - uptime:dd MMM HH:mm}",
            Status = TileStatus.Ok
        };
    }
}

internal sealed class UnknownSampler : ITileSampler
{
    private readonly string _type;

    public UnknownSampler(TileConfig cfg)
    {
        _type = cfg.Type;
    }

    public TileReading Sample(CancellationToken ct) => new()
    {
        Value = "?",
        Sub = $"unknown type '{_type}'",
        Status = TileStatus.Idle
    };
}
