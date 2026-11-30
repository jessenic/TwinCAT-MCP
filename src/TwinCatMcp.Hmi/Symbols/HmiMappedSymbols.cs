using System.Security.Cryptography;
using System.Text.Json;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Symbols;

/// <summary>
/// One entry of the HMI server's symbol table: a name a page can bind with <c>%s%Name%/s%</c> and what it points at.
/// The same shape comes from the project's server config (SYMBOLS) and from a running server's ListSymbols.
/// </summary>
/// <param name="Name">The server symbol name, e.g. "PLC1.MAIN.bStart". This, not the PLC path, is what a binding uses.</param>
/// <param name="Domain">The server extension that serves the symbol: "ADS" for PLC variables, "TcHmiSrv" for server functions, ...</param>
/// <param name="Mapping">The extension's own address, e.g. "PLC1::GVL_IO::aMotors[0]::rSpeed" for ADS.</param>
/// <param name="SchemaRef">The type's JSON schema ref, e.g. "tchmi:general#/definitions/BOOL" or "tchmi:server#/definitions/ADS-PLC1.ST_Recipe".</param>
/// <param name="Comment">The PLC comment the server copied into the schema, if any.</param>
/// <param name="Hidden">Server functions and internals are hidden; the engineering symbol list does not offer them.</param>
/// <param name="Access">The server's access flags (1 read, 2 write, 3 read/write).</param>
public sealed record HmiMappedSymbol(string Name, string Domain, string Mapping, string? SchemaRef, string? Comment, bool Hidden, int? Access)
{
    /// <summary>The ADS runtime the symbol reads ("PLC1" in "PLC1::MAIN::bStart"); null for other domains.</summary>
    public string? Runtime => IsAds && Mapping.IndexOf("::", StringComparison.Ordinal) is var i and > 0 ? Mapping[..i] : null;

    /// <summary>
    /// The MAPPING as a dotted path ("GVL_IO.aMotors[0].rSpeed"); null for other domains. The symbol name is
    /// chosen when mapping and can drift from it after a PLC rename, so a TMC lookup goes by this.
    /// Array indices here are the ADS extension's zero-based element offsets, not PLC indices: an element of
    /// ARRAY [1..8] is mapped as [0]..[7] (seen in every project with 1-based arrays, never [8]). Use
    /// <see cref="HmiTmcSymbols.ResolveMapping"/> to turn it into the real PLC path.
    /// </summary>
    public string? PlcPath => Runtime is { } runtime ? Mapping[(runtime.Length + 2)..].Replace("::", ".", StringComparison.Ordinal) : null;

    private bool IsAds => string.Equals(Domain, "ADS", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The type name the schema ref ends with: "BOOL"; "ADS-PLC1.ST_Recipe" (14.x) and "PLC1.ST_Recipe" (1.12) -> "ST_Recipe";
    /// "STRING%2880%29" -> "STRING(80)". The ref is a URI fragment, so it is unescaped, and the runtime prefix the ADS
    /// extension puts on PLC types is dropped so the name compares with the TMC type.
    /// </summary>
    public string? SchemaTypeName
    {
        get
        {
            if (SchemaRef is null) return null;
            var slash = SchemaRef.LastIndexOf('/');
            var name = slash >= 0 ? SchemaRef[(slash + 1)..] : SchemaRef;
            try
            {
                name = Uri.UnescapeDataString(name);
            }
            catch (UriFormatException)
            {
                // Keep the raw name; a malformed escape is not worth failing a symbol list over.
            }
            if (name.StartsWith("ADS-", StringComparison.Ordinal) && name.IndexOf('.') is var dot and > 0) return name[(dot + 1)..];
            if (Runtime is { } runtime && name.Length > runtime.Length + 1 && name.StartsWith(runtime + ".", StringComparison.OrdinalIgnoreCase))
                return name[(runtime.Length + 1)..];
            return name;
        }
    }

    /// <summary>
    /// Reads one symbol table entry, keeping only the fields above. CUSTOMERDATA, OPTIONS and the rest of the schema are
    /// never copied: they are free-form and nothing a binding needs.
    /// </summary>
    internal static HmiMappedSymbol FromJson(string name, JsonElement entry)
    {
        string domain = "", mapping = "";
        string? schemaRef = null, comment = null;
        bool hidden = false;
        int? access = null;
        if (entry.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in entry.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "DOMAIN" when property.Value.ValueKind == JsonValueKind.String: domain = property.Value.GetString()!; break;
                    case "MAPPING" when property.Value.ValueKind == JsonValueKind.String: mapping = property.Value.GetString()!; break;
                    case "HIDDEN": hidden = property.Value.ValueKind == JsonValueKind.True; break;
                    case "ACCESS" when property.Value.TryGetInt32(out var a): access = a; break;
                    case "SCHEMA": ReadSchema(property.Value, ref schemaRef, ref comment); break;
                }
            }
        }
        return new HmiMappedSymbol(name, domain, mapping, schemaRef, comment, hidden, access);
    }

    /// <summary>A PLC symbol's schema is either {"$ref"} or, with a comment, {"allOf":[{"$ref"},{"comment"}]}.</summary>
    private static void ReadSchema(JsonElement schema, ref string? schemaRef, ref string? comment)
    {
        if (schema.ValueKind != JsonValueKind.Object) return;
        if (schema.TryGetProperty("$ref", out var r) && r.ValueKind == JsonValueKind.String) schemaRef ??= r.GetString();
        if (schema.TryGetProperty("comment", out var c) && c.ValueKind == JsonValueKind.String) comment ??= Clean(c.GetString());
        if (schema.TryGetProperty("allOf", out var all) && all.ValueKind == JsonValueKind.Array)
            foreach (var part in all.EnumerateArray())
                ReadSchema(part, ref schemaRef, ref comment);
    }

    internal static string? Clean(string? comment) => string.IsNullOrWhiteSpace(comment) ? null : comment.Trim().ReplaceLineEndings("\n");
}

/// <summary>
/// The result of <see cref="HmiMappedSymbols.ReadWithIssues"/>.
/// </summary>
/// <param name="Symbols">The mapped symbols in file order; empty when the config is missing or unreadable.</param>
/// <param name="ConfigUrl">The project-relative config that was read (current or older layout); null when none exists.</param>
/// <param name="Issues">MISSING_SERVER_CONFIG or INVALID_SERVER_CONFIG. Without them an empty list reads as "nothing is
/// mapped" and an agent would map symbols that already are.</param>
public sealed record HmiMappedSymbolsResult(IReadOnlyList<HmiMappedSymbol> Symbols, string? ConfigUrl, IReadOnlyList<HmiProjectIssue> Issues);

/// <summary>
/// Reads the symbols mapped in an HMI project's server: the SYMBOLS object of
/// <c>Server/TcHmiSrv/TcHmiSrv.Config.default.json</c>, or <c>Server/Extensions/TcHmiSrv/TcHmiSrv.Config.default.json</c>
/// in older projects. That file also holds the server's private key, certificates,
/// user groups and password material, so it is read with a forward-only <see cref="Utf8JsonReader"/> that skips every
/// other top-level property without materialising it; only SYMBOLS is parsed, only the fields of
/// <see cref="HmiMappedSymbol"/> leave this class, and the byte buffer is zeroed afterwards.
/// </summary>
public static class HmiMappedSymbols
{
    /// <summary>The server config in the current layout, relative to the HMI project folder (the 1.12 and 14.x generations).</summary>
    public const string ConfigUrl = "Server/TcHmiSrv/TcHmiSrv.Config.default.json";

    /// <summary>The server config in the older layout (Server/Extensions/...), still found in projects in use.</summary>
    public const string LegacyConfigUrl = "Server/Extensions/TcHmiSrv/TcHmiSrv.Config.default.json";

    /// <summary>
    /// The project's mapped symbols in file order; empty when the project has no server config yet. Throws for a config
    /// that cannot be read; <see cref="ReadWithIssues"/> reports that as an issue instead.
    /// </summary>
    public static IReadOnlyList<HmiMappedSymbol> Read(string projectDirectory)
    {
        var url = HmiServerConfigReader.FindExtensionConfig(projectDirectory, "TcHmiSrv");
        return url is null ? [] : ReadFile(HmiPaths.FullPath(projectDirectory, url));
    }

    /// <summary>
    /// Like <see cref="Read"/>, but a missing or unreadable config becomes an issue to show next to the (empty) list.
    /// Messages carry the file name and a line number only, never file content.
    /// </summary>
    public static HmiMappedSymbolsResult ReadWithIssues(string projectDirectory)
    {
        var url = HmiServerConfigReader.FindExtensionConfig(projectDirectory, "TcHmiSrv");
        if (url is null)
            return new([], null, [new HmiProjectIssue("MISSING_SERVER_CONFIG", HmiIssueSeverity.Warning, ConfigUrl,
                $"No server config ('{ConfigUrl}' or '{LegacyConfigUrl}'), so no mapped symbols are known and bindings cannot be checked against the server.")]);
        try
        {
            return new(ReadFile(HmiPaths.FullPath(projectDirectory, url)), url, []);
        }
        catch (JsonException e)
        {
            return new([], url, [new HmiProjectIssue("INVALID_SERVER_CONFIG", HmiIssueSeverity.Warning, url,
                $"'{url}' is not valid JSON (line {(e.LineNumber ?? 0) + 1}); its mapped symbols are not known.")]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return new([], url, [new HmiProjectIssue("INVALID_SERVER_CONFIG", HmiIssueSeverity.Warning, url,
                $"'{url}' could not be read ({e.GetType().Name}); its mapped symbols are not known.")]);
        }
    }

    internal static IReadOnlyList<HmiMappedSymbol> ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            return ParseSymbols(bytes, path);
        }
        finally
        {
            // The buffer holds the server's key material too.
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static IReadOnlyList<HmiMappedSymbol> ParseSymbols(byte[] bytes, string path)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) span = span[3..];
        var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"'{path}' is not a TwinCAT HMI server config (no top-level object).");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isSymbols = reader.ValueTextEquals("SYMBOLS"u8);
            if (!reader.Read()) break;
            if (!isSymbols)
            {
                reader.Skip();
                continue;
            }
            if (reader.TokenType != JsonTokenType.StartObject) return [];
            using var symbols = JsonDocument.ParseValue(ref reader);
            return symbols.RootElement.EnumerateObject().Select(p => HmiMappedSymbol.FromJson(p.Name, p.Value)).ToList();
        }
        return [];
    }
}
