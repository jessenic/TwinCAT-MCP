namespace TwinCatMcp.Source;

/// <summary>
/// What an edit of a graphical body removes. A body that was cut short (networks dropped in the middle, an input
/// subtree lost three levels down, a 20-input AND shortened to 12) is well-formed and passes every structural rule,
/// so removals are counted on their own: in FBD/LD the networks, and per network the boxes, the operands and each
/// box's inputs; in CFC the elements and the connections.
/// </summary>
/// <param name="Count">How many removals the guard counted; pass this number as allowRemoval to write anyway.</param>
/// <param name="Items">The removals, by network and operand name (or CFC element), one line each.</param>
/// <param name="Requested">Removals the operation asked for by name (a network delete); listed, not counted.</param>
/// <param name="Blocked">True when the edit removes something and allowRemoval does not equal <see cref="Count"/>.</param>
/// <param name="Message">Why the write is refused, when <see cref="Blocked"/>.</param>
public sealed record GraphicalRemovalReport(int Count, IReadOnlyList<string> Items, IReadOnlyList<string> Requested, bool Blocked, string? Message)
{
    public static readonly GraphicalRemovalReport None = new(0, [], [], false, null);

    internal static GraphicalRemovalReport From(int count, List<string> items, List<string> requested, int? allowRemoval)
    {
        if (count == 0)
            return new GraphicalRemovalReport(0, items, requested, false, null);
        var listed = string.Join(" | ", items.Take(12)) + (items.Count > 12 ? $" (+{items.Count - 12} more)" : "");
        if (allowRemoval == count)
            return new GraphicalRemovalReport(count, items, requested, false, null);
        var message = allowRemoval is null
            ? $"The edit removes {count} item(s): {listed}. A body cut short looks like this. If the removal is intended, pass allowRemoval={count}."
            : $"The edit removes {count} item(s), but allowRemoval={allowRemoval}: {listed}. Pass allowRemoval={count} if that is what you mean.";
        return new GraphicalRemovalReport(count, items, requested, true, message);
    }

    /// <summary>The multiset difference: each name as often as it occurs more in <paramref name="before"/> than in <paramref name="after"/>.</summary>
    internal static List<string> Lost(IEnumerable<string> before, IEnumerable<string> after)
    {
        var left = after.GroupBy(n => n, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var lost = new List<string>();
        foreach (var name in before)
        {
            if (left.TryGetValue(name, out var n) && n > 0)
                left[name] = n - 1;
            else
                lost.Add(name);
        }
        return lost;
    }

    internal static string Names(List<string> names, int max = 12)
        => names.Count == 0 ? "" : string.Join(", ", names.Take(max)) + (names.Count > max ? $", +{names.Count - max} more" : "");
}
