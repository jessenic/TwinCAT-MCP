using TwinCatMcp.Automation.Models;
using TwinCatMcp.Hmi.Authoring;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// What the IDE reported because of a mutation: Error List entries that were not there before and the text the
/// "TwinCAT HMI" output pane gained. Best effort: a snapshot that cannot be read leaves a note, never an error, and
/// nothing is read while XAE shows a dialog.
/// </summary>
internal sealed class HmiErrorCollector
{
    private const int MaxOutputChars = 4000;

    private readonly XaeShellSession? _session;
    private readonly HmiIdeMessages? _before;

    private HmiErrorCollector(XaeShellSession? session, HmiIdeMessages? before)
    {
        _session = session;
        _before = before;
    }

    /// <summary>A collector that reads nothing (Files mode: there is no IDE to report anything).</summary>
    public static HmiErrorCollector None { get; } = new(null, null);

    public static async Task<HmiErrorCollector> StartAsync(XaeShellSession session, CancellationToken ct)
    {
        HmiIdeMessages? before = null;
        try { before = await session.ReadIdeMessagesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { before = new HmiIdeMessages([], null, [ex.Message]); }
        return new HmiErrorCollector(session, before);
    }

    /// <summary>New Error List entries and new output pane lines since <see cref="StartAsync"/>; null when there is nothing new.</summary>
    public async Task<IReadOnlyList<string>?> DeltaAsync(CancellationToken ct)
    {
        if (_session is null)
            return null;
        HmiIdeMessages after;
        try { after = await _session.ReadIdeMessagesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return [$"(IDE messages not read: {ex.Message})"]; }
        var lines = Delta(_before, after);
        return lines.Count > 0 ? lines : null;
    }

    internal static List<string> Delta(HmiIdeMessages? before, HmiIdeMessages after)
    {
        var lines = new List<string>();
        var previous = (before?.ErrorList ?? []).Select(Describe).GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        foreach (var entry in after.ErrorList.Select(Describe))
        {
            if (previous.TryGetValue(entry, out var count) && count > 0)
                previous[entry] = count - 1;
            else
                lines.Add(entry);
        }

        if (after.OutputPane is { Length: > 0 } pane)
        {
            var old = before?.OutputPane ?? "";
            // The pane only grows while the IDE runs; when it was cleared, everything in it is new.
            var added = pane.StartsWith(old, StringComparison.Ordinal) ? pane[old.Length..] : pane;
            foreach (var line in added.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0))
                lines.Add("TwinCAT HMI: " + line.Trim());
        }
        if (lines.Sum(l => l.Length) > MaxOutputChars)
        {
            var kept = new List<string>();
            var total = 0;
            foreach (var line in lines)
            {
                if ((total += line.Length) > MaxOutputChars)
                    break;
                kept.Add(line);
            }
            kept.Add($"… {lines.Count - kept.Count} more line(s)");
            lines = kept;
        }
        foreach (var problem in after.Problems.Where(p => !p.Contains("No XAE", StringComparison.Ordinal)))
            lines.Add($"(IDE messages partly unread: {problem})");
        return lines;
    }

    private static string Describe(BuildErrorInfo e)
        => $"{e.Severity}: {e.Description}{(e.FileName is { Length: > 0 } f ? $" ({Path.GetFileName(f)}{(e.Line > 0 ? ":" + e.Line : "")})" : "")}";
}

/// <summary>The attached XAE as the editor side of the page write protocol.</summary>
internal sealed class HmiIdeEditorHost(XaeShellSession session) : IHmiEditorHost
{
    public async Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct)
        => await session.CloseHmiDocumentAsync(fullPath, ct) is { } closed ? new HmiTabState(closed.WasDirty, closed.Message) : null;

    public Task ReopenAsync(string fullPath, CancellationToken ct) => session.OpenDocumentAsync(fullPath, ct);
}
