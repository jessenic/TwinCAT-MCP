using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>
/// The preview write guard: an init script that keeps a previewed HMI page from writing to the PLC or changing
/// server state. Rendering a page connects it to the live server, and through the server's ADS extension to the PLC;
/// a page's <c>onAttached</c> or symbol-changed triggers, <c>%f%</c> functions and code-behind can write the moment
/// it loads. A static scan of the markup cannot see all of that, so every preview runs under this guard.
/// </summary>
/// <remarks>
/// <para>The script (<c>Guard/PreviewGuard.js</c>) wraps <c>WebSocket.prototype.send</c>, the one path TcHmi uses
/// to reach its server, and passes a frame only when every command in it is a read: no <c>writeValue</c>, only read
/// command options, and a symbol that is a data symbol (a mapped PLC symbol, by <see cref="HmiPreviewGuardOptions.DataSymbolPrefixes"/>)
/// or a server function on the read-only list (<c>Guard/PreviewGuardAllowList.json</c>, built from recorded
/// traffic). A dropped request is answered with an error response carrying its id, because TcHmi sends requests
/// one at a time and would otherwise wait for it forever. It also points every WebSocket at the previewed page's own
/// server, refuses HTTP methods other than GET, HEAD and OPTIONS (fetch, XHR, sendBeacon, form posts) and refuses
/// the ways out of the guarded tab: new windows, WebSocketStream, WebTransport and service workers.</para>
/// <para>Page code runs after the guard and may replace any built-in, so the script captures every built-in it uses
/// at start and passes a frame only when it is exactly the <c>JSON.stringify</c> form of what it checked: a frame
/// with duplicate keys could otherwise be read one way by the guard and another way by the server. TcHmi only ever
/// sends <c>JSON.stringify</c> output (all 29 pages of the scratch project pass unchanged). The record is built
/// inside the guard as one JSON string, so a page cannot hide what was blocked by patching <c>Array</c> or
/// <c>JSON</c>.</para>
/// <para>Recorded on a scratch copy: in the designer look (<c>engineering.html</c>, <c>TCHMI_DESIGNER</c>) TcHmi
/// registers no triggers (<c>TriggerManager.register</c> returns at once), writes no bindings back and reads no PLC
/// symbol; the page gets its markup from the IDE designer through server events. The guard therefore lets the
/// designer registration and content requests through and blocks every other designer command (moving, syncing or
/// creating controls, project files), which would edit the page in the user's IDE. Code-behind and the runtime look
/// do run triggers, which is what the write rules are for.</para>
/// <para>What the guard cannot cover is server-side logic (extensions, scheduled server events), which runs whether
/// or not a page is open, and sockets opened inside web workers.</para>
/// </remarks>
public static class HmiPreviewGuard
{
    private const string ConfigPlaceholder = "/*__TCMCP_GUARD_CONFIG__*/ null";
    private const string ScriptResource = "TwinCatMcp.Hmi.Preview.Guard.PreviewGuard.js";
    private const string AllowListResource = "TwinCatMcp.Hmi.Preview.Guard.PreviewGuardAllowList.json";

    private const string ReadExpression = """
        (function () {
          var g = window.__tcmcpGuard;
          return g && g.version === 2 ? g.report() : null;
        })()
        """;

    private const string FramesExpression = """
        (function () {
          var g = window.__tcmcpGuard;
          return g && g.version === 2 ? g.frames() : null;
        })()
        """;

    private static readonly Lazy<string> Template = new(() => ReadResource(ScriptResource));

    /// <summary>The guard script with the default options: blocking, with no data symbol prefixes, so only the
    /// read-only server functions pass. Previews of live data use <see cref="BuildScript"/> with the project's
    /// ADS runtime names.</summary>
    public static string Script => BuildScript(new HmiPreviewGuardOptions());

    /// <summary>The allow-list shipped with the library.</summary>
    public static HmiPreviewAllowList DefaultAllowList { get; } = HmiPreviewAllowList.Parse(ReadResource(AllowListResource));

    /// <summary>The guard script for <paramref name="options"/>.</summary>
    public static string BuildScript(HmiPreviewGuardOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var allow = options.AllowList ?? DefaultAllowList;
        var config = new JsonObject
        {
            ["mode"] = options.BlockWrites ? "block" : "monitor",
            ["dataSymbolPrefixes"] = ToArray(options.DataSymbolPrefixes),
            ["readOnlyFunctions"] = ToArray(allow.ReadOnlyFunctions),
            ["queryFunctions"] = ToArray(allow.QueryFunctions),
            ["readCommandOptions"] = ToArray(allow.ReadCommandOptions),
            ["requestTypes"] = ToArray(allow.RequestTypes),
            ["engineeringEvent"] = allow.EngineeringEvent is { } e
                ? new JsonObject { ["symbol"] = e.Symbol, ["domain"] = e.Domain, ["name"] = e.Name, ["commands"] = ToArray(e.Commands) }
                : null,
            ["maxRecords"] = options.MaxRecords,
            ["recordFrames"] = options.RecordFrames,
        };
        // JsonSerializer's default encoder escapes <, > and & as well, so the JSON cannot close a script context.
        var json = config.ToJsonString();
        var template = Template.Value;
        var index = template.IndexOf(ConfigPlaceholder, StringComparison.Ordinal);
        if (index < 0)
            throw new InvalidOperationException("The preview guard script has no configuration placeholder.");
        return string.Concat(template.AsSpan(0, index), json, template.AsSpan(index + ConfigPlaceholder.Length));
    }

    /// <summary>
    /// Installs the guard on <paramref name="page"/> for every document it loads from now on; call it after leasing
    /// the page and before <see cref="HmiPreviewPage.NavigateAsync"/>. The lease clears it when the page is next leased.
    /// </summary>
    public static Task InstallAsync(HmiPreviewPage page, HmiPreviewGuardOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        return page.AddInitScriptAsync(BuildScript(options), cancellationToken);
    }

    /// <summary>
    /// The requests the guard dropped (or, in monitor mode, let through) in the current document, oldest first.
    /// Throws <see cref="InvalidOperationException"/> when the document has no guard, so a caller can never report
    /// "nothing blocked" for a page that ran unguarded.
    /// </summary>
    public static async Task<IReadOnlyList<HmiBlockedWrite>> ReadBlockedAsync(HmiPreviewPage page, CancellationToken cancellationToken = default)
        => (await ReadReportAsync(page, cancellationToken).ConfigureAwait(false)).Blocked;

    /// <summary>Everything the guard recorded in the current document: its mode, the dropped requests, the
    /// WebSocket URLs it pointed back at the page's server, and how many frames it passed and dropped.</summary>
    public static async Task<HmiPreviewGuardReport> ReadReportAsync(HmiPreviewPage page, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        var value = await page.EvaluateAsync(ReadExpression, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("The preview write guard is not active in this page; it must be installed before navigating.");
        return ParseReport(value.GetString()!);
    }

    /// <summary>Every frame the page tried to send, when <see cref="HmiPreviewGuardOptions.RecordFrames"/> is on
    /// (used to record traffic for the allow-list).</summary>
    internal static async Task<IReadOnlyList<(bool Passed, string Data)>> ReadFramesAsync(HmiPreviewPage page, CancellationToken cancellationToken = default)
    {
        var value = await page.EvaluateAsync(FramesExpression, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("The preview write guard is not active in this page.");
        using var doc = JsonDocument.Parse(value.GetString()!);
        return doc.RootElement.EnumerateArray()
            .Select(f => (f.GetProperty("passed").GetBoolean(), f.GetProperty("data").GetString() ?? ""))
            .ToArray();
    }

    /// <summary>
    /// Names of the ADS runtimes of an HMI project (<c>PLC1</c>), read from the key names under <c>RUNTIMES</c> in
    /// <c>Server/ADS/ADS.Config.default.json</c>: TcHmi maps PLC symbols under the runtime name, so these are the
    /// data symbol prefixes. Only key names are read; no value of the server configuration leaves this method.
    /// Empty when the project has no ADS extension configuration.
    /// </summary>
    public static IReadOnlyList<string> ReadAdsRuntimeNames(string hmiProjectDirectory)
    {
        var path = Path.Combine(hmiProjectDirectory, "Server", "ADS", "ADS.Config.default.json");
        if (!File.Exists(path))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("RUNTIMES", out var runtimes) || runtimes.ValueKind != JsonValueKind.Object)
                return [];
            return runtimes.EnumerateObject().Select(p => p.Name).Where(HmiPreviewGuardOptions.IsValidPrefix).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static HmiPreviewGuardReport ParseReport(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var blocked = root.GetProperty("blocked").EnumerateArray().Select(e => new HmiBlockedWrite(
            Channel: Str(e, "channel") ?? "websocket",
            Kind: Str(e, "kind") ?? "unknown",
            Symbol: Str(e, "symbol"),
            RequestType: Str(e, "requestType"),
            RequestId: e.TryGetProperty("requestId", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String ? id.ToString() : null,
            Value: Str(e, "value"),
            Detail: Str(e, "detail"),
            Passed: e.TryGetProperty("passed", out var p) && p.ValueKind == JsonValueKind.True,
            Time: Time(e))).ToArray();
        var redirects = root.GetProperty("redirects").EnumerateArray()
            .Select(e => new HmiPreviewSocketRedirect(Str(e, "from") ?? "", Str(e, "to") ?? "", Time(e))).ToArray();
        var counters = root.GetProperty("counters");
        return new HmiPreviewGuardReport(
            BlockWrites: Str(root, "mode") != "monitor",
            Blocked: blocked,
            Redirects: redirects,
            AllowedFrames: counters.GetProperty("allowed").GetInt32(),
            BlockedRequests: counters.GetProperty("blocked").GetInt32(),
            DroppedRecords: counters.GetProperty("dropped").GetInt32());
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset Time(JsonElement e)
        => e.TryGetProperty("time", out var t) && t.TryGetInt64(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.UtcNow;

    private static JsonArray ToArray(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static string ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
