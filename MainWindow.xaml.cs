using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using ResMonitor.Models;
using ResMonitor.Monitoring;
using ResMonitor.Services;
using ResMonitor.ViewModels;
using EdgeMode = ResMonitor.Models.EdgeMode; // not System.Windows.Media.EdgeMode
using WinForms = System.Windows.Forms;

namespace ResMonitor;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    // The window is a native DWM window now (shadow is drawn by the system), so there is no
    // transparent margin around the card any more.
    private const double ShadowMargin = 0;
    private const double HiddenWidth = 7;

    private readonly MonitorEngine _engine;
    private readonly App _app;
    private readonly DispatcherTimer _hideTimer;

    private AppConfig _config = new();
    private WidgetState _state = new();
    private DockSide _dock = DockSide.None;
    private bool _hidden;
    private EdgeMode _edgeMode = EdgeMode.Hide;
    private double _expandedWidth = 380;

    // Compact mode: shown either manually (pinned: stays until switched off) or automatically by
    // EdgeMode.Compact when the docked widget loses the mouse (expands again on hover).
    private bool _compact;
    private bool _compactPinned;
    private readonly DispatcherTimer _expandTimer;
    private bool _animating;
    private bool _dragging;

    // One layout orientation for both the compact strip and the full widget (rotate button).
    // Collapsing at an edge switches it to the edge's orientation (left/right → vertical,
    // top/bottom → horizontal), so the widget expands again in that orientation; docking a full
    // widget does not change it on the spot.
    private Orientation _orientation = Orientation.Vertical;
    private string? _configOrientation;
    private IntPtr _hwnd;
    private BackdropKind _backdrop = BackdropKind.Acrylic;
    private Brush _accentBrush = new SolidColorBrush(Theme.FallbackAccent);
    private double _backgroundOpacity = 0.35;

    private MenuItem? _menuTop;
    private MenuItem? _menuCompact;
    private MenuItem? _menuRotate;
    private MenuItem? _menuStartup;
    private ContextMenu? _tileMenu;

    public MainWindow(MonitorEngine engine, App app, BackdropKind backdrop)
    {
        _engine = engine;
        _app = app;
        _backdrop = backdrop;

        InitializeComponent();
        DataContext = this;

        IsLayeredMode = Dwm.IsLayered(backdrop);
        if (IsLayeredMode)
        {
            // Truly see-through window: per-pixel alpha via a layered window. No DWM frame here,
            // so the card draws its own rounded corners and hairline border.
            WindowChrome.SetWindowChrome(this, null);
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Card.CornerRadius = new CornerRadius(8);
            Card.BorderThickness = new Thickness(1);
            Card.BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            Rail.CornerRadius = new CornerRadius(3.5);
        }

        _hideTimer = new DispatcherTimer();
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!IsCursorOver() && _tileMenu is not { IsOpen: true } && ContextMenu is not { IsOpen: true })
                CollapseAtEdge();
        };

        // Short hover delay before an edge-compact strip expands: passing the mouse over it doesn't blow it up.
        _expandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) }; // window.compactExpandDelayMs
        _expandTimer.Tick += (_, _) =>
        {
            _expandTimer.Stop();
            if (IsCursorOver() && _compact && !_compactPinned && !IsDragging)
                ExitCompact();
        };

        SizeChanged += (_, _) =>
        {
            // Keep the docked side anchored when the content changes size (compact ↔ full, bottom/right edges).
            // A floating widget that grew (e.g. rotated to horizontal) is pulled back inside the screen.
            if (_hidden || _animating || _dragging || !IsLoaded) return;
            if (_dock != DockSide.None) ApplyDock(_dock);
            else KeepOnScreen();
        };

        _engine.SummaryChanged += OnSummaryChanged;
        ContextMenu = BuildWindowMenu();
        Closing += OnClosing;
    }

    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(MainWindow), new PropertyMetadata(2));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public ObservableCollection<GroupVm> Groups => _engine.Groups;

    public EdgeMode EdgeMode => _edgeMode;
    public bool IsCompact => _compactPinned;
    public bool IsPinned => Topmost;

    /// <summary>Orientation of both the compact strip and the full widget.</summary>
    public Orientation LayoutOrientation => _orientation;

    /// <summary>
    /// Docked to an edge the edge dictates the orientation (it is applied when the widget collapses),
    /// so rotating there would only make the widget jump and flip back: no rotate button / menu item.
    /// </summary>
    public Visibility RotateVisibility => _dock == DockSide.None ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Horizontal full widget: width of one tile column (same as a tile in the vertical layout).</summary>
    public double TileCellWidth => (_expandedWidth - 18) / Math.Max(1, Columns);

    private static Orientation? EdgeOrientation(DockSide side) => side switch
    {
        DockSide.Left or DockSide.Right => Orientation.Vertical,
        DockSide.Top or DockSide.Bottom => Orientation.Horizontal,
        _ => null
    };

    private void RaiseCompactLayout()
    {
        Raise(nameof(LayoutOrientation));
        Raise(nameof(RotateVisibility));
    }

    /// <summary>Changes the layout orientation without moving the window (callers re-dock).</summary>
    private bool SetLayoutOrientation(Orientation orientation)
    {
        if (orientation == _orientation) return false;
        _orientation = orientation;
        if (!_compact && !_hidden) ApplyExpandedSize();
        RaiseCompactLayout();
        return true;
    }

    /// <summary>
    /// Full widget size mode: vertical has the configured width and grows in height; horizontal
    /// sizes to its content both ways (tile columns are <see cref="TileCellWidth"/> wide).
    /// </summary>
    private void ApplyExpandedSize()
    {
        if (_orientation == Orientation.Horizontal)
        {
            SizeToContent = SizeToContent.WidthAndHeight;
        }
        else
        {
            SizeToContent = SizeToContent.Height;
            Width = _expandedWidth;
        }
    }

    /// <summary>A drag is in progress (DragMove loop running or the left button still held).</summary>
    private bool IsDragging => _dragging || Mouse.LeftButton == MouseButtonState.Pressed;

    private double CurrentWidth => ActualWidth > 0 ? ActualWidth : Width;
    private double CurrentHeight => ActualHeight > 0 ? ActualHeight : Height;

    private string _overallText = "starting";
    public string OverallText
    {
        get => _overallText;
        private set
        {
            if (_overallText == value) return;
            _overallText = value;
            Raise();
        }
    }

    private Brush _overallBrush = StatusPalette.Idle;
    public Brush OverallBrush
    {
        get => _overallBrush;
        private set
        {
            if (ReferenceEquals(_overallBrush, value)) return;
            _overallBrush = value;
            Raise();
        }
    }

    // ---------------------------------------------------------------- config

    public void ApplyConfig(AppConfig config)
    {
        _config = config;

        Columns = Math.Clamp(config.Window.Columns, 1, 4);
        Topmost = config.Window.AlwaysOnTop;
        // Native (non-layered) windows can't use Window.Opacity; fade the content instead.
        Layers.Opacity = Math.Clamp(config.Window.Opacity, 0.4, 1);
        _expandedWidth = Math.Clamp(config.Window.Width, 260, 900);

        // Only a changed setting is applied: the orientation also changes at edges, and an unrelated
        // reload (or a style switch) must not flip it back.
        var configOrientation = config.Window.Orientation ?? config.Window.CompactOrientation;
        if (!string.Equals(configOrientation, _configOrientation, StringComparison.OrdinalIgnoreCase))
        {
            _configOrientation = configOrientation;
            if (ParseOrientation(configOrientation) is { } orientation && SetLayoutOrientation(orientation) && IsLoaded)
                ReDockSoon();
        }

        _expandTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(config.Window.CompactExpandDelayMs, 0, 5000));

        var edgeMode = EdgeModes.Resolve(config.Window);
        if (edgeMode != _edgeMode && IsLoaded)
            SetEdgeMode(edgeMode);
        else
            _edgeMode = edgeMode;

        Raise(nameof(TileCellWidth));
        if (!_hidden && !_compact)
            ApplyExpandedSize();

        var accent = Theme.ResolveAccent(config.Window.Accent);
        var accentBrush = new SolidColorBrush(accent);
        accentBrush.Freeze();
        _accentBrush = accentBrush;
        AccentMark.Stroke = accentBrush;

        var rail = new LinearGradientBrush(Theme.Lighten(accent, 0.25), Theme.Darken(accent, 0.25), 90);
        rail.Freeze();
        Rail.Background = rail;

        // Switching between layered and native kinds needs a new window; App restarts for that.
        var backdrop = Dwm.Parse(config.Window.Backdrop);
        if (Dwm.IsLayered(backdrop) == IsLayeredMode)
            _backdrop = backdrop;
        _backgroundOpacity = Math.Clamp(config.Window.BackgroundOpacity, 0, 1);
        ApplyBackdrop(); // no-op until the HWND exists; SourceInitialized applies it then

        UpdatePinVisual();
        RestartHideTimer();
    }

    private void ApplyBackdrop()
    {
        if (_hwnd == IntPtr.Zero) return;

        bool translucent;
        if (IsLayeredMode)
        {
            Dwm.ApplyLayered(_hwnd, _backdrop);
            translucent = true;
        }
        else
        {
            translucent = Dwm.Apply(_hwnd, _backdrop);
        }

        // Translucent: a dark tint layer over whatever is behind (acrylic, or the desktop itself in
        // "clear" mode); its alpha is the user's background opacity. Alpha never drops below 1/255:
        // fully transparent pixels of a layered window would let clicks fall through the widget.
        // Solid / unsupported (transparency effects off): Windows 11 dark flyout color.
        var alpha = (byte)Math.Max(1, Math.Round(Math.Clamp(_backgroundOpacity, 0, 1) * 255));
        var brush = new SolidColorBrush(translucent
            ? Color.FromArgb(alpha, 0x1C, 0x1C, 0x1C)
            : Color.FromRgb(0x20, 0x20, 0x20));
        brush.Freeze();
        Card.Background = brush;
    }

    public double BackgroundOpacity => _backgroundOpacity;

    public bool IsLayeredMode { get; }

    public BackdropKind Backdrop => _backdrop;

    public void SetBackgroundOpacity(double value)
    {
        _backgroundOpacity = Math.Clamp(value, 0, 1);
        ApplyBackdrop();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);

        if (!IsLayeredMode)
        {
            if (source?.CompositionTarget is not null)
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
            Dwm.RemoveCaptionButtons(_hwnd);
        }

        ApplyBackdrop();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Dwm.WM_GETMINMAXINFO:
                // Allow the window to shrink to the thin auto-hide rail.
                Dwm.RelaxMinSize(lParam);
                handled = true;
                return IntPtr.Zero;

            case Dwm.WM_NCACTIVATE when wParam == IntPtr.Zero && _backdrop is BackdropKind.Acrylic or BackdropKind.Mica:
                // DWM drops system backdrops to a flat color for inactive windows. A widget is almost
                // never the active window, so keep the frame painted as "active".
                handled = true;
                return Dwm.DefWindowProc(hwnd, msg, new IntPtr(1), lParam);
        }

        return IntPtr.Zero;
    }

    public void ApplyState(WidgetState state)
    {
        _state = state;
        _dock = state.Dock;

        if (!double.IsNaN(state.Width) && state.Width >= 260)
            _expandedWidth = Math.Clamp(state.Width, 260, 900);

        if (state.AlwaysOnTop.HasValue) Topmost = state.AlwaysOnTop.Value;

        Raise(nameof(TileCellWidth));
        if (!_hidden && !_compact)
            ApplyExpandedSize();

        RaiseCompactLayout();
        UpdatePinVisual();
    }

    public void CaptureState(WidgetState state)
    {
        state.Width = _expandedWidth;
        state.Dock = _dock;
        state.Hidden = _hidden;
        state.AlwaysOnTop = Topmost;
        state.EdgeMode = EdgeModes.Name(_edgeMode);
        state.AutoHide = _edgeMode != EdgeMode.Off; // for older builds
        state.Compact = _compactPinned;
        state.Orientation = OrientationName(_orientation);
        state.CompactOrientation = null; // replaced by Orientation

        if (_hidden && _dock is DockSide.Left or DockSide.Right)
        {
            var wa = GetWorkAreaDip();
            state.Left = _dock == DockSide.Right ? wa.Right + ShadowMargin - _expandedWidth : wa.Left - ShadowMargin;
            state.Top = Top;
        }
        else
        {
            state.Left = Left;
            state.Top = Top;
        }
    }

    public void SetPinned(bool value)
    {
        Topmost = value;
        UpdatePinVisual();
    }

    public void SetEdgeMode(EdgeMode mode)
    {
        _edgeMode = mode;
        _hideTimer.Stop();
        if (_hidden && mode != EdgeMode.Hide) ShowFromRail();
        if (_compact && !_compactPinned && mode != EdgeMode.Compact) ExitCompact();
        UpdatePinVisual();
        RestartHideTimer();
    }

    /// <summary>Header button cycles off → hide → compact → off.</summary>
    public static EdgeMode NextEdgeMode(EdgeMode mode) => mode switch
    {
        EdgeMode.Off => EdgeMode.Hide,
        EdgeMode.Hide => EdgeMode.Compact,
        _ => EdgeMode.Off
    };

    private void UpdatePinVisual()
    {
        var muted = (Brush)FindResource("Muted");
        PinButton.Foreground = Topmost ? _accentBrush : muted;

        AutoHideButton.Foreground = _edgeMode == EdgeMode.Off ? muted : _accentBrush;
        AutoHideButton.Content = _edgeMode == EdgeMode.Compact ? "" : "";
        AutoHideButton.ToolTip = _edgeMode switch
        {
            EdgeMode.Hide => "At screen edges: hide to a rail (left/right edge)\nClick: switch to compact",
            EdgeMode.Compact => "At screen edges: shrink to compact (any edge)\nClick: switch off",
            _ => "At screen edges: stay as is\nClick: hide to a rail"
        };

        CompactButton.Foreground = _compactPinned ? _accentBrush : muted;
    }

    public static string OrientationName(Orientation orientation)
        => orientation == Orientation.Horizontal ? "horizontal" : "vertical";

    private static Orientation? ParseOrientation(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "horizontal" or "h" or "row" => Orientation.Horizontal,
        "vertical" or "v" or "column" => Orientation.Vertical,
        _ => null
    };

    // ------------------------------------------------------------- window life

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var wa = GetWorkAreaDip();
        MaxHeight = Math.Max(320, wa.Height - 32);
        MaxWidth = Math.Max(400, wa.Width - 16);
        ContentScroll.MaxHeight = Math.Max(200, wa.Height - 150);

        // Restore manual compact mode before positioning, so the strip (not the full card) is placed.
        if (_state.Compact == true)
        {
            EnterCompact(pinned: true);
            UpdateLayout();
        }

        if (_dock != DockSide.None)
        {
            ApplyDock(_dock);
        }
        else if (!double.IsNaN(_state.Left) && !double.IsNaN(_state.Top))
        {
            Left = Clamp(_state.Left, wa.Left - ShadowMargin, Math.Max(wa.Left - ShadowMargin, wa.Right - CurrentWidth + ShadowMargin));
            Top = Clamp(_state.Top, wa.Top - ShadowMargin, Math.Max(wa.Top - ShadowMargin, wa.Bottom - ActualHeight + ShadowMargin));
        }
        else
        {
            Left = wa.Right - CurrentWidth + ShadowMargin - 10;
            Top = wa.Top + 48;
        }

        RestartHideTimer();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_app.IsExiting) return;

        e.Cancel = true;
        Hide();
    }

    public void ToggleWindow()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }

        Show();
        if (_hidden) ShowFromRail();
        Activate();
    }

    // -------------------------------------------------------------- dragging

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _app.ToggleWindow();
            return;
        }

        DragWidget();
    }

    private void DragWidget()
    {
        // Hovering a compact strip at an edge expands it after a delay; never in the middle of a drag
        // (the window would grow while it is being moved). After the drop it waits for a new hover.
        _expandTimer.Stop();
        _dragging = true;
        try
        {
            DragMove();
        }
        catch
        {
            // DragMove can throw if the button was released early.
        }
        finally
        {
            _dragging = false;
        }

        _dock = DockSide.None;
        SnapToEdges();
        RaiseCompactLayout();

        // An edge-compact strip dragged away from the edge has no edge to belong to: show the full widget.
        if (_compact && !_compactPinned && _dock == DockSide.None)
            ExitCompact();
        else if (_compact)
            ReDockSoon();

        _app.SaveState();
        RestartHideTimer();
    }

    private void SnapToEdges()
    {
        if (!_config.Window.SnapToEdges)
            return;

        var wa = GetWorkAreaDip();
        const double snap = 24;

        // Near an edge, or dragged past it.
        if (Left - wa.Left <= snap)
            ApplyDock(DockSide.Left);
        else if (wa.Right - (Left + CurrentWidth) <= snap)
            ApplyDock(DockSide.Right);
        else if (Top - wa.Top <= snap)
            ApplyDock(DockSide.Top);
        else if (wa.Bottom - (Top + CurrentHeight) <= snap)
            ApplyDock(DockSide.Bottom);
    }

    private void ApplyDock(DockSide side)
    {
        var wa = GetWorkAreaDip();
        var width = CurrentWidth;
        var height = CurrentHeight;
        var changed = _dock != side;
        _dock = side;

        switch (side)
        {
            case DockSide.Left:
                Left = wa.Left - ShadowMargin;
                Top = Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - height));
                break;
            case DockSide.Right:
                Left = wa.Right - width + ShadowMargin;
                Top = Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - height));
                break;
            case DockSide.Top:
                Top = wa.Top - ShadowMargin;
                Left = Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - width));
                break;
            case DockSide.Bottom:
                Top = wa.Bottom - height + ShadowMargin;
                Left = Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - width));
                break;
        }

        if (changed)
        {
            // A compact strip takes the orientation of its new edge at once; a full widget keeps
            // its layout until it collapses (no flipping while it is being docked).
            if (_compact && EdgeOrientation(side) is { } edge && SetLayoutOrientation(edge))
                ReDockSoon();
            RaiseCompactLayout();
        }
    }

    /// <summary>Floating window after a size change: pull it back inside the work area.</summary>
    private void KeepOnScreen()
    {
        var wa = GetWorkAreaDip();
        Left = Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - CurrentWidth));
        Top = Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - CurrentHeight));
    }

    /// <summary>After the window re-sized to new content (SizeToContent runs in the next layout pass).</summary>
    private void ReDockSoon()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_hidden) return;
            if (_dock != DockSide.None) ApplyDock(_dock);
            else KeepOnScreen();
            RestartHideTimer();
            _app.SaveState();
        });
    }

    // ------------------------------------------------------------- auto hide

    private void RestartHideTimer()
    {
        _hideTimer.Stop();

        if (_hidden || _compact) return;
        var eligible = _edgeMode switch
        {
            EdgeMode.Hide => _dock is DockSide.Left or DockSide.Right,
            EdgeMode.Compact => _dock != DockSide.None,
            _ => false
        };
        if (!eligible) return;

        _hideTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.Window.AutoHideDelayMs, 300, 30000));
        _hideTimer.Start();
    }

    /// <summary>
    /// Real cursor position check. IsMouseOver only updates when the mouse moves, so after the window
    /// grows under a still cursor (expand from compact/rail) it would wrongly report "not over".
    /// </summary>
    private bool IsCursorOver()
    {
        if (IsMouseOver) return true;
        if (PresentationSource.FromVisual(this) is null) return false;
        try
        {
            var screen = WinForms.Control.MousePosition;
            var p = PointFromScreen(new Point(screen.X, screen.Y));
            return p.X >= 0 && p.Y >= 0 && p.X < ActualWidth && p.Y < ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private void CollapseAtEdge()
    {
        if (IsCursorOver()) return;
        if (_edgeMode == EdgeMode.Hide)
            HideToRail();
        else if (_edgeMode == EdgeMode.Compact && _dock != DockSide.None)
            EnterCompact(pinned: false);
    }

    private void HideToRail()
    {
        if (_hidden || _compact || _edgeMode != EdgeMode.Hide) return;
        if (_dock is not (DockSide.Left or DockSide.Right)) return;
        if (IsCursorOver()) return;

        _hidden = true;

        // A horizontal widget sizes its width to content; the slide animates Width, so fix it first.
        if (SizeToContent != SizeToContent.Height)
        {
            var width = CurrentWidth;
            SizeToContent = SizeToContent.Height;
            Width = width;
        }

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(130));
        fade.Completed += (_, _) =>
        {
            if (!_hidden) return;
            Card.Visibility = Visibility.Collapsed;
            Rail.Visibility = Visibility.Visible;
            Dwm.SetSmallCorners(_hwnd, true);

            // Rails are on left/right edges: the widget comes back vertical. Switched while the
            // card is invisible, so the relayout isn't seen.
            if (EdgeOrientation(_dock) is { } edge && SetLayoutOrientation(edge))
                _app.SaveState();
        };
        Card.BeginAnimation(OpacityProperty, fade);

        var wa = GetWorkAreaDip();
        var targetWidth = HiddenWidth;
        var targetLeft = _dock == DockSide.Right
            ? wa.Right + ShadowMargin - targetWidth
            : wa.Left - ShadowMargin;

        AnimateWindow(targetLeft, targetWidth);
        _app.SaveState();
    }

    private void ShowFromRail()
    {
        if (!_hidden) return;

        _hidden = false;
        Rail.Visibility = Visibility.Collapsed;
        Card.Visibility = Visibility.Visible;
        Dwm.SetSmallCorners(_hwnd, false);
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));

        var wa = GetWorkAreaDip();
        var targetLeft = _dock == DockSide.Right
            ? wa.Right + ShadowMargin - _expandedWidth
            : wa.Left - ShadowMargin;

        AnimateWindow(targetLeft, _expandedWidth, () =>
        {
            if (_orientation == Orientation.Horizontal && !_hidden && !_compact)
            {
                ApplyExpandedSize();
                ReDockSoon();
            }
        });
        _app.SaveState();
    }

    private void AnimateWindow(double targetLeft, double targetWidth, Action? completed = null)
    {
        var duration = TimeSpan.FromMilliseconds(190);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var widthAnimation = new DoubleAnimation(Width, targetWidth, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        var leftAnimation = new DoubleAnimation(Left, targetLeft, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        widthAnimation.Completed += (_, _) =>
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);
            Width = targetWidth;
            Left = targetLeft;
            _animating = false;
            completed?.Invoke();
        };

        _animating = true;
        BeginAnimation(WidthProperty, widthAnimation);
        BeginAnimation(LeftProperty, leftAnimation);
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        _hideTimer.Stop();
        if (_hidden)
        {
            ShowFromRail();
        }
        else if (_compact && !_compactPinned && !IsDragging)
        {
            _expandTimer.Stop();
            if (_expandTimer.Interval <= TimeSpan.Zero)
                ExitCompact(); // compactExpandDelayMs: 0
            else
                _expandTimer.Start();
        }
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        _expandTimer.Stop();
        RestartHideTimer();
    }

    // ----------------------------------------------------------- compact mode

    /// <summary>Manual compact mode (header button, menus). Stays until switched off.</summary>
    public void SetCompact(bool on)
    {
        if (on) EnterCompact(pinned: true);
        else ExitCompact();
    }

    private void EnterCompact(bool pinned)
    {
        _hideTimer.Stop();
        _expandTimer.Stop();
        if (pinned) _compactPinned = true;

        // At an edge the strip follows the edge; the full widget will come back the same way.
        if (EdgeOrientation(_dock) is { } edge)
            SetLayoutOrientation(edge);

        if (_hidden)
        {
            // Leaving the rail instantly: compact replaces it.
            _hidden = false;
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = 1;
            Card.Visibility = Visibility.Visible;
            Rail.Visibility = Visibility.Collapsed;
            Dwm.SetSmallCorners(_hwnd, false);
        }

        if (!_compact)
        {
            _compact = true;
            _animating = false;
            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);

            Body.Visibility = Visibility.Collapsed;
            CompactView.Visibility = Visibility.Visible;
            SizeToContent = SizeToContent.WidthAndHeight;
            CompactView.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        }

        RaiseCompactLayout();
        UpdatePinVisual();
        ReDockSoon();
    }

    private void ExitCompact()
    {
        _expandTimer.Stop();
        _compactPinned = false;
        UpdatePinVisual();
        if (!_compact) return;

        _compact = false;
        CompactView.Visibility = Visibility.Collapsed;
        Body.Visibility = Visibility.Visible;
        ApplyExpandedSize();
        Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        ReDockSoon();
    }

    /// <summary>Rotate button / menu: switches the strip and the full widget alike.</summary>
    public void SetOrientation(Orientation orientation)
    {
        if (SetLayoutOrientation(orientation))
            ReDockSoon();
    }

    private void CompactView_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _app.SetCompact(false);
            e.Handled = true;
            return;
        }

        DragWidget();
        e.Handled = true;
    }

    private void Compact_Click(object sender, RoutedEventArgs e) => _app.SetCompact(true);

    private void CompactExpand_Click(object sender, RoutedEventArgs e) => _app.SetCompact(false);

    private void Rotate_Click(object sender, RoutedEventArgs e) => ToggleOrientation();

    private void ToggleOrientation()
    {
        if (_dock != DockSide.None) return; // the edge decides (see RotateVisibility)
        _app.SetOrientation(_orientation == Orientation.Vertical ? Orientation.Horizontal : Orientation.Vertical);
    }

    // ---------------------------------------------------------------- buttons

    private void Pin_Click(object sender, RoutedEventArgs e) => _app.SetAlwaysOnTop(!Topmost);

    private void AutoHide_Click(object sender, RoutedEventArgs e) => _app.SetEdgeMode(NextEdgeMode(_edgeMode));

    private void Config_Click(object sender, RoutedEventArgs e) => _app.OpenConfig();

    private void Hide_Click(object sender, RoutedEventArgs e) => Hide();

    // ------------------------------------------------------------- tile menu

    /// <summary>Tile with a "url" that got the left button down; the page opens on button up over the same tile.</summary>
    private TileVm? _pressedTile;

    private void Tile_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
        {
            _pressedTile = e.ClickCount == 1 && sender is FrameworkElement { DataContext: TileVm { Url: not null } pressed }
                ? pressed
                : null;
            if (_pressedTile is not null) e.Handled = true;
            return;
        }

        _pressedTile = null;
        if (sender is FrameworkElement { DataContext: TileVm vm })
        {
            try
            {
                Clipboard.SetText($"{vm.Title}: {vm.Value} {vm.Unit}".Trim());
            }
            catch
            {
                // clipboard may be locked by another process
            }
        }

        e.Handled = true;
    }

    private void Tile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pressed = _pressedTile;
        _pressedTile = null;

        if (pressed is null) return;
        if (sender is not FrameworkElement { DataContext: TileVm vm } element || !ReferenceEquals(vm, pressed)) return;
        if (!element.IsMouseOver) return; // pressed here, released elsewhere: cancelled

        OpenTileUrl(vm);
        e.Handled = true;
    }

    private void OpenTileUrl(TileVm vm)
    {
        if (vm.Url is not { } url) return;
        try
        {
            Links.Open(url);
        }
        catch (Exception ex)
        {
            _app.Notify("Cannot open page", $"{url}\n{ex.Message}");
        }
    }

    private void Tile_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TileVm vm } element) return;

        var menu = new ContextMenu();

        var copy = new MenuItem { Header = "Copy value" };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText($"{vm.Title}: {vm.Value} {vm.Unit}".Trim());
            }
            catch
            {
                // ignored
            }
        };
        menu.Items.Add(copy);

        if (vm.Url is { } url)
        {
            var openPage = new MenuItem { Header = "Open page", InputGestureText = Links.Display(url), ToolTip = url };
            openPage.Click += (_, _) => OpenTileUrl(vm);
            menu.Items.Add(openPage);
        }

        var type = vm.Config.Type.Trim().ToLowerInvariant();
        if (type is "service" or "svc" && !string.IsNullOrWhiteSpace(vm.Config.Target))
        {
            menu.Items.Add(new Separator());

            var start = new MenuItem { Header = "Start service" };
            start.Click += (_, _) => RunServiceAction(vm, start: true);

            var stop = new MenuItem { Header = "Stop service" };
            stop.Click += (_, _) => RunServiceAction(vm, start: false);

            menu.Items.Add(start);
            menu.Items.Add(stop);
        }
        else if (type is "vm" or "hyperv")
        {
            menu.Items.Add(new Separator());
            var manager = new MenuItem { Header = "Open Hyper-V Manager" };
            manager.Click += (_, _) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("virtmgmt.msc")
                    {
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    _app.Notify("Cannot open Hyper-V Manager", ex.Message);
                }
            };
            menu.Items.Add(manager);
        }

        _tileMenu = menu;
        menu.Closed += (_, _) => _tileMenu = null;
        menu.PlacementTarget = element;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private async void RunServiceAction(TileVm vm, bool start)
    {
        var name = vm.Config.Target ?? "";
        try
        {
            await Task.Run(() =>
            {
                if (start) Native.StartServiceByName(name);
                else Native.StopServiceByName(name);
            });

            _app.Notify("ResMonitor", $"{(start ? "Start" : "Stop")} requested for {name}");
        }
        catch (Exception ex)
        {
            _app.Notify("Service action failed", ex.Message);
        }
    }

    // ------------------------------------------------------------------ menu

    private ContextMenu BuildWindowMenu()
    {
        var menu = new ContextMenu();

        var toggle = new MenuItem { Header = "Show / hide" };
        toggle.Click += (_, _) => _app.ToggleWindow();

        var reload = new MenuItem { Header = "Reload config" };
        reload.Click += (_, _) => _app.ReloadConfig();

        var open = new MenuItem { Header = "Open config.json" };
        open.Click += (_, _) => _app.OpenConfig();

        _menuTop = new MenuItem { Header = "Always on top", IsCheckable = true };
        _menuTop.Click += (_, _) => _app.SetAlwaysOnTop(!Topmost);

        _menuCompact = new MenuItem { Header = "Compact mode", IsCheckable = true };
        _menuCompact.Click += (_, _) => _app.SetCompact(!_compactPinned);

        _menuRotate = new MenuItem { Header = "Vertical / horizontal layout" };
        _menuRotate.Click += (_, _) => ToggleOrientation();

        // At screen edges: Stay / Hide / Compact (segmented, like Style).
        var edgeSegments = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0) };
        var edgeButtons = new List<(Button Button, EdgeMode Mode)>();
        foreach (var (label, mode) in new[] { ("Stay", EdgeMode.Off), ("Hide", EdgeMode.Hide), ("Compact", EdgeMode.Compact) })
        {
            var button = new Button
            {
                Content = label,
                Style = (Style)Application.Current.FindResource("SegmentButton")
            };
            button.Click += (_, _) =>
            {
                _app.SetEdgeMode(mode);
                foreach (var (b, m) in edgeButtons)
                    b.Tag = m == _edgeMode ? "selected" : null;
            };
            edgeButtons.Add((button, mode));
            edgeSegments.Children.Add(button);
        }

        var edgeRow = new DockPanel();
        DockPanel.SetDock(edgeSegments, Dock.Right);
        edgeRow.Children.Add(edgeSegments);
        edgeRow.Children.Add(new TextBlock { Text = "At edges", VerticalAlignment = VerticalAlignment.Center });
        var edgeItem = new MenuItem
        {
            Header = edgeRow,
            StaysOpenOnClick = true,
            ToolTip = "When docked to a screen edge and the mouse leaves:\n" +
                      "Stay — nothing; Hide — slide into a thin rail (left/right);\n" +
                      "Compact — shrink to a strip of values (any edge)"
        };

        _menuStartup = new MenuItem { Header = "Run at Windows startup", IsCheckable = true };
        _menuStartup.Click += (_, _) => _app.SetStartup(!StartupService.IsEnabled());

        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) => _app.ExitApp();

        // Background opacity slider (live preview, saved to state.json when the menu closes).
        var opacityValue = new TextBlock
        {
            Width = 34,
            TextAlignment = TextAlignment.Right,
            Foreground = (Brush)FindResource("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Width = 120,
            Margin = new Thickness(10, 0, 4, 0),
            IsMoveToPointEnabled = true,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.FindResource("FluentSlider")
        };
        slider.ValueChanged += (_, args) =>
        {
            opacityValue.Text = $"{args.NewValue:0}%";
            SetBackgroundOpacity(args.NewValue / 100);
        };
        var opacityRow = new DockPanel();
        DockPanel.SetDock(opacityValue, Dock.Right);
        DockPanel.SetDock(slider, Dock.Right);
        opacityRow.Children.Add(opacityValue);
        opacityRow.Children.Add(slider);
        opacityRow.Children.Add(new TextBlock { Text = "Background", VerticalAlignment = VerticalAlignment.Center });
        var opacityItem = new MenuItem { Header = opacityRow, StaysOpenOnClick = true };

        // Backdrop style: segmented control. Acrylic/Solid are native DWM windows,
        // Clear is a layered (truly see-through) window — switching kinds restarts the widget.
        var openedOpacity = 0d;
        var segments = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0) };
        var styleButtons = new List<(Button Button, BackdropKind Kind)>();
        foreach (var (label, kind) in new[]
                 {
                     ("Acrylic", BackdropKind.Acrylic), ("Clear", BackdropKind.Clear), ("Solid", BackdropKind.Solid)
                 })
        {
            var button = new Button
            {
                Content = label,
                Style = (Style)Application.Current.FindResource("SegmentButton")
            };
            button.Click += (_, _) =>
            {
                if (kind == _backdrop) return;
                // Persist a slider change first: switching kinds restarts the app right away.
                if (Math.Abs(openedOpacity - _backgroundOpacity) > 0.001)
                {
                    _app.SetBackgroundOpacity(_backgroundOpacity);
                    openedOpacity = _backgroundOpacity;
                }

                menu.IsOpen = false;
                _app.SetBackdrop(kind);
            };
            styleButtons.Add((button, kind));
            segments.Children.Add(button);
        }

        var styleRow = new DockPanel();
        DockPanel.SetDock(segments, Dock.Right);
        styleRow.Children.Add(segments);
        styleRow.Children.Add(new TextBlock { Text = "Style", VerticalAlignment = VerticalAlignment.Center });
        var styleItem = new MenuItem { Header = styleRow, StaysOpenOnClick = true };

        menu.Items.Add(toggle);
        menu.Items.Add(reload);
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(_menuCompact);
        menu.Items.Add(_menuRotate);
        menu.Items.Add(edgeItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_menuTop);
        menu.Items.Add(_menuStartup);
        menu.Items.Add(new Separator());
        menu.Items.Add(styleItem);
        menu.Items.Add(opacityItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);

        menu.Opened += (_, _) =>
        {
            if (_menuTop is not null) _menuTop.IsChecked = Topmost;
            if (_menuCompact is not null) _menuCompact.IsChecked = _compactPinned;
            if (_menuRotate is not null)
                _menuRotate.Visibility = RotateVisibility;
            if (_menuStartup is not null) _menuStartup.IsChecked = StartupService.IsEnabled();
            foreach (var (button, mode) in edgeButtons)
                button.Tag = mode == _edgeMode ? "selected" : null;
            openedOpacity = _backgroundOpacity;
            foreach (var (button, kind) in styleButtons)
                button.Tag = kind == _backdrop ? "selected" : null;
            slider.Value = Math.Round(_backgroundOpacity * 100);
            opacityValue.Text = $"{slider.Value:0}%";
        };
        menu.Closed += (_, _) =>
        {
            if (Math.Abs(openedOpacity - _backgroundOpacity) > 0.001)
                _app.SetBackgroundOpacity(_backgroundOpacity);
            RestartHideTimer();
        };

        return menu;
    }

    // ---------------------------------------------------------------- helpers

    private void OnSummaryChanged(TileStatus worst, int bad)
    {
        OverallBrush = StatusPalette.For(worst);
        OverallText = worst switch
        {
            TileStatus.Ok => "all good",
            TileStatus.Warn => $"{bad} warning{(bad == 1 ? "" : "s")}",
            TileStatus.Crit => $"{bad} critical",
            TileStatus.Down => $"{bad} down",
            _ => "starting"
        };

        _app.UpdateTraySummary(OverallText, worst);
    }

    private Rect GetWorkAreaDip()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var screen = handle != IntPtr.Zero ? WinForms.Screen.FromHandle(handle) : WinForms.Screen.PrimaryScreen;
        var area = screen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);

        var source = PresentationSource.FromVisual(this);
        var matrix = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

        var topLeft = matrix.Transform(new Point(area.Left, area.Top));
        var bottomRight = matrix.Transform(new Point(area.Right, area.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private static double Clamp(double value, double min, double max)
        => max < min ? min : Math.Clamp(value, min, max);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
