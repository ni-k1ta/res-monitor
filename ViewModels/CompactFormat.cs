using System.Globalization;
using ResMonitor.Models;

namespace ResMonitor.ViewModels;

/// <summary>Labels and short values for compact mode.</summary>
public static class CompactFormat
{
    /// <summary>Default Segoe Fluent Icons glyph per tile type.</summary>
    private static string? GlyphFor(string type) => type switch
    {
        "cpu" => "",                              // chip
        "ram" or "memory" or "mem" => "",         // memory module
        "gpu" => "",                              // display
        "vram" or "gpumem" => "",
        "gputemp" => "",                          // thermometer
        "disk" or "drive" => "",
        "network" or "net" => "",                 // download arrow (value = download speed)
        "service" or "svc" => "",                 // gears
        "process" or "proc" => "",                // app tiles
        "ping" or "icmp" => "",                   // gauge
        "tcp" or "port" => "",                    // connect
        "host" or "server" => "",                 // network tower
        "vm" or "hyperv" => "",                   // windows
        "http" or "https" or "url" => "",         // globe
        "uptime" => "",                           // clock
        _ => null
    };

    /// <summary>
    /// Compact label: (text, isGlyph). Explicit "icon" wins; disks use their letter; types used by several
    /// tiles (three VMs) use a short title, otherwise every one of them would show the same icon.
    /// </summary>
    public static (string Text, bool IsGlyph) Label(TileConfig cfg, bool typeIsShared)
    {
        if (!string.IsNullOrWhiteSpace(cfg.Icon))
            return ParseIcon(cfg.Icon.Trim());

        var type = cfg.Type.Trim().ToLowerInvariant();
        if (type is "disk" or "drive" && !string.IsNullOrWhiteSpace(cfg.Target))
        {
            var letter = cfg.Target.Trim().TrimEnd('\\');
            return (letter.Length <= 3 ? letter.ToUpperInvariant() : letter[..3], false);
        }

        if (!typeIsShared && GlyphFor(type) is { } glyph)
            return (glyph, true);

        return (ShortTitle(cfg.Title), false);
    }

    /// <summary>"E80F" / "" / "U+E80F" → glyph; anything else is shown as text (max 4 chars).</summary>
    public static (string Text, bool IsGlyph) ParseIcon(string icon)
    {
        var hex = icon;
        if (hex.StartsWith("\\u", StringComparison.OrdinalIgnoreCase) || hex.StartsWith("U+", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];
        else if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];

        if (hex.Length is 4 or 5
            && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
            && code is >= 0xE000 and <= 0xF8FF) // Private Use Area: icon fonts
            return (char.ConvertFromUtf32(code), true);

        // A single char outside the PUA (e.g. an emoji or an already-decoded glyph) is still an icon.
        if (icon.Length == 1 && icon[0] is >= '' and <= '')
            return (icon, true);

        var info = new StringInfo(icon);
        return (info.LengthInTextElements <= 4 ? icon : info.SubstringByTextElements(0, 4), false);
    }

    public static string ShortTitle(string title)
    {
        var t = title.Trim().TrimEnd(':');
        if (t.Length == 0) return "?";
        return t.Length <= 3 ? t : t[..3];
    }

    /// <summary>Main value for compact mode: numbers keep a short unit, state words get shortened.</summary>
    public static (string Value, string Unit, bool IsState) Value(string value, string unit)
    {
        var v = value.Trim();
        if (v.Length == 0 || v == "—") return ("—", "", false);

        if (char.IsDigit(v[0]) || v[0] is '<' or '-' or '>')
            return (v, ShortUnit(unit), false);

        return (ShortWord(v), "", true);
    }

    public static string ShortUnit(string unit) => unit.Trim() switch
    {
        "%" => "%",
        "ms" => "ms",
        "GB free" => "G",
        "GB" => "G",
        "MB" => "M",
        "KB" => "K",
        "B" => "B",
        "B/s" => "B/s",
        "KB/s" => "K/s",
        "MB/s" => "M/s",
        "GB/s" => "G/s",
        "°C" => "°",
        var u when u.Length <= 3 => u,
        var u => u[..3]
    };

    public static string ShortWord(string word) => word.ToLowerInvariant() switch
    {
        "online" or "running" => "on",
        "offline" or "off" or "stopped" => "off",
        "missing" => "miss",
        "no access" or "n/a" or "no vms" => "n/a",
        "error" => "err",
        "starting" => "start",
        "stopping" => "stop",
        "paused" or "pausing" => "pause",
        "saved" => "saved",
        "resuming" => "start",
        var w => w.Length <= 5 ? w : w[..5]
    };
}
