using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ResMonitor.Models;

namespace ResMonitor.Services;

public static class Paths
{
    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ResMonitor");

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");
    public static string StatePath => Path.Combine(DataDir, "state.json");
    public static string LogPath => Path.Combine(DataDir, "log.txt");

    public static void EnsureDataDir()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
        }
        catch
        {
            // ignored
        }
    }
}

public static class Log
{
    private const string StampFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly object Gate = new();
    private static long _maxBytes = 1024 * 1024;
    private static int _maxAgeDays = 14;
    private static System.Threading.Timer? _timer;

    public static void Write(string message)
    {
        try
        {
            // Background checks (flow) log from worker threads; serialize so lines are not lost to sharing errors.
            lock (Gate)
            {
                Paths.EnsureDataDir();
                File.AppendAllText(Paths.LogPath, $"[{DateTime.Now.ToString(StampFormat, CultureInfo.InvariantCulture)}] {message}{Environment.NewLine}");

                // Safety net between scheduled checks: a burst of errors must not grow the file far past the limit.
                if (_maxBytes > 0 && new FileInfo(Paths.LogPath).Length > _maxBytes * 3 / 2)
                    Cleanup();
            }
        }
        catch
        {
            // ignored
        }
    }

    /// <summary>
    /// Applies retention limits: checks right away (startup / config reload), then every checkIntervalMin
    /// on a thread-pool timer so the UI never waits for file I/O.
    /// </summary>
    public static void Configure(LogConfig config)
    {
        lock (Gate)
        {
            _maxBytes = config.MaxSizeKb * 1024L;
            _maxAgeDays = config.MaxAgeDays;

            var period = TimeSpan.FromMinutes(config.CheckIntervalMin);
            if (_timer is null)
                _timer = new System.Threading.Timer(_ => SafeCleanup(), null, TimeSpan.Zero, period);
            else
                _timer.Change(TimeSpan.Zero, period);
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private static void SafeCleanup()
    {
        try
        {
            lock (Gate) Cleanup();
        }
        catch
        {
            // Never let log maintenance take the app down; it will be retried on the next tick.
        }
    }

    /// <summary>
    /// Drops entries older than maxAgeDays, then the oldest entries until the file is under ~75% of maxSizeKb
    /// (headroom so the next check does not have to rewrite it again). Lines without a timestamp (stack
    /// traces) belong to the entry above them. Caller holds <see cref="Gate"/>.
    /// </summary>
    private static void Cleanup()
    {
        var path = Paths.LogPath;
        var tmp = path + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp); // left over from an interrupted cleanup
        if (!File.Exists(path)) return;

        var originalLength = new FileInfo(path).Length;
        var cutoff = _maxAgeDays > 0 ? DateTime.Now.AddDays(-_maxAgeDays) : DateTime.MinValue;
        var oldestStamp = ReadFirstStamp(path);
        var tooOld = oldestStamp is { } first && first < cutoff;
        var tooBig = _maxBytes > 0 && originalLength > _maxBytes;
        if (!tooOld && !tooBig) return;

        // Size first: only the newest part can survive, so never read more than that from a huge file.
        var target = tooBig ? _maxBytes * 3 / 4 : long.MaxValue;
        var lines = ReadTail(path, target, out var cutBySize);

        var kept = new List<string>(lines.Count);
        bool? keepingEntry = cutBySize ? false : null; // after a size cut, leading continuation lines are orphans
        var droppedEntries = 0;
        foreach (var line in lines)
        {
            if (TryStamp(line, out var stamp))
            {
                keepingEntry = stamp >= cutoff;
                if (keepingEntry == false) droppedEntries++;
            }

            if (keepingEntry != false) kept.Add(line);
        }

        using (var writer = new StreamWriter(tmp, false, new UTF8Encoding(false)))
        {
            foreach (var line in kept) writer.WriteLine(line);
        }

        File.Move(tmp, path, overwrite: true);

        var newLength = new FileInfo(path).Length;
        var reason = (tooOld ? $"older than {_maxAgeDays} d" : "") + (tooOld && tooBig ? ", " : "") +
                     (tooBig ? $"over {_maxBytes / 1024} KB" : "");
        File.AppendAllText(path,
            $"[{DateTime.Now.ToString(StampFormat, CultureInfo.InvariantCulture)}] Log cleanup ({reason}): " +
            $"{originalLength / 1024} KB -> {newLength / 1024} KB" +
            (cutBySize ? ", oldest part trimmed" : "") +
            (droppedEntries > 0 ? $", {droppedEntries} old entries removed" : "") + Environment.NewLine);
    }

    private static DateTime? ReadFirstStamp(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        for (var i = 0; i < 1000 && reader.ReadLine() is { } line; i++)
            if (TryStamp(line, out var stamp))
                return stamp;
        return null;
    }

    /// <summary>Reads the last <paramref name="maxBytes"/> of the file, starting at a line boundary.</summary>
    private static List<string> ReadTail(string path, long maxBytes, out bool cut)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        cut = stream.Length > maxBytes;
        if (cut)
        {
            stream.Seek(-maxBytes, SeekOrigin.End);
            int b;
            while ((b = stream.ReadByte()) != -1 && b != '\n')
            {
                // skip the partial line ('\n' is never part of a multi-byte UTF-8 sequence)
            }
        }

        var lines = new List<string>();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static bool TryStamp(string line, out DateTime stamp)
    {
        stamp = default;
        return line.Length > StampFormat.Length + 1 && line[0] == '[' && line[StampFormat.Length + 1] == ']'
               && DateTime.TryParseExact(line.AsSpan(1, StampFormat.Length), StampFormat, CultureInfo.InvariantCulture,
                   DateTimeStyles.None, out stamp);
    }
}

public static class ConfigService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppConfig Load(out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(Paths.ConfigPath))
            {
                var fallback = CreateDefault();
                Save(fallback);
                return fallback;
            }

            var json = File.ReadAllText(Paths.ConfigPath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, Options) ?? CreateDefault();
            Normalize(config);
            return config;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Write("Config load failed: " + ex);
            return CreateDefault();
        }
    }

    public static void Save(AppConfig config)
    {
        try
        {
            var json = JsonSerializer.Serialize(config, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            });
            File.WriteAllText(Paths.ConfigPath, json);
        }
        catch (Exception ex)
        {
            Log.Write("Config save failed: " + ex);
        }
    }

    private static void Normalize(AppConfig config)
    {
        config.RefreshMs = Math.Clamp(config.RefreshMs, 250, 60000);
        config.Window ??= new WindowConfig();
        config.Window.Width = Math.Clamp(config.Window.Width, 260, 900);
        config.Window.Columns = Math.Clamp(config.Window.Columns, 1, 4);
        config.Window.Opacity = Math.Clamp(config.Window.Opacity, 0.4, 1);
        config.Window.AutoHideDelayMs = Math.Clamp(config.Window.AutoHideDelayMs, 300, 30000);
        config.Window.Accent ??= "system";
        config.Window.Backdrop ??= "acrylic";
        config.Window.BackgroundOpacity = Math.Clamp(config.Window.BackgroundOpacity, 0, 1);
        config.Log ??= new LogConfig();
        config.Log.MaxSizeKb = config.Log.MaxSizeKb <= 0 ? 0 : Math.Clamp(config.Log.MaxSizeKb, 16, 1024 * 1024);
        config.Log.MaxAgeDays = Math.Clamp(config.Log.MaxAgeDays, 0, 3650);
        config.Log.CheckIntervalMin = Math.Clamp(config.Log.CheckIntervalMin, 1, 24 * 60);
        config.Groups ??= new List<GroupConfig>();

        foreach (var group in config.Groups)
        {
            group.Title ??= "";
            group.Tiles ??= new List<TileConfig>();
            foreach (var tile in group.Tiles)
            {
                tile.Type ??= "";
                tile.Title ??= "";
            }
        }
    }

    private static AppConfig CreateDefault() => new()
    {
        RefreshMs = 1000,
        Window = new WindowConfig(),
        Groups = new List<GroupConfig>
        {
            new()
            {
                Title = "SYSTEM",
                Tiles = new List<TileConfig>
                {
                    new() { Type = "cpu", Title = "CPU" },
                    new() { Type = "ram", Title = "RAM" },
                    new() { Type = "gpu", Title = "GPU" },
                    new() { Type = "network", Title = "NETWORK" },
                    new() { Type = "disk", Title = "DISK C:", Target = "C:" }
                }
            },
            new()
            {
                Title = "REMOTE",
                Tiles = new List<TileConfig>
                {
                    new() { Type = "ping", Title = "1.1.1.1", Target = "1.1.1.1" },
                    new() { Type = "http", Title = "GOOGLE", Target = "https://www.google.com/generate_204" }
                }
            }
        }
    };
}

public static class StateService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static WidgetState Load()
    {
        try
        {
            if (!File.Exists(Paths.StatePath)) return new WidgetState();
            var json = File.ReadAllText(Paths.StatePath);
            return JsonSerializer.Deserialize<WidgetState>(json, Options) ?? new WidgetState();
        }
        catch (Exception ex)
        {
            Log.Write("State load failed: " + ex);
            return new WidgetState();
        }
    }

    public static void Save(WidgetState state)
    {
        try
        {
            Paths.EnsureDataDir();
            File.WriteAllText(Paths.StatePath, JsonSerializer.Serialize(state, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            }));
        }
        catch (Exception ex)
        {
            Log.Write("State save failed: " + ex);
        }
    }
}
