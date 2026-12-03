using System.Text.Encodings.Web;
using System.Text.Json;

namespace TwinCatMcp.Source;

/// <summary>
/// JSON for the results of the PLC code tools. The default encoder writes every &lt;, &gt;, &amp;, ' and " as a six
/// character \u escape, which makes graphical XML 1.5 to 2 times longer in the agent's context. The relaxed encoder
/// writes those characters as they are and still escapes what JSON requires: quotes, backslashes and control
/// characters. The result is valid JSON; the MCP transport puts it into its own JSON message as a string and escapes
/// it again there, so nothing in the text can end that message early.
/// </summary>
public static class PlcToolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
