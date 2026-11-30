using System.Security.Cryptography;
using System.Text.Json;

namespace TwinCatMcp.Hmi.Project;

/// <summary>An ADS runtime the server's ADS extension connects to (ADS.Config.default.json RUNTIMES).</summary>
public sealed record HmiAdsRuntime(string Name, string? NetId, int? Port, bool? Enabled, bool? ReadOnly);

/// <summary>A server extension and whether it is enabled (TcHmiSrv.Config.default.json EXTENSIONS).</summary>
public sealed record HmiServerExtension(string Name, string? DisplayName, bool? Enabled);

/// <summary>The non-secret part of the engineering server configuration.</summary>
/// <param name="Issues">MISSING_SERVER_CONFIG (Warning) when a config file exists in neither layout,
/// INVALID_SERVER_CONFIG when one could not be read. Show these: without them an empty runtime or symbol list looks
/// like "nothing configured".</param>
/// <param name="ConfigFiles">The project-relative URLs that were read, e.g. "Server/Extensions/ADS/ADS.Config.default.json"
/// for the older layout.</param>
public sealed record HmiServerConfig(
    IReadOnlyList<HmiAdsRuntime> AdsRuntimes,
    IReadOnlyList<HmiServerExtension> Extensions,
    IReadOnlyDictionary<string, string> VirtualDirectories,
    IReadOnlyList<HmiProjectIssue> Issues,
    IReadOnlyList<string>? ConfigFiles = null);

/// <summary>
/// Reads the server configuration under &lt;HMI&gt;\Server through an allow-list. TcHmiSrv.Config.default.json holds
/// the server's private key, certificates and the user password hashes and salts next to harmless settings, so
/// the file is never parsed into a DOM or a string: a <see cref="Utf8JsonReader"/> walks the bytes, materialises only
/// the listed paths (ADS RUNTIMES.*.{NETID, PORT, ENABLED, READ_ONLY}, EXTENSIONS.*.{NAME, ENABLED} and
/// VIRTUALDIRECTORIES.*) and skips everything else unread. A property whose name contains KEY, CERTIFICATE,
/// PASSWORD, SALT, SECRET or TOKEN is skipped even on an allowed path, and the byte buffer is zeroed afterwards.
/// SYMBOLS are not read here (the symbol tools have their own reader). Both layouts are read: Server/&lt;Ext&gt;/ and
/// the older Server/Extensions/&lt;Ext&gt;/ (see <see cref="FindExtensionConfig"/>).
/// </summary>
public static class HmiServerConfigReader
{
    /// <summary>Name fragments whose values are never read, whatever path they are on.</summary>
    public static readonly IReadOnlyList<string> SecretMarkers = ["KEY", "CERTIFICATE", "PASSWORD", "SALT", "SECRET", "TOKEN"];

    private static readonly JsonReaderOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// The project-relative URL of a server extension's default config: "Server/&lt;Ext&gt;/&lt;Ext&gt;.Config.default.json"
    /// (current layout), else "Server/Extensions/&lt;Ext&gt;/&lt;Ext&gt;.Config.default.json" (older projects, e.g. 1.10
    /// generation ones still in use). Null when neither exists. Reading only the current layout gave older projects
    /// an empty runtime list and zero mapped symbols with no warning.
    /// </summary>
    public static string? FindExtensionConfig(string projectDirectory, string extension)
    {
        foreach (var url in ExtensionConfigUrls(extension))
            if (File.Exists(Path.Combine(projectDirectory, HmiPaths.ToInclude(url))))
                return url;
        return null;
    }

    /// <summary>The URLs <see cref="FindExtensionConfig"/> tries, current layout first.</summary>
    public static IReadOnlyList<string> ExtensionConfigUrls(string extension)
        => [$"Server/{extension}/{extension}.Config.default.json", $"Server/Extensions/{extension}/{extension}.Config.default.json"];

    public static HmiServerConfig Read(string projectDirectory)
    {
        var issues = new List<HmiProjectIssue>();
        var runtimes = new List<HmiAdsRuntime>();
        var extensions = new List<HmiServerExtension>();
        var virtualDirectories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();

        ReadFile(projectDirectory, "ADS", issues, files, (ref Utf8JsonReader reader) =>
        {
            ForEachProperty(ref reader, (ref Utf8JsonReader r, string name) =>
            {
                if (name != "RUNTIMES")
                    return false;
                ForEachProperty(ref r, (ref Utf8JsonReader rr, string runtime) =>
                {
                    string? netId = null;
                    int? port = null;
                    bool? enabled = null, readOnly = null;
                    ForEachProperty(ref rr, (ref Utf8JsonReader v, string field) =>
                    {
                        switch (field)
                        {
                            case "NETID": netId = ReadString(ref v); return true;
                            case "PORT": port = ReadInt(ref v); return true;
                            case "ENABLED": enabled = ReadBool(ref v); return true;
                            case "READ_ONLY": readOnly = ReadBool(ref v); return true;
                            default: return false;
                        }
                    });
                    runtimes.Add(new HmiAdsRuntime(runtime, netId, port, enabled, readOnly));
                    return true;
                });
                return true;
            });
        });

        ReadFile(projectDirectory, "TcHmiSrv", issues, files, (ref Utf8JsonReader reader) =>
        {
            ForEachProperty(ref reader, (ref Utf8JsonReader r, string name) =>
            {
                switch (name)
                {
                    case "EXTENSIONS":
                        ForEachProperty(ref r, (ref Utf8JsonReader rr, string extension) =>
                        {
                            string? displayName = null;
                            bool? enabled = null;
                            ForEachProperty(ref rr, (ref Utf8JsonReader v, string field) =>
                            {
                                switch (field)
                                {
                                    case "NAME": displayName = ReadString(ref v); return true;
                                    case "ENABLED": enabled = ReadBool(ref v); return true;
                                    default: return false;
                                }
                            });
                            extensions.Add(new HmiServerExtension(extension, displayName, enabled));
                            return true;
                        });
                        return true;
                    case "VIRTUALDIRECTORIES":
                        ForEachProperty(ref r, (ref Utf8JsonReader v, string path) =>
                        {
                            if (ReadString(ref v) is { } target)
                                virtualDirectories[path] = target;
                            return true;
                        });
                        return true;
                    default:
                        return false;
                }
            });
        });

        return new HmiServerConfig(runtimes, extensions, virtualDirectories, issues, files);
    }

    private delegate void ReadBody(ref Utf8JsonReader reader);

    /// <summary>Handles one property whose name is already read; returns false to have the value skipped.</summary>
    private delegate bool PropertyHandler(ref Utf8JsonReader reader, string name);

    private static void ReadFile(string projectDirectory, string extension, List<HmiProjectIssue> issues, List<string> files, ReadBody body)
    {
        var relative = FindExtensionConfig(projectDirectory, extension);
        if (relative is null)
        {
            var tried = ExtensionConfigUrls(extension);
            issues.Add(new HmiProjectIssue("MISSING_SERVER_CONFIG", HmiIssueSeverity.Warning, tried[0],
                $"The {extension} server config was not found ('{string.Join("' or '", tried)}'); what it configures is not shown."));
            return;
        }
        files.Add(relative);
        var path = Path.Combine(projectDirectory, HmiPaths.ToInclude(relative));
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            issues.Add(new HmiProjectIssue("INVALID_SERVER_CONFIG", HmiIssueSeverity.Warning, relative, $"'{relative}' could not be read ({e.GetType().Name})."));
            return;
        }
        try
        {
            var span = bytes.AsSpan();
            if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
                span = span[3..];
            var reader = new Utf8JsonReader(span, Options);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException("The root is not an object.");
            body(ref reader);
        }
        catch (JsonException e)
        {
            // Position only: a reader message can quote the bytes around the error.
            issues.Add(new HmiProjectIssue("INVALID_SERVER_CONFIG", HmiIssueSeverity.Warning, relative,
                $"'{relative}' is not valid JSON (line {(e.LineNumber ?? 0) + 1}); nothing was read from it."));
        }
        catch (InvalidOperationException)
        {
            issues.Add(new HmiProjectIssue("INVALID_SERVER_CONFIG", HmiIssueSeverity.Warning, relative, $"'{relative}' has an unexpected structure; nothing more was read from it."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>
    /// With the reader on a StartObject, calls <paramref name="handler"/> for each property and skips the values the
    /// handler does not take, then leaves the reader on the matching EndObject. A non-object value is skipped whole.
    /// Secret-looking names never reach the handler.
    /// </summary>
    private static void ForEachProperty(ref Utf8JsonReader reader, PropertyHandler handler)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString()!;
            reader.Read(); // to the value
            if (IsSecret(name) || !handler(ref reader, name))
                reader.Skip();
        }
    }

    /// <summary>True for a property name that may hold key material or credentials.</summary>
    public static bool IsSecret(string name)
        => SecretMarkers.Any(m => name.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static string? ReadString(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString();
        reader.Skip();
        return null;
    }

    private static int? ReadInt(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
            return value;
        reader.Skip();
        return null;
    }

    private static bool? ReadBool(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            default: reader.Skip(); return null;
        }
    }
}
