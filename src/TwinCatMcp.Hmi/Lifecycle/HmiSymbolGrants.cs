using System.Security.Cryptography;
using System.Text.Json;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>
/// The user groups of the HMI server configuration (<c>TcHmiSrv.Config.default.json</c>, <c>USERGROUPS/&lt;group&gt;/SYMBOLS</c>)
/// that hold an access entry for a symbol name. Only property names are read: no value of the file is materialised, and
/// secret-looking names are skipped like <see cref="HmiServerConfigReader"/> does.
/// </summary>
/// <remarks>
/// TE2000's <c>ITcHmiServer.MapSymbol</c> can add a <c>__SystemUsers</c> access entry for the name even when it returns
/// false and maps nothing (seen with an unreachable ADS runtime); the IDE writes it on the next project save. Such a
/// leftover entry is what this finds.
/// </remarks>
public static class HmiSymbolGrants
{
    private static readonly JsonReaderOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The groups (in file order) whose SYMBOLS list <paramref name="symbolName"/> (case-insensitive); empty when none or unreadable.</summary>
    public static IReadOnlyList<string> GroupsGranting(string projectDirectory, string symbolName)
    {
        var relative = HmiServerConfigReader.FindExtensionConfig(projectDirectory, "TcHmiSrv");
        if (relative is null)
            return [];
        byte[] bytes;
        try { bytes = File.ReadAllBytes(Path.Combine(projectDirectory, HmiPaths.ToInclude(relative))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        try { return Scan(bytes, symbolName); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return []; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>The scan of <see cref="GroupsGranting"/> over the file's bytes.</summary>
    public static IReadOnlyList<string> Scan(ReadOnlySpan<byte> json, string symbolName)
    {
        if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            json = json[3..];
        var groups = new List<string>();
        var reader = new Utf8JsonReader(json, Options);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return groups;
        while (NextProperty(ref reader) is { } top)
        {
            if (top != "USERGROUPS" || reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }
            while (NextProperty(ref reader) is { } group)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }
                while (NextProperty(ref reader) is { } field)
                {
                    if (field == "SYMBOLS" && reader.TokenType == JsonTokenType.StartObject)
                    {
                        while (NextProperty(ref reader) is { } symbol)
                        {
                            if (symbol.Equals(symbolName, StringComparison.OrdinalIgnoreCase) && !groups.Contains(group))
                                groups.Add(group);
                            reader.Skip();
                        }
                    }
                    else
                        reader.Skip();
                }
            }
        }
        return groups;
    }

    /// <summary>On an object: reads the next property name and moves to its value; null at the object's end. Secret-looking names are skipped.</summary>
    private static string? NextProperty(ref Utf8JsonReader reader)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            reader.Read();
            if (!HmiServerConfigReader.IsSecret(name))
                return name;
            reader.Skip();
        }
        return null;
    }
}
