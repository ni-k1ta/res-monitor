using System.Drawing;
using System.Drawing.Drawing2D;
using ResMonitor.Models;
using WinForms = System.Windows.Forms;

namespace ResMonitor.Services;

public sealed class TrayService : IDisposable
{
    private readonly App _app;
    private readonly WinForms.NotifyIcon _icon;
    private readonly Icon _generatedIcon;
    private readonly WinForms.ToolStripMenuItem _topItem;
    private readonly WinForms.ToolStripMenuItem _compactItem;
    private readonly WinForms.ToolStripMenuItem _edgeItem;
    private readonly WinForms.ToolStripMenuItem _startupItem;

    public TrayService(App app)
    {
        _app = app;
        _generatedIcon = CreateIcon();

        _icon = new WinForms.NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "ResMonitor",
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip
        {
            BackColor = Color.FromArgb(44, 44, 44),
            ForeColor = Color.FromArgb(255, 255, 255),
            ShowImageMargin = true,
            Renderer = new WinForms.ToolStripProfessionalRenderer(new DarkColorTable()) { RoundedEdges = false }
        };

        var toggle = new WinForms.ToolStripMenuItem("Show / hide widget");
        toggle.Click += (_, _) => OnUi(_app.ToggleWindow);

        var reload = new WinForms.ToolStripMenuItem("Reload config");
        reload.Click += (_, _) => OnUi(_app.ReloadConfig);

        var open = new WinForms.ToolStripMenuItem("Open config.json");
        open.Click += (_, _) => OnUi(_app.OpenConfig);

        _topItem = new WinForms.ToolStripMenuItem("Always on top");
        _topItem.Click += (_, _) => OnUi(() => _app.SetAlwaysOnTop(!_app.Shell.IsPinned));

        _compactItem = new WinForms.ToolStripMenuItem("Compact mode");
        _compactItem.Click += (_, _) => OnUi(() =>
        {
            if (!_app.Shell.IsVisible) _app.ToggleWindow();
            _app.SetCompact(!_app.Shell.IsCompact);
        });

        _edgeItem = new WinForms.ToolStripMenuItem("At screen edges");
        foreach (var (label, mode) in new[]
                 {
                     ("Stay", EdgeMode.Off), ("Hide to a rail", EdgeMode.Hide), ("Shrink to compact", EdgeMode.Compact)
                 })
        {
            var item = new WinForms.ToolStripMenuItem(label) { Tag = mode, ForeColor = Color.White };
            item.Click += (_, _) => OnUi(() => _app.SetEdgeMode(mode));
            _edgeItem.DropDownItems.Add(item);
        }

        _edgeItem.DropDown.BackColor = Color.FromArgb(44, 44, 44);

        _startupItem = new WinForms.ToolStripMenuItem("Run at Windows startup");
        _startupItem.Click += (_, _) => OnUi(() => _app.SetStartup(!StartupService.IsEnabled()));

        var exit = new WinForms.ToolStripMenuItem("Exit");
        exit.Click += (_, _) => OnUi(_app.ExitApp);

        menu.Items.Add(toggle);
        menu.Items.Add(reload);
        menu.Items.Add(open);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_compactItem);
        menu.Items.Add(_edgeItem);
        menu.Items.Add(_topItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exit);

        menu.Opening += (_, _) => RefreshChecks();

        foreach (WinForms.ToolStripItem item in menu.Items)
            item.ForeColor = Color.FromArgb(255, 255, 255);

        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => OnUi(_app.ToggleWindow);

        RefreshChecks();
    }

    public void RefreshChecks()
    {
        _topItem.Checked = _app.Shell.IsPinned;
        _compactItem.Checked = _app.Shell.IsCompact;
        foreach (WinForms.ToolStripMenuItem item in _edgeItem.DropDownItems)
            item.Checked = item.Tag is EdgeMode mode && mode == _app.Shell.EdgeMode;
        _startupItem.Checked = StartupService.IsEnabled();
    }

    public void SetSummary(string text)
    {
        var value = "ResMonitor — " + text;
        _icon.Text = value.Length > 63 ? value[..63] : value;
    }

    public void Notify(string title, string message)
    {
        try
        {
            _icon.ShowBalloonTip(3500, title, message, WinForms.ToolTipIcon.Info);
        }
        catch
        {
            // ignored
        }
    }

    private static void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        if (dispatcher.CheckAccess())
            action();
        else
            dispatcher.Invoke(action);
    }

    private static Icon CreateIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var background = new SolidBrush(Color.FromArgb(255, 12, 16, 23));
            using var path = RoundedRect(new RectangleF(1, 1, 30, 30), 8);
            g.FillPath(background, path);

            using var pen = new Pen(Color.FromArgb(255, 125, 211, 252), 2.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            g.DrawLines(pen, new[]
            {
                new PointF(6.5f, 20.5f),
                new PointF(11.5f, 13.5f),
                new PointF(16f, 19f),
                new PointF(20f, 11f),
                new PointF(25.5f, 16.5f)
            });
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            Native.DestroyIcon(handle);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var diameter = radius * 2;
        path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class DarkColorTable : WinForms.ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(44, 44, 44);
        private static readonly Color Hover = Color.FromArgb(61, 61, 61);
        private static readonly Color Line = Color.FromArgb(64, 64, 64);

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Bg;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _generatedIcon.Dispose();
    }
}
