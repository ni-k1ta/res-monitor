using System.IO;
using System.Windows;
using System.Windows.Threading;
using ResMonitor.Models;
using ResMonitor.Monitoring;
using ResMonitor.Services;

namespace ResMonitor;

public partial class App : Application
{
    private Mutex? _mutex;
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _reloadTimer;
    private TrayService? _tray;
    private string _fileBackdrop = "";
    private string _fileEdgeMode = "";
    private string _fileOrientation = "";

    private static string FileEdgeKey(WindowConfig w) => $"{w.EdgeMode?.Trim().ToLowerInvariant()}|{w.AutoHide}";

    private static string FileOrientationKey(WindowConfig w) => (w.Orientation ?? w.CompactOrientation ?? "").Trim().ToLowerInvariant();

    public AppConfig Config { get; private set; } = new();
    public WidgetState State { get; private set; } = new();
    public MonitorEngine Engine { get; private set; } = null!;
    public MainWindow Shell { get; private set; } = null!;
    public bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, @"Local\ResMonitor.Widget", out var createdNew);
        if (!createdNew && !(e.Args.Contains(RestartArg) && WaitForPreviousInstance()))
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("Unhandled: " + args.Exception);
            args.Handled = true;
        };

        Config = ConfigService.Load(out var configError);
        Log.Configure(Config.Log);
        _fileBackdrop = Config.Window.Backdrop;
        _fileEdgeMode = FileEdgeKey(Config.Window);
        _fileOrientation = FileOrientationKey(Config.Window);
        State = StateService.Load();
        if (string.IsNullOrWhiteSpace(State.Orientation)) State.Orientation = State.CompactOrientation; // older state.json
        ApplyOverrides();

        Engine = new MonitorEngine(Dispatcher);
        Shell = new MainWindow(Engine, this, Dwm.Parse(Config.Window.Backdrop));
        Shell.ApplyConfig(Config);
        Shell.ApplyState(State);
        Shell.Show();
        Engine.Load(Config);
        _tray = new TrayService(this);
        if (configError is not null)
            _tray.Notify("Config error", configError);

        WatchConfig();
        Log.Write("Started.");
    }

    private void ApplyOverrides()
    {
        if (State.AlwaysOnTop.HasValue) Config.Window.AlwaysOnTop = State.AlwaysOnTop.Value;
        if (State.AutoHide.HasValue) Config.Window.AutoHide = State.AutoHide.Value;
        if (EdgeModes.Parse(State.EdgeMode) is { } edgeMode) Config.Window.EdgeMode = EdgeModes.Name(edgeMode);
        if (!string.IsNullOrWhiteSpace(State.Orientation)) Config.Window.Orientation = State.Orientation;
        if (State.BackgroundOpacity.HasValue) Config.Window.BackgroundOpacity = State.BackgroundOpacity.Value;
        if (!string.IsNullOrWhiteSpace(State.Backdrop)) Config.Window.Backdrop = State.Backdrop;
    }

    private const string RestartArg = "--restart";

    /// <summary>The instance we restart from still holds the mutex for a moment.</summary>
    private bool WaitForPreviousInstance()
    {
        try
        {
            return _mutex!.WaitOne(TimeSpan.FromSeconds(5));
        }
        catch (AbandonedMutexException)
        {
            return true; // previous instance exited without releasing: we own it now
        }
    }

    /// <summary>Changes the backdrop style from the menu (saved in state.json, config.json untouched).</summary>
    public void SetBackdrop(BackdropKind kind)
    {
        State.Backdrop = Dwm.Name(kind);
        Config.Window.Backdrop = State.Backdrop;
        SaveState();

        if (Dwm.IsLayered(kind) != Shell.IsLayeredMode)
            Restart();
        else
            Shell.ApplyConfig(Config);
    }

    /// <summary>Layered vs native windows can't be switched in place: start a fresh instance.</summary>
    private void Restart()
    {
        Log.Write("Restarting to switch window kind.");
        ExitApp(() =>
        {
            try
            {
                _mutex?.ReleaseMutex();
            }
            catch
            {
                // not owned / already released
            }

            var exe = Environment.ProcessPath;
            if (exe is not null)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, RestartArg)
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                });
        });
    }

    public void SetBackgroundOpacity(double value)
    {
        Config.Window.BackgroundOpacity = value;
        State.BackgroundOpacity = value;
        Shell.SetBackgroundOpacity(value);
        SaveState();
    }

    public void ReloadConfig()
    {
        Config = ConfigService.Load(out var error);
        Log.Configure(Config.Log);

        // Editing "backdrop" in config.json beats an earlier choice made from the menu.
        if (!string.Equals(Config.Window.Backdrop, _fileBackdrop, StringComparison.OrdinalIgnoreCase))
        {
            State.Backdrop = null;
            _fileBackdrop = Config.Window.Backdrop;
        }

        // Same for "edgeMode" / "autoHide": a file edit beats the menu / header button.
        var fileEdge = FileEdgeKey(Config.Window);
        if (fileEdge != _fileEdgeMode)
        {
            State.EdgeMode = null;
            State.AutoHide = null;
            _fileEdgeMode = fileEdge;
        }

        var fileOrientation = FileOrientationKey(Config.Window);
        if (fileOrientation != _fileOrientation)
        {
            State.Orientation = null;
            _fileOrientation = fileOrientation;
        }

        ApplyOverrides();

        if (Dwm.IsLayered(Dwm.Parse(Config.Window.Backdrop)) != Shell.IsLayeredMode)
        {
            Restart();
            return;
        }

        Shell.ApplyConfig(Config);
        Engine.Load(Config);
        _tray?.RefreshChecks();

        if (error is not null)
            _tray?.Notify("Config error", error);
    }

    public void OpenConfig()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Paths.ConfigPath)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Notify("Cannot open config", ex.Message);
        }
    }

    public void SetAlwaysOnTop(bool value)
    {
        Config.Window.AlwaysOnTop = value;
        State.AlwaysOnTop = value;
        Shell.SetPinned(value);
        SaveState();
        _tray?.RefreshChecks();
    }

    /// <summary>At screen edges: stay / hide to a rail / shrink to compact (saved in state.json).</summary>
    public void SetEdgeMode(EdgeMode mode)
    {
        Config.Window.EdgeMode = EdgeModes.Name(mode);
        Config.Window.AutoHide = mode != EdgeMode.Off;
        State.EdgeMode = Config.Window.EdgeMode;
        State.AutoHide = Config.Window.AutoHide;
        Shell.SetEdgeMode(mode);
        SaveState();
        _tray?.RefreshChecks();
    }

    /// <summary>Manual compact mode on/off (header button, menus).</summary>
    public void SetCompact(bool value)
    {
        State.Compact = value;
        Shell.SetCompact(value);
        SaveState();
        _tray?.RefreshChecks();
    }

    /// <summary>Vertical / horizontal layout of the widget and the compact strip (rotate button, menu).</summary>
    public void SetOrientation(System.Windows.Controls.Orientation orientation)
    {
        var name = ResMonitor.MainWindow.OrientationName(orientation);
        Config.Window.Orientation = name;
        State.Orientation = name;
        Shell.SetOrientation(orientation);
        SaveState();
    }

    public void SetStartup(bool value)
    {
        try
        {
            StartupService.Set(value);
        }
        catch (Exception ex)
        {
            Notify("Startup change failed", ex.Message);
        }

        _tray?.RefreshChecks();
    }

    public void ToggleWindow() => Shell.ToggleWindow();

    public void Notify(string title, string message) => _tray?.Notify(title, message);

    public void UpdateTraySummary(string text, TileStatus status) => _tray?.SetSummary(text);

    public void SaveState()
    {
        try
        {
            Shell.CaptureState(State);
            StateService.Save(State);
        }
        catch (Exception ex)
        {
            Log.Write("SaveState failed: " + ex);
        }
    }

    public void ExitApp() => ExitApp(null);

    private void ExitApp(Action? beforeShutdown)
    {
        IsExiting = true;
        SaveState();

        try
        {
            _tray?.Dispose();
        }
        catch
        {
            // ignored
        }

        Engine.Dispose();
        beforeShutdown?.Invoke();
        Shutdown();
    }

    private void WatchConfig()
    {
        try
        {
            _watcher = new FileSystemWatcher(AppContext.BaseDirectory, "config.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };

            _reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _reloadTimer.Tick += (_, _) =>
            {
                _reloadTimer!.Stop();
                ReloadConfig();
            };

            void Schedule(object sender, FileSystemEventArgs args)
            {
                Dispatcher.Invoke(() =>
                {
                    _reloadTimer!.Stop();
                    _reloadTimer.Start();
                });
            }

            _watcher.Changed += Schedule;
            _watcher.Created += Schedule;
            _watcher.Renamed += Schedule;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Log.Write("Config watcher failed: " + ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _watcher?.Dispose();
            _reloadTimer?.Stop();
            Engine?.Dispose();
            Log.Shutdown();
        }
        catch
        {
            // ignored
        }

        _mutex?.Dispose();
        base.OnExit(e);
    }
}
