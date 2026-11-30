using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ResMonitor.Models;
using ResMonitor.Monitoring;
using ResMonitor.Services;

namespace ResMonitor.ViewModels;

public static class Theme
{
    /// <summary>Windows 11 default dark-theme accent (AccentFillColorDefault on dark).</summary>
    public static readonly Color FallbackAccent = Color.FromRgb(0x60, 0xCD, 0xFF);

    /// <summary>"system" / empty → Windows accent color (light variant, readable on dark); otherwise a hex color.</summary>
    public static Color ResolveAccent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is "system" or "auto")
            return SystemAccent();

        return StatusPalette.ParseColor(value, SystemAccent());
    }

    public static Color SystemAccent()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");

            // AccentPalette: 8 x RGBA, [0] Light3, [1] Light2, [2] Light1, [3] base, ...
            if (key?.GetValue("AccentPalette") is byte[] { Length: >= 8 } palette)
                return Color.FromRgb(palette[4], palette[5], palette[6]);
        }
        catch
        {
            // fall through
        }

        return FallbackAccent;
    }

    public static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)(c.R + (255 - c.R) * amount),
        (byte)(c.G + (255 - c.G) * amount),
        (byte)(c.B + (255 - c.B) * amount));

    public static Color Darken(Color c, double amount) => Color.FromRgb(
        (byte)(c.R * (1 - amount)),
        (byte)(c.G * (1 - amount)),
        (byte)(c.B * (1 - amount)));
}

public static class StatusPalette
{
    // Fluent (Windows 11) dark-theme system colors.
    public static readonly Brush Ok = Freeze("#6CCB5F");
    public static readonly Brush Warn = Freeze("#FCE100");
    public static readonly Brush Crit = Freeze("#FF99A4");
    public static readonly Brush Down = Freeze("#FF6B78");
    public static readonly Brush Idle = Freeze("#8A8A8A");

    public static Brush For(TileStatus status) => status switch
    {
        TileStatus.Ok => Ok,
        TileStatus.Warn => Warn,
        TileStatus.Crit => Crit,
        TileStatus.Down => Down,
        _ => Idle
    };

    public static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return fallback;
        }
    }

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class TileVm : INotifyPropertyChanged
{
    private string _value = "—";
    private string _unit = "";
    private string _sub = "";
    private double _percent;
    private TileStatus _status = TileStatus.Idle;
    private double[] _sparkData = Array.Empty<double>();
    private string _tip = "";

    public const double TopRowHeight = 12;

    private string _unitNote = "";
    private IReadOnlyList<TopItem> _top = Array.Empty<TopItem>();

    public TileVm(TileConfig config, Brush defaultAccent)
    {
        Config = config;
        AccentBrush = string.IsNullOrWhiteSpace(config.Color)
            ? defaultAccent
            : new SolidColorBrush(StatusPalette.ParseColor(config.Color, Colors.DeepSkyBlue));
        Url = Links.Normalize(config.Url);
        TopRows = TopList.RowsFor(config);
    }

    public TileConfig Config { get; }
    public string Title => Config.Title;
    public Brush AccentBrush { get; }

    /// <summary>Normalized page to open on click, or null.</summary>
    public string? Url { get; }

    public Cursor? Cursor => Url is null ? null : Cursors.Hand;

    /// <summary>Rows reserved for the top-processes list (0 = no list).</summary>
    public int TopRows { get; }

    /// <summary>Fixed height, so the tile does not jump when fewer processes are busy.</summary>
    public double TopHeight => TopRows * TopRowHeight;

    public Visibility TopVisibility => TopRows > 0 ? Visibility.Visible : Visibility.Collapsed;

    public IReadOnlyList<TopItem> Top
    {
        get => _top;
        set
        {
            value ??= Array.Empty<TopItem>();
            if (_top.SequenceEqual(value)) return;
            _top = value;
            Raise(nameof(Top));
        }
    }

    public string UnitNote
    {
        get => _unitNote;
        set
        {
            if (Set(ref _unitNote, value))
                Raise(nameof(UnitNoteVisibility));
        }
    }

    public Visibility UnitNoteVisibility => _unitNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Value
    {
        get => _value;
        set
        {
            if (Set(ref _value, value))
            {
                Raise(nameof(ValueFontSize));
                RaiseCompact();
            }
        }
    }

    public double ValueFontSize => _value.Length switch
    {
        >= 9 => 15,
        >= 7 => 18,
        >= 6 => 20,
        _ => 23
    };
    public string Unit
    {
        get => _unit;
        set
        {
            if (Set(ref _unit, value))
                RaiseCompact();
        }
    }
    public string Sub { get => _sub; set => Set(ref _sub, value); }
    public double Percent { get => _percent; set => Set(ref _percent, value); }
    public string Tip { get => _tip; set => Set(ref _tip, value); }

    public TileStatus Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value))
            {
                Raise(nameof(StatusBrush));
                Raise(nameof(MeterBrush));
                RaiseCompact();
            }
        }
    }

    // ------------------------------------------------------------ compact mode

    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily LabelFont = new("Segoe UI Variable Small, Segoe UI");
    private static readonly Brush ValueText = Frozen(Colors.White);
    private static readonly Brush LabelText = Frozen(Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF));

    private string _compactLabel = "?";
    private bool _compactLabelIsGlyph;

    /// <summary>Called by the engine once it knows which types are shared by several tiles.</summary>
    public void SetCompactLabel(string text, bool isGlyph)
    {
        _compactLabel = text;
        _compactLabelIsGlyph = isGlyph;
        Raise(nameof(CompactLabel));
        Raise(nameof(CompactLabelFont));
        Raise(nameof(CompactLabelSize));
        Raise(nameof(CompactLabelWeight));
    }

    public string CompactLabel => _compactLabel;
    public FontFamily CompactLabelFont => _compactLabelIsGlyph ? IconFont : LabelFont;
    public double CompactLabelSize => _compactLabelIsGlyph ? 14 : 10.5;
    public FontWeight CompactLabelWeight => _compactLabelIsGlyph ? FontWeights.Normal : FontWeights.SemiBold;

    public Visibility CompactVisibility => Config.Compact == false ? Visibility.Collapsed : Visibility.Visible;

    private (string Value, string Unit, bool IsState) CompactParts => CompactFormat.Value(_value, _unit);

    public string CompactValue => CompactParts.Value;
    public string CompactUnit => CompactParts.Unit;

    /// <summary>White normally; status color when something is wrong; state words (on/off) always in status color.</summary>
    public Brush CompactValueBrush => Status is TileStatus.Warn or TileStatus.Crit or TileStatus.Down || CompactParts.IsState && Status != TileStatus.Idle
        ? StatusPalette.For(Status)
        : ValueText;

    public Brush CompactLabelBrush => Status is TileStatus.Warn or TileStatus.Crit or TileStatus.Down
        ? StatusPalette.For(Status)
        : LabelText;

    /// <summary>Percent-type tiles (cpu, ram, gpu, disk) get a thin load bar under the value.</summary>
    public Visibility CompactBarVisibility => Config.Type.Trim().ToLowerInvariant()
        is "cpu" or "ram" or "memory" or "mem" or "gpu" or "vram" or "gpumem" or "disk" or "drive"
        ? Visibility.Visible
        : Visibility.Collapsed;

    private void RaiseCompact()
    {
        Raise(nameof(CompactValue));
        Raise(nameof(CompactUnit));
        Raise(nameof(CompactValueBrush));
        Raise(nameof(CompactLabelBrush));
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public Brush StatusBrush => StatusPalette.For(Status);

    public double[] SparkData
    {
        get => _sparkData;
        set
        {
            var had = _sparkData.Length > 0;
            if (Set(ref _sparkData, value) && had != value.Length > 0)
                RaiseLayout();
        }
    }

    private double? _meter;
    private string _meterLeft = "";
    private string _meterRight = "";

    /// <summary>Fill bar 0..100, or null for no bar.</summary>
    public double? Meter
    {
        get => _meter;
        set
        {
            var had = _meter.HasValue;
            if (Set(ref _meter, value) && had != value.HasValue)
                RaiseLayout();
        }
    }

    public string MeterLeft { get => _meterLeft; set => Set(ref _meterLeft, value); }
    public string MeterRight { get => _meterRight; set => Set(ref _meterRight, value); }

    private bool HasSpark => _sparkData.Length > 0;
    private bool HasMeter => _meter.HasValue;

    /// <summary>State-only tiles (services, VMs) don't reserve chart space at all.</summary>
    public Visibility ChartVisibility => HasSpark || HasMeter ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SparkVisibility => HasSpark ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MeterVisibility => HasMeter ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Meter-only tiles (disks) use the chart area for a caption above the bar.</summary>
    public Visibility MeterLabelVisibility => HasMeter && !HasSpark ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Bar uses the accent color, switching to the status color when something is wrong.</summary>
    public Brush MeterBrush => Status is TileStatus.Warn or TileStatus.Crit or TileStatus.Down
        ? StatusPalette.For(Status)
        : AccentBrush;

    private void RaiseLayout()
    {
        Raise(nameof(ChartVisibility));
        Raise(nameof(SparkVisibility));
        Raise(nameof(MeterVisibility));
        Raise(nameof(MeterLabelVisibility));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class GroupVm
{
    public GroupVm(string title, ObservableCollection<TileVm> tiles)
    {
        Title = title;
        Tiles = tiles;
    }

    public string Title { get; }
    public ObservableCollection<TileVm> Tiles { get; }
}
