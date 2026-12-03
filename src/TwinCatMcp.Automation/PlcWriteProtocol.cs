using System.Text.Json;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>
/// The object changed since the caller read it, so nothing was written.
/// </summary>
/// <param name="Message">What differs, and what to do.</param>
/// <param name="CurrentHash">The hash the object (or the named network) has now.</param>
/// <param name="CurrentView">The current view: the rendered view of a graphical body or network, or ST text up to the inline limit.</param>
public sealed record PlcWriteConflict(string Message, string CurrentHash, string? CurrentView);

/// <summary>What a write adds, removes and changes.</summary>
/// <param name="Unit">"networks" for FBD/LD bodies, "lines" for everything else (lines of the view or of the text).</param>
public sealed record PlcChangeCounts(string Unit, int Added, int Removed, int Changed);

/// <summary>The preview of a write: hashes before and after, a diff of the view, and counts.</summary>
/// <param name="Changed">The new text is different code (by hash).</param>
/// <param name="Sha256Before">Hash of the current text (the same hash reads return).</param>
/// <param name="Sha256After">Hash the text would have after the write.</param>
/// <param name="Diff">Unified diff of the rendered view (per network for FBD/LD) or of the text. Null when nothing changed.</param>
/// <param name="XmlChangedOutsideView">A graphical body whose XML changes while its view stays the same.</param>
/// <param name="ChangedOutsideView">FBD/LD: the networks whose XML changes while their view stays the same.</param>
/// <param name="DiffTruncated">The diff was cut at <see cref="PlcWriteProtocol.MaxDiffChars"/>.</param>
public sealed record PlcWritePreview(bool Changed, string Sha256Before, string Sha256After, string? Diff, PlcChangeCounts Counts,
    bool XmlChangedOutsideView, IReadOnlyList<string>? ChangedOutsideView, bool DiffTruncated);

/// <summary>
/// The pure parts of the IDE write protocol for PLC code (hardening plan, section 2): hashes and preconditions,
/// the dry-run preview, and the audit details. The hash is the one reads return: for a graphical body the SHA-256
/// of its canonical form (BodyHash), for text the SHA-256 of the text with line ends made LF and trailing line
/// breaks dropped.
/// </summary>
public static class PlcWriteProtocol
{
    /// <summary>Text up to this length is returned inline (PreviousText, CurrentView of ST); longer text goes to the backup.</summary>
    public const int InlineTextLimit = 4000;

    /// <summary>A dry-run diff longer than this is cut.</summary>
    public const int MaxDiffChars = 30_000;

    /// <summary>A view returned with a conflict longer than this is cut.</summary>
    public const int MaxViewChars = 20_000;

    /// <summary>The hash of code as reads return it (BodyHash for graphical bodies, the text hash otherwise).</summary>
    public static string Hash(string? text) => PlcCodeComparison.Fingerprint(text);

    /// <summary>Whether a hash the caller passed is <paramref name="actual"/> (hex, any case, surrounding blanks ignored).</summary>
    public static bool HashMatches(string? expected, string actual)
        => string.Equals(expected?.Trim(), actual, StringComparison.OrdinalIgnoreCase);

    /// <summary>Null when <paramref name="expected"/> is not given or matches; otherwise the conflict.</summary>
    public static PlcWriteConflict? CheckExpected(string current, string? expected, string what)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return null;
        var hash = Hash(current);
        if (HashMatches(expected, hash))
            return null;
        return new PlcWriteConflict(
            $"The {what} changed since it was read: the expected hash is {Short(expected)}, the current hash is {Short(hash)}. Nothing was written. " +
            "Read it again and redo the edit on the current text.", hash, CurrentView(current));
    }

    /// <summary>
    /// The precondition of a network operation: the network with Id <paramref name="networkId"/> must exist and, when
    /// <paramref name="expectedNetworkHash"/> is given, have that hash. Returns the network's position (the Id decides;
    /// a position passed by the caller is only a hint) or the conflict.
    /// </summary>
    public static (int? Index, PlcWriteConflict? Conflict) CheckNetwork(string body, string networkId, string? expectedNetworkHash)
    {
        int? index;
        try { index = NwlNetworks.FindById(body, networkId); }
        catch (ArgumentException ex)
        {
            return (null, new PlcWriteConflict($"{ex.Message} Nothing was written.", Hash(body), null));
        }
        if (index is not { } at)
            return (null, new PlcWriteConflict(
                $"No network has the Id '{networkId}' any more. Nothing was written. Read the body again (listNetworks=true) and pick the network by its current Id.",
                Hash(body), Cap(GraphicalCodeRenderer.Render(body))));

        var hash = NwlNetworks.NetworkHash(body, at);
        if (string.IsNullOrWhiteSpace(expectedNetworkHash) || HashMatches(expectedNetworkHash, hash))
            return (at, null);
        return (at, new PlcWriteConflict(
            $"Network {networkId} (now number {at}) changed since it was read: the expected hash is {Short(expectedNetworkHash)}, the current hash is {hash}. " +
            "Nothing was written. Read the network again and redo the edit.", hash, Cap(NwlNetworks.RenderNetworkView(body, at, at)?.Text)));
    }

    /// <summary>What a conflict shows of the current text: the view of a graphical body, ST text up to the inline limit.</summary>
    public static string? CurrentView(string text)
        => GraphicalCodeRenderer.RootTag(text) is not null
            ? Cap(GraphicalCodeRenderer.Render(text))
            : text.Length <= InlineTextLimit ? text : null;

    /// <summary>
    /// The dry-run preview of replacing <paramref name="before"/> with <paramref name="after"/>. FBD/LD bodies are
    /// compared network by network (matched by Id when the Ids are unique, else by position) and each changed network
    /// gets its own diff of the rendered view; other graphical bodies get a diff of the whole view; text gets a text
    /// diff. Never contains the XML itself.
    /// </summary>
    public static PlcWritePreview Preview(string before, string after, string label)
    {
        var hashBefore = Hash(before);
        var hashAfter = Hash(after);
        var changed = !string.Equals(hashBefore, hashAfter, StringComparison.Ordinal);
        var graphical = GraphicalCodeRenderer.RootTag(before) is not null || GraphicalCodeRenderer.RootTag(after) is not null;

        if (!graphical)
        {
            var diff = HmiUnifiedDiff.Create(Lf(before), Lf(after), label);
            var (added, removed) = LineCounts(diff);
            var (text, cut) = CapDiff(diff);
            return new PlcWritePreview(changed, hashBefore, hashAfter, text.Length == 0 ? null : text,
                new PlcChangeCounts("lines", added, removed, 0), false, null, cut);
        }

        var viewBefore = SafeRender(before);
        var viewAfter = SafeRender(after);
        var outsideView = changed && viewBefore == viewAfter;

        if (NwlNetworks.IsNwl(before) && NwlNetworks.IsNwl(after) &&
            GraphicalBodyInfo.Of(before)?.Networks is { } oldNetworks && GraphicalBodyInfo.Of(after)?.Networks is { } newNetworks)
        {
            var (diff, counts, quiet) = NetworkDiff(before, after, oldNetworks, newNetworks, label);
            var (text, cut) = CapDiff(diff);
            return new PlcWritePreview(changed, hashBefore, hashAfter, text.Length == 0 ? null : text, counts,
                outsideView, quiet.Count > 0 ? quiet : null, cut);
        }

        var whole = HmiUnifiedDiff.Create(viewBefore, viewAfter, label);
        var (plus, minus) = LineCounts(whole);
        var (capped, truncated) = CapDiff(whole);
        return new PlcWritePreview(changed, hashBefore, hashAfter, capped.Length == 0 ? null : capped,
            new PlcChangeCounts("lines", plus, minus, 0), outsideView, null, truncated);
    }

    private static (string Diff, PlcChangeCounts Counts, List<string> Quiet) NetworkDiff(string before, string after,
        IReadOnlyList<NwlNetworkSummary> oldNetworks, IReadOnlyList<NwlNetworkSummary> newNetworks, string label)
    {
        // Ids decide when every network on both sides has one and none is used twice; otherwise positions do.
        static bool UniqueIds(IReadOnlyList<NwlNetworkSummary> list)
            => list.All(n => NwlNetworks.NormalizeId(n.Id) is not null) && list.Select(n => NwlNetworks.NormalizeId(n.Id)).Distinct().Count() == list.Count;
        var byId = UniqueIds(oldNetworks) && UniqueIds(newNetworks);
        string Key(NwlNetworkSummary n) => byId ? "id:" + NwlNetworks.NormalizeId(n.Id) : "pos:" + n.Index;

        var oldByKey = oldNetworks.ToDictionary(Key);
        var newKeys = newNetworks.Select(Key).ToHashSet();
        var parts = new List<string>();
        var quiet = new List<string>();
        int added = 0, removed = 0, changedCount = 0;

        foreach (var network in newNetworks)
        {
            var name = $"{label}/network {(network.Id is { } id ? NwlNetworks.NormalizeId(id) : "#" + network.Index)}";
            if (!oldByKey.TryGetValue(Key(network), out var old))
            {
                added++;
                parts.Add(HmiUnifiedDiff.Create("", NetworkView(after, network.Index, network.Index), name + " (added)"));
                continue;
            }
            if (old.Hash == network.Hash)
                continue;
            changedCount++;
            var oldView = NetworkView(before, old.Index, network.Index);
            var newView = NetworkView(after, network.Index, network.Index);
            if (oldView == newView)
                quiet.Add($"network {network.Index}{(network.Id is { } nid ? $" (Id {NwlNetworks.NormalizeId(nid)})" : "")}");
            else
                parts.Add(HmiUnifiedDiff.Create(oldView, newView, name));
        }
        foreach (var old in oldNetworks.Where(n => !newKeys.Contains(Key(n))))
        {
            removed++;
            var name = $"{label}/network {(old.Id is { } id ? NwlNetworks.NormalizeId(id) : "#" + old.Index)}";
            parts.Add(HmiUnifiedDiff.Create(NetworkView(before, old.Index, old.Index), "", name + " (removed)"));
        }

        // Network order, list comments and other body-level fields: shown when the networks alone do not explain the change.
        if (parts.Count == 0 && quiet.Count == 0 && Hash(before) != Hash(after))
        {
            var whole = HmiUnifiedDiff.Create(SafeRender(before), SafeRender(after), label);
            if (whole.Length > 0)
                parts.Add(whole);
            else
                quiet.Add("body-level fields outside the networks");
        }
        return (string.Concat(parts), new PlcChangeCounts("networks", added, removed, changedCount), quiet);
    }

    private static string NetworkView(string body, int index, int number)
    {
        try { return NwlNetworks.RenderNetworkView(body, index, number)?.Text ?? ""; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or System.Xml.XmlException) { return $"(* the network cannot be rendered: {ex.Message} *)"; }
    }

    private static string SafeRender(string text)
    {
        try { return GraphicalCodeRenderer.Render(text) ?? Lf(text); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or System.Xml.XmlException or InvalidOperationException) { return $"(* the body cannot be rendered: {ex.Message} *)"; }
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static (int Added, int Removed) LineCounts(string diff)
    {
        var lines = diff.Split('\n');
        return (lines.Count(l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal)),
                lines.Count(l => l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal)));
    }

    private static (string Text, bool Cut) CapDiff(string diff)
        => diff.Length <= MaxDiffChars ? (diff, false) : (diff[..MaxDiffChars] + "\n(* diff cut here *)\n", true);

    private static string? Cap(string? text)
        => text is null || text.Length <= MaxViewChars ? text : text[..MaxViewChars] + $"\n(* view cut at {MaxViewChars} of {text.Length} characters *)";

    private static string Short(string? hash)
    {
        var text = hash?.Trim() ?? "";
        return text.Length > 16 ? text[..16] + "..." : text;
    }

    /// <summary>The Details of the audit entry that records the outcome of a write, restore or delete (one JSON object).</summary>
    public static string AuditDetails(bool dryRun, string? sha256Before, string? sha256After, string? backupPath, string verification, string? operation = null)
        => JsonSerializer.Serialize(new { Operation = operation, DryRun = dryRun, Sha256Before = sha256Before, Sha256After = sha256After, BackupPath = backupPath, Verification = verification });

    /// <summary>The verification outcome of a write for the audit log.</summary>
    public static string Verification(Models.PlcCodeWriteResult result)
        => result.Conflict ? "conflict"
            : result.Blocked ? "blocked by a dialog"
            : result.Applied is false && result.Error is not null ? "refused"
            : result.Verified ? "verified"
            : result.MayHaveApplied ? "unknown"
            : result.Error is not null ? "mismatch"
            : "not written";
}
