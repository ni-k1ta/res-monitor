using System.Diagnostics;

namespace ResMonitor.Services;

public static class Links
{
    /// <summary>
    /// Turns a tile "url" into an absolute http(s) URL: "192.168.1.1:8080" → "http://192.168.1.1:8080/".
    /// Returns null for empty or unusable values (other schemes are not opened).
    /// </summary>
    public static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var s = url.Trim();
        if (!s.Contains("://", StringComparison.Ordinal))
            s = "http://" + s;

        return Uri.TryCreate(s, UriKind.Absolute, out var uri)
               && uri.Scheme is "http" or "https"
               && uri.Host.Length > 0
            ? uri.AbsoluteUri
            : null;
    }

    /// <summary>Short form for menus: "192.168.1.1:8080", "panel.example.com".</summary>
    public static string Display(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : url;

    /// <summary>Opens the URL in the default browser.</summary>
    public static void Open(string url)
        => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
}
