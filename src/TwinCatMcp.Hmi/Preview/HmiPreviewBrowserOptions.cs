namespace TwinCatMcp.Hmi.Preview;

/// <summary>Settings for <see cref="HmiPreviewBrowser"/>. The defaults suit an MCP server that previews now and then.</summary>
public sealed record HmiPreviewBrowserOptions
{
    /// <summary>
    /// Browser executable to use. When null, Edge is looked up in Program Files (x86) and Program Files, then
    /// Chrome. When set and missing, launching fails instead of silently taking another browser.
    /// </summary>
    public string? BrowserPath { get; init; }

    /// <summary>
    /// Root for the browser profiles; each browser instance gets its own subfolder, deleted when it closes.
    /// Defaults to <c>%LOCALAPPDATA%\TwinCatMcp\hmi-edge</c> (per-user, never the user's own browser profile).
    /// </summary>
    public string? UserDataRoot { get; init; }

    /// <summary>A pooled page unused for this long is closed; the browser closes with its last page.</summary>
    public TimeSpan PageIdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How often the idle sweep runs.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a cold start may take until DevTools answers.</summary>
    public TimeSpan LaunchTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Most warm pages kept at once; the least recently used idle page is closed to make room.</summary>
    public int MaxPages { get; init; } = 6;

    /// <summary>Cap on console messages kept per navigation.</summary>
    public int MaxConsoleMessages { get; init; } = 1000;

    /// <summary>Cap on failed and on blocked requests kept per navigation (each).</summary>
    public int MaxRecordedRequests { get; init; } = 500;

    /// <summary>Cap on WebSocket frames kept per navigation (both directions together).</summary>
    public int MaxWebSocketFrames { get; init; } = 2000;

    /// <summary>Longest frame payload kept; longer payloads are cut and marked truncated.</summary>
    public int MaxFramePayloadChars { get; init; } = 16 * 1024;

    internal string ResolveUserDataRoot()
        => UserDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-edge");
}
