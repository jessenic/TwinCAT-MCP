using System.Text.Json;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>Viewport of a preview page in CSS pixels; screenshots are <c>Width*DeviceScale</c> pixels wide.</summary>
public readonly record struct PreviewViewport(int Width, int Height, double DeviceScale = 1)
{
    public void Validate()
    {
        if (Width is < 1 or > 16384 || Height is < 1 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(Width), $"Viewport {Width}x{Height} must be 1..16384 pixels on each side.");
        if (DeviceScale is <= 0 or > 4 || double.IsNaN(DeviceScale))
            throw new ArgumentOutOfRangeException(nameof(DeviceScale), $"Device scale {DeviceScale} must be in (0, 4].");
    }

    public override string ToString() => $"{Width}x{Height}@{DeviceScale:0.##}";
}

/// <summary>A rectangle in CSS pixels of the page, for clipped screenshots.</summary>
public readonly record struct PreviewRect(double X, double Y, double Width, double Height);

/// <summary>
/// Something the page printed or threw. <see cref="Source"/> is "console" (Runtime.consoleAPICalled, with the
/// console method as <see cref="Level"/>), "exception" (an uncaught error, Runtime.exceptionThrown), "dialog" (an
/// alert, confirm, prompt or beforeunload the preview answered at once, with the dialog type as <see cref="Level"/>)
/// or the browser's log source ("network", "javascript", "security" ... from Log.entryAdded). Texts longer than
/// 8000 characters are cut.
/// </summary>
public sealed record PreviewConsoleMessage(
    string Source,
    string Level,
    string Text,
    string? Url,
    int? Line,
    DateTimeOffset Time);

/// <summary>A request that failed: <see cref="Status"/> is an HTTP status of 400 or more, or null with
/// <see cref="ErrorText"/> (net::ERR_...) when the load itself failed.</summary>
public sealed record PreviewFailedRequest(
    string Url,
    int? Status,
    string? ErrorText,
    string? ResourceType,
    DateTimeOffset Time);

/// <summary>A request the loopback rule refused (see <see cref="PreviewNetworkPolicy"/>).</summary>
public sealed record PreviewBlockedRequest(
    string Url,
    string? ResourceType,
    string Reason,
    DateTimeOffset Time);

/// <summary>
/// A WebSocket frame the page sent or received. TcHmi talks to its server over one WebSocket, so these frames are
/// the record of what the page asked the server (and through it the PLC) to do. <see cref="Payload"/> is cut to
/// the configured length, with <see cref="Truncated"/> set.
/// </summary>
public sealed record PreviewWebSocketFrame(
    string? Url,
    bool Sent,
    int Opcode,
    string Payload,
    bool Truncated,
    DateTimeOffset Time);

/// <summary>Result of <see cref="HmiPreviewPage.NavigateAsync"/>.</summary>
public sealed record PreviewNavigation(string Url, string? LoaderId, TimeSpan Elapsed);

/// <summary>
/// Result of <see cref="HmiPreviewPage.WaitForAsync"/>. <see cref="Satisfied"/> is false on timeout; the caller
/// usually still takes a screenshot and reports that the page never settled. <see cref="LastValue"/> is the last
/// value the expression returned (Undefined when it threw or returned undefined).
/// </summary>
public sealed record PreviewWaitResult(bool Satisfied, JsonElement LastValue, TimeSpan Elapsed, int Polls);

/// <summary>An expression evaluated in the page threw.</summary>
public sealed class PreviewScriptException(string message) : Exception(message);

/// <summary>Neither the configured browser nor Edge or Chrome was found.</summary>
public sealed class PreviewBrowserNotFoundException(string message) : Exception(message);
