namespace TwinCatMcp.Hmi.Preview;

/// <summary>
/// The preview's network rule: a page may load from loopback only. An HMI page can pull scripts, fonts or images
/// from anywhere and its server may proxy a PLC, so the preview keeps everything it renders on this machine and
/// never lets a page reach another host on the agent's behalf. Requests that break the rule are failed by CDP Fetch
/// (<c>BlockedByClient</c>) and reported, which also shows the agent which resources a page expects from outside.
/// </summary>
public static class PreviewNetworkPolicy
{
    /// <summary>True for exactly 127.0.0.1, ::1 (with or without brackets) and localhost.</summary>
    public static bool IsLoopbackHost(string? host)
        => host is not null
           && (host == "127.0.0.1"
               || host == "::1"
               || host == "[::1]"
               || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when the browser may fetch <paramref name="url"/>: http, https, ws and wss to a loopback host, and the
    /// in-page schemes data:, blob: and about:. Everything else (other hosts, file:, extensions) is refused.
    /// </summary>
    public static bool IsAllowed(string? url) => Check(url) is null;

    /// <summary>Null when <paramref name="url"/> is allowed, otherwise why it is blocked.</summary>
    public static string? Check(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "empty URL";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "not an absolute URL";
        switch (uri.Scheme)
        {
            case "data":
            case "blob":
            case "about":
                return null;
            case "http":
            case "https":
            case "ws":
            case "wss":
                return IsLoopbackHost(uri.Host) ? null : $"host '{uri.Host}' is not loopback (127.0.0.1, ::1 or localhost)";
            default:
                return $"scheme '{uri.Scheme}' is not allowed";
        }
    }

    /// <summary>
    /// The origin (<c>http://127.0.0.1:3004</c>) of a page URL, used to pool one warm page per server. Throws for a
    /// URL the preview may not open: only http and https on a loopback host can be navigated to.
    /// </summary>
    public static string GetPageOrigin(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"'{url}' is not an absolute http(s) URL.", nameof(url));
        if (!IsLoopbackHost(uri.Host))
            throw new ArgumentException($"The HMI preview opens loopback pages only (127.0.0.1, ::1 or localhost), not '{uri.Host}'.", nameof(url));
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }
}
