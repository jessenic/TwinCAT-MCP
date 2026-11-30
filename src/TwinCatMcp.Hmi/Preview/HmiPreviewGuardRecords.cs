using System.Text.Json;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>Options of the preview write guard (<see cref="HmiPreviewGuard"/>).</summary>
public sealed partial record HmiPreviewGuardOptions
{
    /// <summary>
    /// True (the default) drops every request that is not a read. False is monitor mode: everything reaches the
    /// server and the guard only records what it would have dropped. The tool layer allows false only when
    /// AllowAdsWrites is on and the call asks for preview writes.
    /// </summary>
    public bool BlockWrites { get; init; } = true;

    /// <summary>
    /// Names under which the server maps PLC symbols, usually the ADS runtime names (<c>PLC1</c>, see
    /// <see cref="HmiPreviewGuard.ReadAdsRuntimeNames"/>). A command whose symbol starts with one of them and a
    /// <c>.</c>, <c>:</c> or <c>[</c> is a data symbol: read without a write value it passes. Without prefixes only
    /// the read-only server functions pass, and bound values stay empty in the preview.
    /// </summary>
    public IReadOnlyList<string> DataSymbolPrefixes { get; init; } = [];

    /// <summary>Request types, read command options and read-only server functions; null for <see cref="HmiPreviewGuard.DefaultAllowList"/>.</summary>
    public HmiPreviewAllowList? AllowList { get; init; }

    /// <summary>Most blocked requests (and recorded frames) kept per document; later ones are only counted.</summary>
    public int MaxRecords { get; init; } = 500;

    /// <summary>Records every frame the page sends (passed or not), for building the allow-list from real traffic.</summary>
    internal bool RecordFrames { get; init; }

    internal void Validate()
    {
        if (MaxRecords is < 1 or > 100_000)
            throw new ArgumentOutOfRangeException(nameof(MaxRecords), "MaxRecords must be 1..100000.");
        foreach (var prefix in DataSymbolPrefixes ?? throw new ArgumentNullException(nameof(DataSymbolPrefixes)))
        {
            if (!IsValidPrefix(prefix))
                throw new ArgumentException($"'{prefix}' is not a data symbol prefix (a name like PLC1).", nameof(DataSymbolPrefixes));
        }
    }

    /// <summary>
    /// A runtime name: letters, digits and underscores. Anything wider (an empty string, a dot, a server domain
    /// with a dot) would let server functions pass as data symbols.
    /// </summary>
    internal static bool IsValidPrefix(string? prefix) => prefix is { Length: > 0 and <= 64 } && PrefixPattern().IsMatch(prefix);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex PrefixPattern();
}

/// <summary>
/// What the guard lets through besides data symbol reads: the request types it understands, command options that
/// only shape a read, server functions that only return data (<see cref="ReadOnlyFunctions"/>, called without a
/// write value) and server functions whose write value is only a query argument (<see cref="QueryFunctions"/>, such
/// as the framework handshake or a filtered list). <see cref="EngineeringEvent"/> lets through the designer
/// commands an engineering page needs to be rendered at all. Kept as data (<c>Guard/PreviewGuardAllowList.json</c>)
/// and built from the traffic recorded on real projects.
/// </summary>
public sealed record HmiPreviewAllowList(
    IReadOnlyList<string> RequestTypes,
    IReadOnlyList<string> ReadCommandOptions,
    IReadOnlyList<string> ReadOnlyFunctions,
    IReadOnlyList<string> QueryFunctions,
    HmiPreviewEngineeringEvent? EngineeringEvent = null)
{
    /// <summary>Parses the allow-list JSON (<c>requestTypes</c>, <c>readCommandOptions</c>, <c>readOnlyFunctions</c>,
    /// <c>queryFunctions</c>, optional <c>engineeringEvent</c>; other members, such as notes, are ignored).</summary>
    public static HmiPreviewAllowList Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        HmiPreviewEngineeringEvent? engineering = null;
        if (root.TryGetProperty("engineeringEvent", out var e) && e.ValueKind == JsonValueKind.Object)
            engineering = new HmiPreviewEngineeringEvent(Name(e, "symbol"), Name(e, "domain"), Name(e, "name"), List(e, "commands"));
        return new HmiPreviewAllowList(
            List(root, "requestTypes"), List(root, "readCommandOptions"), List(root, "readOnlyFunctions"), List(root, "queryFunctions"), engineering);
    }

    private static string[] List(JsonElement root, string name)
        => root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s
                ? s : throw new FormatException($"'{name}' holds something other than a name.")).ToArray()
            : throw new FormatException($"The allow-list has no '{name}' list.");

    private static string Name(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new FormatException($"The allow-list's engineeringEvent has no '{name}'.");
}

/// <summary>
/// The designer channel of an engineering page: <c>engineering.html</c> registers with the IDE designer by creating
/// server events (<see cref="Symbol"/> <c>CreateEvent</c>, domain <see cref="Domain"/>, name <see cref="Name"/>)
/// whose payload carries one command, and it renders nothing until the designer has answered. Only the commands in
/// <see cref="Commands"/> pass (registering and asking for content); commands that would change the page in the
/// designer, such as moving or syncing controls, stay blocked.
/// </summary>
public sealed record HmiPreviewEngineeringEvent(string Symbol, string Domain, string Name, IReadOnlyList<string> Commands);

/// <summary>
/// A request the guard dropped, or in monitor mode let through (<see cref="Passed"/>). <see cref="Channel"/> is
/// "websocket", "http" or "window". <see cref="Kind"/>: "write" (a write value for a data symbol), "functionCall" (a
/// server function not on the read-only list, with or without a write value), "engineeringCommand" (a designer
/// command other than registering and asking for content), "commandOption" (a command option that is not a read
/// option), "requestType" (an unknown request type), "malformed" or "binary" (frames the guard cannot read or that are
/// not plain JSON.stringify output, such as duplicate keys or a field spelled "WriteValue"), "httpMethod" (an HTTP
/// request or form post other than GET, HEAD and OPTIONS), "popup" (window.open, or a link or form aimed at a new
/// window, which would open a tab without the guard) and "serviceWorker" (a service worker registration). <see cref="Value"/> describes a write value
/// without its content: a number or boolean, or the length of a string (<c>string(8)</c>).
/// </summary>
public sealed record HmiBlockedWrite(
    string Channel,
    string Kind,
    string? Symbol,
    string? RequestType,
    string? RequestId,
    string? Value,
    string? Detail,
    bool Passed,
    DateTimeOffset Time);

/// <summary>A WebSocket the guard pointed back at the page's own server (<see cref="From"/> was the origin the page asked for).</summary>
public sealed record HmiPreviewSocketRedirect(string From, string To, DateTimeOffset Time);

/// <summary>What the guard recorded in one document.</summary>
public sealed record HmiPreviewGuardReport(
    bool BlockWrites,
    IReadOnlyList<HmiBlockedWrite> Blocked,
    IReadOnlyList<HmiPreviewSocketRedirect> Redirects,
    int AllowedFrames,
    int BlockedRequests,
    int DroppedRecords);
