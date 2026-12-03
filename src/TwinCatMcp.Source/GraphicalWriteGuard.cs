namespace TwinCatMcp.Source;

/// <summary>The checks before a graphical body is written, as one answer for the write tools.</summary>
/// <param name="Body">The text to write: the new body with the server's repairs.</param>
/// <param name="Refusal">Why the write must not happen; null when it may.</param>
/// <param name="Warnings">What the caller should know: new warnings, accepted overrides, violations the stored body already had.</param>
/// <param name="Repairs">What the server changed in the inserted or changed parts.</param>
/// <param name="Removals">What the edit removes (by network and operand name, or CFC element).</param>
/// <param name="RemovalCount">The number to pass as allowRemoval to write a body that removes something.</param>
public sealed record GraphicalWriteCheck(string Body, string? Refusal, IReadOnlyList<string> Warnings, IReadOnlyList<string> Repairs,
    IReadOnlyList<string> Removals, int RemovalCount);

/// <summary>
/// Runs <see cref="NwlValidator"/> or <see cref="CfcValidator"/> on an edit and turns the result into a refusal or
/// warnings. An SFC body goes to <see cref="SfcWriteRule"/>: only attribute values of the stored chart may change.
/// </summary>
public static class GraphicalWriteGuard
{
    private const int MaxListed = 10;

    /// <param name="previous">The stored body; null when there is none.</param>
    /// <param name="next">The body the caller wants written.</param>
    /// <param name="scope">The network a network operation named; null for a whole-body write.</param>
    /// <param name="allowRemoval">The removal count the caller expects (from a dry run); null when nothing may be removed.</param>
    /// <param name="allowInputFlagMismatch">No longer has an effect. A box with fewer InputFlags entries than inputs is
    /// stored by XAE, but the POU then drops out of the compile and out of the PLCopen export (docs/GRAPHICAL_PROBES.md,
    /// section 2), so it is always refused.</param>
    /// <param name="declaration">The POU's declaration, for the CFC instance check.</param>
    public static GraphicalWriteCheck Check(string? previous, string next, GraphicalEditScope? scope = null, int? allowRemoval = null,
        bool allowInputFlagMismatch = false, string? declaration = null)
    {
        if (GraphicalBody.RootTagOf(next) == "SFC")
            return SfcWriteRule.Check(previous, next);

        var result = GraphicalBody.RootTagOf(next) switch
        {
            "NWL" => NwlValidator.Check(previous, next, scope, allowRemoval),
            "CFC" => CfcValidator.Check(previous, next, allowRemoval, declaration),
            _ => null,
        };
        if (result is null)
            return new GraphicalWriteCheck(next, null, [], [], [], 0);

        var warnings = new List<string>();
        var refused = result.Refused.ToList();
        warnings.AddRange(Capped(result.Warnings, "", "new warning(s)"));
        warnings.AddRange(Capped(result.Existing, "Already in the stored body: ", "rule violation(s) the stored body already has"));

        var removal = result.Removal;
        if (removal.Requested.Count > 0)
            warnings.AddRange(removal.Requested.Select(r => "Removed as requested: " + r));
        if (!removal.Blocked && removal.Count > 0)
            warnings.Add($"Removed as allowed (allowRemoval={removal.Count}): {string.Join(" | ", removal.Items)}");
        else if (removal.Count == 0 && allowRemoval is > 0)
            warnings.Add($"allowRemoval={allowRemoval} was given, but the edit removes nothing the guard counts.");

        string? refusal = null;
        if (refused.Count > 0)
            refusal = "The new body breaks rules that the stored body does not break: " +
                      string.Join(" | ", refused.Take(MaxListed).Select(v => v.Text)).TrimEnd('.') + (refused.Count > MaxListed ? $" (+{refused.Count - MaxListed} more)" : "") + "." +
                      (refused.Any(v => v.Rule == "input-flags")
                          ? " When an input is removed or added, remove or add its InputFlags entry too. A shorter InputFlags list makes the POU drop out of the compile and the export" +
                            (allowInputFlagMismatch ? ", so allowInputFlagMismatch no longer writes it." : ".")
                          : "");
        if (removal.Blocked)
            refusal = (refusal is null ? "" : refusal + " ") + removal.Message;

        return new GraphicalWriteCheck(result.Body, refusal, warnings, result.Repairs, [.. removal.Items, .. removal.Requested], removal.Count);
    }

    private static IEnumerable<string> Capped(IReadOnlyList<GraphicalViolation> violations, string prefix, string what)
    {
        foreach (var violation in violations.Take(MaxListed))
            yield return prefix + violation.Text;
        if (violations.Count > MaxListed)
            yield return $"(+{violations.Count - MaxListed} more {what})";
    }
}
