namespace ResMonitor.Models;

public sealed class AppConfig
{
    public WindowConfig Window { get; set; } = new();
    public int RefreshMs { get; set; } = 1000;
    public LogConfig Log { get; set; } = new();
    public List<GroupConfig> Groups { get; set; } = new();
}

/// <summary>Retention for %APPDATA%\ResMonitor\log.txt. Checked at startup, on config reload and every checkIntervalMin.</summary>
public sealed class LogConfig
{
    /// <summary>Max log size in KB; when exceeded the oldest entries are dropped down to ~75%. 0 = no limit.</summary>
    public int MaxSizeKb { get; set; } = 1024;

    /// <summary>Entries older than this are removed. 0 = keep forever.</summary>
    public int MaxAgeDays { get; set; } = 14;

    /// <summary>How often the limits are checked while running (minutes).</summary>
    public int CheckIntervalMin { get; set; } = 60;
}

public sealed class WindowConfig
{
    public double Width { get; set; } = 380;
    public double Opacity { get; set; } = 1.0;
    public bool AlwaysOnTop { get; set; } = true;
    public bool SnapToEdges { get; set; } = true;
    public bool AutoHide { get; set; } = true;
    public int AutoHideDelayMs { get; set; } = 1400;
    public int Columns { get; set; } = 2;

    /// <summary>"system" (Windows accent color) or a hex color like "#7DD3FC".</summary>
    public string Accent { get; set; } = "system";

    /// <summary>acrylic (DWM, default) | blur (legacy acrylic, stays on when inactive) | mica | solid</summary>
    public string Backdrop { get; set; } = "acrylic";

    /// <summary>Dark tint over the backdrop: 0 = pure acrylic (most see-through), 1 = solid.</summary>
    public double BackgroundOpacity { get; set; } = 0.35;

    /// <summary>
    /// What the widget does when docked to a screen edge and the mouse leaves it:
    /// "off" (stays), "hide" (slides into a thin rail) or "compact" (shrinks to a strip of values).
    /// Not set → taken from <see cref="AutoHide"/> (true = "hide").
    /// </summary>
    public string? EdgeMode { get; set; }

    /// <summary>
    /// Layout of both the full widget and the compact strip: "vertical" (default) or "horizontal".
    /// Collapsing at an edge switches it to the edge's orientation; the rotate button switches it too.
    /// </summary>
    public string? Orientation { get; set; }

    /// <summary>Older name of <see cref="Orientation"/> (compact strip only); used when that is not set.</summary>
    public string? CompactOrientation { get; set; }

    /// <summary>
    /// edgeMode "compact": hover time (ms) before the strip expands to the full widget, 0..5000.
    /// Keeps it from expanding when the mouse just passes over it. 0 = expand at once.
    /// </summary>
    public int CompactExpandDelayMs { get; set; } = 250;
}

/// <summary>Behaviour at screen edges.</summary>
public enum EdgeMode
{
    Off,
    Hide,
    Compact
}

public static class EdgeModes
{
    public static EdgeMode? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" or "none" or "stay" or "false" => EdgeMode.Off,
        "hide" or "rail" or "autohide" or "true" => EdgeMode.Hide,
        "compact" => EdgeMode.Compact,
        _ => null
    };

    public static string Name(EdgeMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>edgeMode wins; otherwise the older autoHide flag.</summary>
    public static EdgeMode Resolve(WindowConfig window)
        => Parse(window.EdgeMode) ?? (window.AutoHide ? EdgeMode.Hide : EdgeMode.Off);
}

public sealed class GroupConfig
{
    public string Title { get; set; } = "";
    public List<TileConfig> Tiles { get; set; } = new();
}

public sealed class TileConfig
{
    /// <summary>cpu | ram | gpu | vram | gputemp | disk | network | service | process | ping | tcp | host | vm | http | uptime</summary>
    public string Type { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>Drive letter, service name, process name, host, host:port, URL, GPU name or VM name depending on type.</summary>
    public string? Target { get; set; }

    /// <summary>
    /// Network path for ping/tcp/host: "system" (default routing, i.e. through the VPN when it is on),
    /// "physical" (bypass VPN/TUN via the real adapter) or an adapter name such as "Wi-Fi".
    /// </summary>
    public string? Via { get; set; }

    /// <summary>
    /// Probe chain for ping/tcp/host, first success wins: e.g. "icmp, tcp:22, arp".
    /// "flow:443" is an extra data-flow check run on top of a live host, not a fallback.
    /// </summary>
    public string? Probe { get; set; }

    /// <summary>flow: SNI of the Reality donor site (required when "flow" is in probe).</summary>
    public string? FlowSni { get; set; }

    /// <summary>flow: path to GET on the donor; must return at least flowBytes uncompressed. Default "/".</summary>
    public string? FlowPath { get; set; }

    /// <summary>flow: raw bytes that must arrive for OK. Default 150000.</summary>
    public long? FlowBytes { get; set; }

    /// <summary>flow: no data for this long = cut. Default 4000.</summary>
    public int? FlowStallMs { get; set; }

    /// <summary>flow: period of the (heavy) flow check. Default 30000.</summary>
    public int? FlowIntervalMs { get; set; }

    /// <summary>Own polling period for this tile (ms). Defaults to refreshMs.</summary>
    public int? IntervalMs { get; set; }

    /// <summary>Warning threshold (percent, milliseconds or megabytes depending on type).</summary>
    public double? Warn { get; set; }

    /// <summary>Critical threshold (percent, milliseconds or megabytes depending on type).</summary>
    public double? Crit { get; set; }

    /// <summary>Expected state for service tiles (default: Running).</summary>
    public string? Expect { get; set; }

    public int? TimeoutMs { get; set; }

    /// <summary>Optional accent color override, e.g. "#A78BFA".</summary>
    public string? Color { get; set; }

    /// <summary>
    /// Page opened by a left click on the tile (and "Open page" in its menu), e.g. "192.168.1.1:8080"
    /// or "https://example.com/". http:// is assumed when the scheme is missing.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>cpu / ram / gpu: rows in the "top processes" list inside the tile, 0..5 (default 3, 0 = off).</summary>
    public int? Top { get; set; }

    /// <summary>
    /// Label in compact mode: a Segoe Fluent Icons code ("E80F", "") or short text ("GW", "C:").
    /// Not set → icon by type (text label for disks and for types used by several tiles).
    /// </summary>
    public string? Icon { get; set; }

    /// <summary>false = leave this tile out of compact mode.</summary>
    public bool? Compact { get; set; }
}

public enum DockSide
{
    None,
    Left,
    Right,
    Top,
    Bottom
}

public sealed class WidgetState
{
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = double.NaN;
    public DockSide Dock { get; set; } = DockSide.None;
    public bool Hidden { get; set; }

    /// <summary>User override saved from the tray menu (does not touch config.json).</summary>
    public bool? AlwaysOnTop { get; set; }

    public bool? AutoHide { get; set; }

    public double? BackgroundOpacity { get; set; }

    /// <summary>Backdrop style chosen from the menu; overrides config.json.</summary>
    public string? Backdrop { get; set; }

    /// <summary>off | hide | compact, chosen from the menu / header button; overrides config.json.</summary>
    public string? EdgeMode { get; set; }

    /// <summary>Compact mode switched on manually (header button / menu).</summary>
    public bool? Compact { get; set; }

    /// <summary>vertical | horizontal: layout of the widget and the compact strip.</summary>
    public string? Orientation { get; set; }

    /// <summary>Older builds: compact layout when not docked (read as <see cref="Orientation"/>).</summary>
    public string? CompactOrientation { get; set; }
}
