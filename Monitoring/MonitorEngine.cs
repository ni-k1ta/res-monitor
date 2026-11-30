using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using ResMonitor.Models;
using ResMonitor.ViewModels;

namespace ResMonitor.Monitoring;

public sealed class MonitorEngine : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly List<TileRuntime> _tiles = new();
    private CancellationTokenSource? _cts;
    private Brush _accent = Brushes.DeepSkyBlue;
    private (TileStatus Worst, int Bad)? _lastSummary;

    public MonitorEngine(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public ObservableCollection<GroupVm> Groups { get; } = new();

    public event Action<TileStatus, int>? SummaryChanged;

    public IReadOnlyList<TileRuntime> Tiles => _tiles;

    public void Load(AppConfig config)
    {
        Stop();

        _tiles.Clear();
        Groups.Clear();
        _lastSummary = null;

        var accent = new SolidColorBrush(Theme.ResolveAccent(config.Window.Accent));
        accent.Freeze();
        _accent = accent;

        foreach (var group in config.Groups)
        {
            var tiles = new ObservableCollection<TileVm>();
            foreach (var tileConfig in group.Tiles)
            {
                if (string.IsNullOrWhiteSpace(tileConfig.Type)) continue;
                if (string.IsNullOrWhiteSpace(tileConfig.Title)) tileConfig.Title = tileConfig.Type;

                var runtime = new TileRuntime(tileConfig, _accent);
                _tiles.Add(runtime);
                tiles.Add(runtime.Vm);
            }

            if (tiles.Count > 0)
                Groups.Add(new GroupVm(group.Title, tiles));
        }

        // Compact labels: a type used by several tiles (e.g. three VMs) gets short titles instead of one icon.
        var typeCounts = _tiles
            .GroupBy(t => CanonicalType(t.Vm.Config.Type))
            .ToDictionary(g => g.Key, g => g.Count());
        foreach (var tile in _tiles)
        {
            var (text, isGlyph) = CompactFormat.Label(tile.Vm.Config, typeCounts[CanonicalType(tile.Vm.Config.Type)] > 1);
            tile.Vm.SetCompactLabel(text, isGlyph);
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        var refresh = Math.Clamp(config.RefreshMs, 250, 60000);

        // Every tile polls on its own loop, so a slow network probe never stalls CPU/GPU tiles.
        foreach (var tile in _tiles)
        {
            var t = tile;
            _ = Task.Run(() => t.RunAsync(refresh, reading => Publish(t, reading, cts.Token), cts.Token));
        }
    }

    private static string CanonicalType(string type) => type.Trim().ToLowerInvariant() switch
    {
        "memory" or "mem" => "ram",
        "drive" => "disk",
        "net" => "network",
        "svc" => "service",
        "proc" => "process",
        "icmp" => "ping",
        "port" => "tcp",
        "server" => "host",
        "hyperv" => "vm",
        "https" or "url" => "http",
        "gpumem" => "vram",
        var t => t
    };

    private void Publish(TileRuntime tile, TileReading reading, CancellationToken ct)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested) return;

            tile.Apply(reading);

            var bad = _tiles.Count(t => t.Vm.Status is TileStatus.Warn or TileStatus.Crit or TileStatus.Down);
            var worst = _tiles.Select(t => t.Vm.Status).DefaultIfEmpty(TileStatus.Idle).Max();
            if (_lastSummary == (worst, bad)) return;

            _lastSummary = (worst, bad);
            SummaryChanged?.Invoke(worst, bad);
        }, DispatcherPriority.Background);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // ignored
        }

        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();
}

public sealed class TileRuntime
{
    private const int SparkLimit = 48;

    private readonly ITileSampler _sampler;
    private readonly List<double> _spark = new();

    public TileRuntime(TileConfig config, Brush accent)
    {
        Vm = new TileVm(config, accent);
        _sampler = SamplerFactory.Create(config);
    }

    public TileVm Vm { get; }

    public async Task RunAsync(int defaultIntervalMs, Action<TileReading> publish, CancellationToken ct)
    {
        var interval = Math.Clamp(Vm.Config.IntervalMs ?? defaultIntervalMs, 250, 600_000);

        while (!ct.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();

            TileReading reading;
            try
            {
                reading = _sampler.Sample(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var message = ex.Message.Length > 42 ? ex.Message[..42] : ex.Message;
                reading = new TileReading { Value = "error", Sub = message, Status = TileStatus.Down };
            }

            if (ct.IsCancellationRequested) return;
            publish(reading);

            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            try
            {
                await Task.Delay((int)Math.Max(100, interval - elapsed), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>UI thread only.</summary>
    public void Apply(TileReading reading)
    {
        Vm.Value = reading.Value;
        Vm.Unit = reading.Unit;
        Vm.Sub = reading.Sub;
        Vm.Percent = reading.Percent ?? 0;
        Vm.Status = reading.Status;
        Vm.Meter = reading.Meter is { } m ? Math.Clamp(m, 0, 100) : null;
        Vm.MeterLeft = reading.MeterLeft;
        Vm.MeterRight = reading.MeterRight;
        Vm.UnitNote = reading.UnitNote;
        Vm.Top = reading.Top ?? Array.Empty<TopItem>();

        if (reading.Spark.HasValue)
        {
            _spark.Add(reading.Spark.Value);
            while (_spark.Count > SparkLimit) _spark.RemoveAt(0);
            Vm.SparkData = _spark.ToArray();
        }

        var tip = $"{Vm.Title}: {reading.Value} {reading.Unit}".TrimEnd()
                  + (reading.UnitNote.Length > 0 ? $" ({reading.UnitNote})" : "")
                  + $"\n{reading.Sub}";
        // Names in the tile are trimmed; the tooltip has them in full.
        if (reading.Top is { Count: > 0 } top)
            tip += "\n\n" + string.Join("\n", top.Select(t => $"{t.Value,6}  {t.Name}"));
        if (Vm.Url is { } url)
            tip += $"\n\nClick: open {url}";
        Vm.Tip = tip;
    }
}
