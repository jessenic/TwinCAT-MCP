using System.ComponentModel;
using System.Text.RegularExpressions;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>What edit_plc_object runs after the writes: nothing, CheckAllObjects (does not save) or a build (saves first).</summary>
public enum PlcVerifyMode
{
    None,
    Check,
    Build,
}

/// <summary>One network operation of edit_plc_object (the same operations as edit_plc_object_network).</summary>
/// <param name="Operation">replace, insert or delete.</param>
/// <param name="Network">replace/delete: the 1-based number, title or label ('#3' is always position 3). insert: the number the new network gets; omit or 0 to append.</param>
/// <param name="NetworkId">replace/delete: the network's Id from the read. The Id decides; Network is then only a hint.</param>
/// <param name="ExpectedNetworkHash">replace/delete with NetworkId: the network's Hash from the read.</param>
/// <param name="NetworkXml">replace/insert: one &lt;o&gt; element as returned by read_plc_object_code with network=.</param>
/// <param name="NetworkXmlFile">replace/insert: absolute path of a strict UTF-8 file with the network XML, instead of NetworkXml.</param>
public sealed record PlcNetworkOperation(
    [property: Description("replace, insert or delete.")] string Operation,
    [property: Description("replace/delete: 1-based number, title or label ('#3' is always position 3). insert: the number the new network gets; omit or 0 to append.")] string? Network = null,
    [property: Description("replace/delete: the network's Id from the read (Body.Networks[].Id). Recommended.")] string? NetworkId = null,
    [property: Description("replace/delete with NetworkId: the network's Hash from the read.")] string? ExpectedNetworkHash = null,
    [property: Description("replace/insert: the network's XML (one <o> element).")] string? NetworkXml = null,
    [property: Description("replace/insert: absolute path of a strict UTF-8 file with the network XML, instead of NetworkXml.")] string? NetworkXmlFile = null);

/// <summary>What edit_plc_object changes and how it checks the result.</summary>
public sealed record PlcEditRequest
{
    /// <summary>The complete new declaration, or null to leave it.</summary>
    public string? Declaration { get; init; }

    /// <summary>Makes the new implementation from the current one (a whole body or network operations), or null to leave it.</summary>
    public Func<string, string>? Implementation { get; init; }

    public string? ExpectedDeclarationHash { get; init; }
    public string? ExpectedImplementationHash { get; init; }

    /// <summary>A further check on the current implementation (network Ids and hashes).</summary>
    public Func<string, PlcWriteConflict?>? ImplementationPrecondition { get; init; }

    /// <summary>The network one network operation named (null for a whole body or several operations).</summary>
    public Func<GraphicalEditScope?>? Scope { get; init; }

    public int? AllowRemoval { get; init; }

    /// <summary>The removals the operations confirmed themselves (SFC confirmRemovals), read after the body was made.</summary>
    public Func<int?>? ConfirmedRemovals { get; init; }
    public PlcVerifyMode Verify { get; init; }
    public bool RollbackOnError { get; init; } = true;
    public bool Save { get; init; }
    public bool DryRun { get; init; }
}

/// <summary>A compiler message the IDE showed (Error List entry or an error line of an output pane).</summary>
/// <param name="Source">"Error List" or the output pane's name.</param>
public sealed record PlcIdeMessage(string Source, string Severity, string Description, string? File = null, int? Line = null);

/// <summary>The compiler messages read at one moment: the Error List and the text of each output pane.</summary>
public sealed record PlcIdeMessageSnapshot(IReadOnlyList<BuildErrorInfo> ErrorList, IReadOnlyDictionary<string, string> Panes, IReadOnlyList<string> Problems)
{
    public static PlcIdeMessageSnapshot Empty { get; } = new([], new Dictionary<string, string>(), []);
}

/// <summary>
/// The pure parts of edit_plc_object (hardening plan, section 2 step 12): verify mode, network operations, the
/// compiler messages a check or build added and which of them belong to the edited object, and the texts that
/// explain what a rollback can and cannot undo.
/// </summary>
public static class PlcEditTransaction
{
    /// <summary>At most this many messages are returned per list.</summary>
    public const int MaxMessages = 50;

    public static PlcVerifyMode ParseVerify(string? verify) => (verify ?? "none").Trim().ToLowerInvariant() switch
    {
        "" or "none" => PlcVerifyMode.None,
        "check" => PlcVerifyMode.Check,
        "build" => PlcVerifyMode.Build,
        _ => throw new ArgumentException("verify must be none, check or build."),
    };

    // ---- network operations -------------------------------------------------------------------------------

    /// <summary>Checks the operations' arguments before anything is read. Network XML must already be resolved from files.</summary>
    public static IReadOnlyList<PlcNetworkOperation> Normalize(IReadOnlyList<PlcNetworkOperation> operations)
    {
        if (operations.Count == 0)
            throw new ArgumentException("networkOperations is empty.");
        if (operations.Count > 50)
            throw new ArgumentException("At most 50 network operations go in one edit.");
        var result = new List<PlcNetworkOperation>();
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            var name = op.Operation?.Trim().ToLowerInvariant();
            var where = $"networkOperations[{i}]";
            if (name is not ("replace" or "insert" or "delete"))
                throw new ArgumentException($"{where}: operation must be replace, insert or delete.");
            var byId = !string.IsNullOrWhiteSpace(op.NetworkId);
            if (name == "delete" && op.NetworkXml is not null)
                throw new ArgumentException($"{where}: delete takes no network XML.");
            if (name != "delete" && string.IsNullOrWhiteSpace(op.NetworkXml))
                throw new ArgumentException($"{where}: {name} needs networkXml or networkXmlFile.");
            if (name == "insert" && byId)
                throw new ArgumentException($"{where}: insert takes no networkId: the new network has none yet.");
            if (!byId && !string.IsNullOrWhiteSpace(op.ExpectedNetworkHash))
                throw new ArgumentException($"{where}: expectedNetworkHash needs networkId.");
            if (name != "insert" && string.IsNullOrWhiteSpace(op.Network) && !byId)
                throw new ArgumentException($"{where}: {name} needs networkId (recommended) or network.");
            if (name == "insert" && !string.IsNullOrWhiteSpace(op.Network) && !int.TryParse(op.Network.Trim(), out _))
                throw new ArgumentException($"{where}: for insert, network is the number the new network gets (1 = first; 0 or omitted = append).");
            result.Add(op with { Operation = name });
        }
        return result;
    }

    /// <summary>
    /// The precondition of the operations on the body as it is now: every network named by Id exists and has the
    /// expected hash. Ids refer to the body the caller read, so they are checked before any operation runs.
    /// </summary>
    public static PlcWriteConflict? CheckNetworks(string body, IReadOnlyList<PlcNetworkOperation> operations)
    {
        if (!NwlNetworks.IsNwl(body))
            return null; // the apply step refuses with its own message
        foreach (var op in operations.Where(o => !string.IsNullOrWhiteSpace(o.NetworkId)))
        {
            var (_, conflict) = PlcWriteProtocol.CheckNetwork(body, op.NetworkId!, op.ExpectedNetworkHash);
            if (conflict is not null)
                return conflict;
        }
        return null;
    }

    /// <summary>
    /// Applies the operations in order. A network named by Id is found by that Id in the body as the earlier
    /// operations left it; a position or title is read in that body too. <paramref name="scope"/> is the network one
    /// single operation names (null for several, so old and new networks are matched by content).
    /// </summary>
    public static string ApplyNetworkOperations(string body, IReadOnlyList<PlcNetworkOperation> operations, string treePath, List<string> hints,
        out GraphicalEditScope? scope)
    {
        if (!NwlNetworks.IsNwl(body))
            throw new ArgumentException($"'{treePath}' has no FBD/LD body (it is {GraphicalCodeRenderer.LanguageOf(body) ?? "ST"}); networks can only be edited in FBD/LD.");
        scope = null;
        var current = body;
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            var selector = op.Network;
            if (!string.IsNullOrWhiteSpace(op.NetworkId))
            {
                var at = NwlNetworks.FindById(current, op.NetworkId!)
                         ?? throw new ArgumentException($"networkOperations[{i}]: no network has the Id '{op.NetworkId}' after the operations before it.");
                if (!string.IsNullOrWhiteSpace(op.Network))
                {
                    int? hinted = null;
                    try { hinted = NwlNetworks.ResolveIndex(current, op.Network!); }
                    catch (ArgumentException) { }
                    if (hinted != at)
                        hints.Add($"networkOperations[{i}]: network '{op.Network}' was a hint; the network with Id {op.NetworkId} is number {at}, and that one was changed.");
                }
                selector = $"#{at}";
            }
            int affected;
            switch (op.Operation)
            {
                case "replace":
                    affected = NwlNetworks.ResolveIndex(current, selector!);
                    current = NwlNetworks.Replace(current, selector!, op.NetworkXml!);
                    break;
                case "delete":
                    affected = NwlNetworks.ResolveIndex(current, selector!);
                    current = NwlNetworks.Delete(current, selector!);
                    break;
                default:
                    var position = string.IsNullOrWhiteSpace(op.Network) ? 0 : int.Parse(op.Network.Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    current = NwlNetworks.Insert(current, position, op.NetworkXml!);
                    affected = position == 0 ? NwlNetworks.List(current).Count : position;
                    break;
            }
            if (operations.Count == 1)
                scope = new GraphicalEditScope(op.Operation, affected);
        }
        return current;
    }

    // ---- compiler messages --------------------------------------------------------------------------------

    private static readonly Regex Position = new(@"\(\s*\d+\s*(,\s*\d+\s*)*\)", RegexOptions.CultureInvariant);
    private static readonly Regex Blanks = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex CountLine = new(@"\b\d+\s+(error|errors|error\(s\))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ErrorWord = new(@"(^|[\s:\]])error\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The compiler error lines of an output pane's text: lines with the word "error", without summary lines that count errors.</summary>
    public static IReadOnlyList<string> ErrorLines(string? paneText)
    {
        if (string.IsNullOrEmpty(paneText))
            return [];
        return paneText.Split('\n')
            .Select(l => l.TrimEnd('\r').Trim())
            .Where(l => l.Length > 0 && ErrorWord.IsMatch(l) && !CountLine.IsMatch(l) && !l.StartsWith("=====", StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>The text a pane gained between two reads: the new part when the pane was appended to, all of it when it was cleared.</summary>
    public static string PaneDelta(string? before, string? after)
    {
        if (string.IsNullOrEmpty(after))
            return "";
        if (!string.IsNullOrEmpty(before) && after.StartsWith(before, StringComparison.Ordinal))
            return after[before.Length..];
        return after;
    }

    /// <summary>
    /// The messages of one run (a check or a build): the Error List after it, and the error lines each output pane
    /// gained during it.
    /// </summary>
    public static IReadOnlyList<PlcIdeMessage> RunMessages(PlcIdeMessageSnapshot beforeRun, PlcIdeMessageSnapshot afterRun)
    {
        var messages = afterRun.ErrorList.Select(e => new PlcIdeMessage("Error List", e.Severity, e.Description,
            string.IsNullOrEmpty(e.FileName) ? null : e.FileName, e.Line > 0 ? e.Line : null)).ToList();
        foreach (var (pane, text) in afterRun.Panes)
        {
            beforeRun.Panes.TryGetValue(pane, out var old);
            messages.AddRange(ErrorLines(PaneDelta(old, text)).Select(l => new PlcIdeMessage(pane, "Error", l)));
        }
        return messages;
    }

    /// <summary>The messages a baseline that is not a run shows: the Error List and every error line of every pane.</summary>
    public static IReadOnlyList<PlcIdeMessage> StandingMessages(PlcIdeMessageSnapshot snapshot)
        => RunMessages(PlcIdeMessageSnapshot.Empty, snapshot);

    /// <summary>The key two messages are compared by: source, severity, text and file, without line and column numbers (an edit moves them).</summary>
    public static string Key(PlcIdeMessage message)
        => $"{message.Source}|{message.Severity.ToUpperInvariant()}|{Blanks.Replace(Position.Replace(message.Description, ""), " ").Trim()}|{message.File}";

    /// <summary>
    /// The errors of <paramref name="after"/> that <paramref name="baseline"/> did not have (a multiset difference:
    /// an error listed twice after and once before is new once), split into those of the object and the others.
    /// </summary>
    public static (IReadOnlyList<PlcIdeMessage> Object, IReadOnlyList<PlcIdeMessage> Other) NewErrors(
        IReadOnlyList<PlcIdeMessage> baseline, IReadOnlyList<PlcIdeMessage> after, IReadOnlyList<string> objectNames, string? objectFile)
    {
        static bool IsError(PlcIdeMessage m) => m.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase);
        var counts = baseline.Where(IsError).GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        var mine = new List<PlcIdeMessage>();
        var other = new List<PlcIdeMessage>();
        foreach (var message in after.Where(IsError))
        {
            var key = Key(message);
            if (counts.TryGetValue(key, out var count) && count > 0)
            {
                counts[key] = count - 1;
                continue;
            }
            (BelongsTo(message, objectNames, objectFile) ? mine : other).Add(message);
        }
        return (Dedupe(mine), Dedupe(other));

        // The same error reported in the Error List and in an output pane is one error.
        static IReadOnlyList<PlcIdeMessage> Dedupe(List<PlcIdeMessage> list)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<PlcIdeMessage>();
            foreach (var message in list.OrderBy(m => m.Source == "Error List" ? 0 : 1))
            {
                var text = Blanks.Replace(Position.Replace(message.Description, ""), " ").Trim();
                if (result.Any(r => r.Source != message.Source && Core(r.Description) is { Length: > 0 } core && text.Contains(core, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (seen.Add(message.Source + "|" + text))
                    result.Add(message);
            }
            return result.Take(MaxMessages).ToList();
        }

        static string Core(string description) => Blanks.Replace(Position.Replace(description, ""), " ").Trim();
    }

    /// <summary>
    /// Whether a message is about the edited object: its file (the error list's File or the file name in the line)
    /// is the object's file, or it names the object as a whole word (an error in a caller that says the object is
    /// not defined is about the object too).
    /// </summary>
    public static bool BelongsTo(PlcIdeMessage message, IReadOnlyList<string> objectNames, string? objectFile)
    {
        var fileName = objectFile is null ? null : Path.GetFileName(objectFile);
        if (fileName is { Length: > 0 })
        {
            if (message.File is { Length: > 0 } file && string.Equals(SafeFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (message.Description.Contains(fileName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var name in objectNames.Where(n => n.Length > 0))
        {
            if (Regex.IsMatch(message.Description, $@"(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    private static string SafeFileName(string path)
    {
        try { return Path.GetFileName(path); }
        catch (ArgumentException) { return path; }
    }

    // ---- rollback -----------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a write may have changed its part, so a rollback must look at it: it applied, it may have applied (the
    /// read-back failed), or a dialog stopped it. A write refused before its setter ran (a conflict, a check) did not.
    /// </summary>
    public static bool WriteTouched(bool applied, bool mayHaveApplied, bool blocked) => applied || mayHaveApplied || blocked;

    /// <summary>
    /// Whether a rollback may write the text from before over the current text: only while the part holds what the
    /// write left (<paramref name="left"/>). Other text was changed after the write by somebody else and is kept.
    /// </summary>
    public static bool MayRollBack(string? currentHash, string? left)
        => currentHash is not null && left is not null && PlcWriteProtocol.HashMatches(left, currentHash);

    // ---- texts --------------------------------------------------------------------------------------------

    /// <summary>What persistence the verification caused, and what a rollback after it can undo.</summary>
    public static string PersistenceNote(PlcVerifyMode verify, bool rolledBack) => verify switch
    {
        PlcVerifyMode.Build when rolledBack =>
            "The build saved the project first (measured), so the edited text was persisted before the rollback. The rollback wrote the text from before " +
            "back and saved the object's file again; other files the build saved stay saved.",
        PlcVerifyMode.Build =>
            "The build saved the project first (measured): the edit and every other unsaved change in XAE are on disk.",
        PlcVerifyMode.Check when rolledBack =>
            "CheckAllObjects does not save (measured). Each write saves the object's file, so the rollback wrote the text from before back and saved that file again.",
        PlcVerifyMode.Check =>
            "CheckAllObjects does not save (measured). The writes saved the object's file; the project files are saved only by save=true or save_project.",
        _ when rolledBack =>
            "Each write saves the object's file, so the rollback wrote the text from before back and saved that file again.",
        _ =>"The writes saved the object's file; the project files are saved only by save=true or save_project.",
    };
}
