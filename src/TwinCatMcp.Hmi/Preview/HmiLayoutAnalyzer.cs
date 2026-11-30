using System.Globalization;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>Thresholds of <see cref="HmiLayoutAnalyzer"/>, in CSS pixels unless noted.</summary>
/// <param name="TextTolerance">Text may overflow by this much before it is reported (sub-pixel rounding, glyph overhang).</param>
/// <param name="EdgeTolerance">A control may stick out of its parent or the viewport by this much (borders, shadows, rounding).</param>
/// <param name="OverlapMinPixels">Two siblings must overlap at least this much in both directions to count.</param>
/// <param name="OverlapMinFraction">…and by at least this share of the smaller control's area (0–1).</param>
/// <param name="StackTolerance">Siblings whose edges are all within this distance count as stacked at the same place.</param>
/// <param name="MinTouchTarget">Smallest width and height of an operable control (buttons, inputs, check boxes…).</param>
/// <param name="MaxFindingsPerCode">Cap per code, so one systematic problem does not bury the rest; the analyzer adds a note when it cuts.</param>
public sealed record HmiLayoutOptions(
    double TextTolerance = 2,
    double EdgeTolerance = 2,
    double OverlapMinPixels = 4,
    double OverlapMinFraction = 0.1,
    double StackTolerance = 4,
    double MinTouchTarget = 32,
    int MaxFindingsPerCode = 50)
{
    public static HmiLayoutOptions Default { get; } = new();
}

/// <summary>One layout finding on a rendered page.</summary>
/// <param name="Code">TEXT_OVERFLOW, OVERLAP, OUTSIDE_PARENT, OUTSIDE_VIEWPORT, ZERO_SIZE, SMALL_TOUCH_TARGET, HIDDEN_BY_CLIP or FINDINGS_CAPPED.</param>
/// <param name="ControlIds">The control (and for OVERLAP the sibling it overlaps), as <see cref="HmiRenderedControl.DisplayId"/>.</param>
/// <param name="ControlIndexes">The same controls by harvest index, which stays unique where ids repeat.</param>
/// <param name="Bounds">Where the problem is: the control, or for OVERLAP the overlapping area.</param>
public sealed record HmiLayoutFinding(
    string Code,
    HmiIssueSeverity Severity,
    IReadOnlyList<string> ControlIds,
    IReadOnlyList<int> ControlIndexes,
    string Message,
    HmiRect Bounds)
{
    public string? ControlId => ControlIds.Count > 0 ? ControlIds[0] : null;
}

/// <summary>
/// Layout checks over a harvested page (<see cref="HmiHarvest"/>): what an operator would see as cut-off text,
/// controls on top of each other, controls past their container or the screen, and buttons too small to hit.
/// <para>
/// Only visible controls are checked (see <see cref="HmiRenderedControl.Visible"/>): pages commonly stack
/// alternatives at one place and switch them with visibility, which is not an overlap.
/// </para>
/// <para>
/// Noise rules, from how TcHmi pages are built (a real 14.x project's pages were the reference):
/// <list type="bullet">
/// <item>OVERLAP is between siblings only (same parent control); a parent always covers its children. A sibling
/// that lies wholly inside another is a deliberate layer (a label on a rectangle, an image on a panel) and is not
/// reported, unless both have the same place and size: two controls stacked exactly is a copy-paste duplicate or a
/// visibility toggle that forgot to hide one, and the one below can't be seen or pressed.</item>
/// <item>OUTSIDE_PARENT skips parents that scroll (a region, a view): content past their edge is reached by
/// scrolling. A control cut off by an ancestor other than its parent is HIDDEN_BY_CLIP instead, and descendants
/// of a control already reported are not reported again for the same clip.</item>
/// <item>OUTSIDE_VIEWPORT is reported for the outermost control only, and not inside a scrolling ancestor other than
/// the view (the view is sized to the browser, so a view that has to scroll means the page does not fit).</item>
/// <item>TEXT_OVERFLOW trusts the text element's own measurements; a text that fits does not get reported because
/// its control is cut off (that is HIDDEN_BY_CLIP or OUTSIDE_PARENT).</item>
/// </list>
/// </para>
/// </summary>
public static class HmiLayoutAnalyzer
{
    public const string TextOverflow = "TEXT_OVERFLOW";
    public const string Overlap = "OVERLAP";
    public const string OutsideParent = "OUTSIDE_PARENT";
    public const string OutsideViewport = "OUTSIDE_VIEWPORT";
    public const string ZeroSize = "ZERO_SIZE";
    public const string SmallTouchTarget = "SMALL_TOUCH_TARGET";
    public const string HiddenByClip = "HIDDEN_BY_CLIP";
    public const string FindingsCapped = "FINDINGS_CAPPED";

    /// <summary>Every code <see cref="Analyze"/> can return, in report order.</summary>
    public static IReadOnlyList<string> Codes => CodeOrder;

    private static readonly string[] CodeOrder =
        [TextOverflow, Overlap, OutsideParent, OutsideViewport, ZeroSize, SmallTouchTarget, HiddenByClip];

    // Controls an operator presses or types into (short type names). Toggle switches and radio buttons reuse the
    // checkbox template; the inputs all open a keyboard or a picker on touch.
    private static readonly HashSet<string> TouchTypes = new(StringComparer.Ordinal)
    {
        "TcHmiButton", "TcHmiToggleButton", "TcHmiCheckbox", "TcHmiToggleSwitch", "TcHmiRadioButton",
        "TcHmiCombobox", "TcHmiTextbox", "TcHmiInput", "TcHmiNumericInput", "TcHmiPasswordInput",
        "TcHmiSpinboxInput", "TcHmiDateTimeInput", "TcHmiLocalizationSelect", "TcHmiThemeSelect",
    };

    private const string ViewType = "TcHmi.Controls.System.TcHmiView";

    public static IReadOnlyList<HmiLayoutFinding> Analyze(
        IReadOnlyList<HmiRenderedControl> controls, HmiViewport viewport, HmiLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(viewport);
        options ??= HmiLayoutOptions.Default;

        var byIndex = new Dictionary<int, HmiRenderedControl>(controls.Count);
        foreach (var c in controls)
            byIndex.TryAdd(c.Index, c);
        // The script returns controls in document order, so a parent always has a lower index. Holding every link to
        // that makes the ancestor walks below finite even for a hand-made or corrupted harvest that names a control
        // as its own ancestor.
        HmiRenderedControl? Parent(HmiRenderedControl c) =>
            c.ParentIndex is { } p && p < c.Index && byIndex.TryGetValue(p, out var x) ? x : null;

        var findings = new List<HmiLayoutFinding>();
        var reportedClip = new Dictionary<int, int?>();   // control index -> clipping control it was reported for
        var reportedViewport = new HashSet<int>();
        var tol = options.EdgeTolerance;

        foreach (var c in controls)
        {
            if (!c.Visible)
                continue;
            var b = c.Bounds;

            if (b.Width <= 0 || b.Height <= 0)
            {
                findings.Add(Finding(ZeroSize, HmiIssueSeverity.Info, c, b,
                    $"{Name(c)} is visible but {Px(b.Width)}x{Px(b.Height)} px, so nothing of it shows. Give it a size, or hide it when it is not used."));
                continue;
            }

            if (c.Text is { Value.Length: > 0 } text
                && (text.OverflowX > options.TextTolerance || text.OverflowY > options.TextTolerance))
            {
                var parts = new List<string>();
                if (text.OverflowX > options.TextTolerance)
                    parts.Add($"needs {Px(text.ScrollWidth)} px of width but has {Px(text.AvailableWidth)}");
                if (text.OverflowY > options.TextTolerance)
                    parts.Add($"needs {Px(text.ScrollHeight)} px of height but has {Px(text.AvailableHeight)}");
                findings.Add(Finding(TextOverflow, HmiIssueSeverity.Warning, c, b,
                    $"Text \"{Shorten(text.Value)}\" of {Name(c)} {string.Join(" and ", parts)}{FontNote(c)}; it is cut off. Widen the control, shorten the text or use a smaller font."));
            }

            if (TouchTypes.Contains(c.ShortType)
                && (b.Width < options.MinTouchTarget - 0.5 || b.Height < options.MinTouchTarget - 0.5))
            {
                findings.Add(Finding(SmallTouchTarget, HmiIssueSeverity.Info, c, b,
                    $"{Name(c)} is {Px(b.Width)}x{Px(b.Height)} px; operable controls should be at least {Px(options.MinTouchTarget)}x{Px(options.MinTouchTarget)} px to hit reliably on a touch panel."));
            }

            // Clipping by an ancestor: one finding per clip, at the outermost control it cuts.
            var parent = Parent(c);
            // A scroll container (a region, whose template element clips) only hides what can be scrolled to.
            var clipper = c.ClippedByIndex is { } ci && byIndex.TryGetValue(ci, out var x) ? x : null;
            var clipped = c.Clipped && c.VisibleBounds is not null && clipper is not { Scrolls: true };
            var fullyClipped = clipped && c.VisibleBounds is { IsEmpty: true };
            var outsideParent = parent is not null && !parent.Scrolls && !parent.Bounds.IsEmpty
                && !parent.Bounds.Contains(b, tol) && !fullyClipped;
            if (outsideParent)
            {
                var cut = clipped ? " and the part outside is cut off" : "";
                findings.Add(Finding(OutsideParent, HmiIssueSeverity.Warning, c, b,
                    $"{Name(c)} ({Box(b)}) sticks out of its parent {Name(parent!)} ({Box(parent!.Bounds)}) by {Px(Excess(parent!.Bounds, b))} px{cut}."));
                reportedClip[c.Index] = c.ClippedByIndex;
            }
            else if (clipped && c.VisibleBounds is { } visible && Lost(b, visible) > tol
                     && !AncestorReported(c, reportedClip, Parent))
            {
                var by = clipper is not null ? Name(clipper) : "an ancestor";
                var how = visible.IsEmpty
                    ? "is entirely cut off"
                    : $"shows only {Px(visible.Width)}x{Px(visible.Height)} of its {Px(b.Width)}x{Px(b.Height)} px";
                findings.Add(Finding(HiddenByClip, HmiIssueSeverity.Warning, c, b,
                    $"{Name(c)} {how}: {by} hides what lies outside it (overflow hidden)."));
                reportedClip[c.Index] = c.ClippedByIndex;
            }

            // Past the browser viewport, unless a scrolling ancestor (other than the view) makes it reachable.
            if (!InScrollingAncestor(c, byIndex) && !AnyAncestor(c, reportedViewport, Parent))
            {
                var shown = clipped ? c.VisibleBounds!.Value : b;
                if (!shown.IsEmpty && !viewport.Rect.Contains(shown, tol) && viewport.Width > 0 && viewport.Height > 0)
                {
                    // A content or user control rendered on its own is usually shown in a scrolling region of the
                    // real view, so its root being taller than the browser is a note, not a defect.
                    var partialRoot = c.ParentIndex is null && c.Type != ViewType;
                    findings.Add(Finding(OutsideViewport, partialRoot ? HmiIssueSeverity.Info : HmiIssueSeverity.Warning, c, b,
                        $"{Name(c)} ({Box(b)}) reaches past the {Px(viewport.Width)}x{Px(viewport.Height)} px viewport by {Px(Excess(viewport.Rect, shown))} px"
                        + (partialRoot ? "; fine if the region that shows it scrolls." : ".")));
                    reportedViewport.Add(c.Index);
                }
            }
        }

        var overlapsNotBuilt = AddOverlaps(controls, byIndex, findings, options);
        return Cap(GroupTouchTargets(findings, byIndex), options.MaxFindingsPerCode, overlapsNotBuilt);
    }

    // Returns how many overlaps past the cap were only counted: a page whose layout collapsed (hundreds of siblings
    // at one place) has pairwise overlaps in the millions, and building a message for each just to drop it took
    // seconds and hundreds of megabytes.
    private static long AddOverlaps(IReadOnlyList<HmiRenderedControl> controls, Dictionary<int, HmiRenderedControl> byIndex, List<HmiLayoutFinding> findings, HmiLayoutOptions options)
    {
        var limit = options.MaxFindingsPerCode > 0 ? options.MaxFindingsPerCode : long.MaxValue;
        long built = 0, counted = 0;
        var siblings = controls
            .Where(c => c.Visible && !c.Bounds.IsEmpty && c.ParentIndex is not null)
            .GroupBy(c => c.ParentIndex!.Value);
        foreach (var group in siblings)
        {
            // Compare the parts inside the parent: what sticks out is OUTSIDE_PARENT's business, and a sibling that
            // sticks out of a full-size background panel is not "partly covered" by it.
            var parent = byIndex.TryGetValue(group.Key, out var p) && !p.Bounds.IsEmpty && !p.Scrolls ? p.Bounds : (HmiRect?)null;
            var list = group.Select(c => (Control: c, Box: parent is { } pb ? c.Bounds.Intersect(pb) : c.Bounds)).Where(x => !x.Box.IsEmpty).ToList();
            for (var i = 0; i < list.Count; i++)
            {
                for (var j = i + 1; j < list.Count; j++)
                {
                    var (a, boxA) = list[i];
                    var (b, boxB) = list[j];
                    var overlap = boxA.Intersect(boxB);
                    if (overlap.Width < options.OverlapMinPixels || overlap.Height < options.OverlapMinPixels)
                        continue;
                    var smaller = Math.Min(boxA.Area, boxB.Area);
                    if (overlap.Area < smaller * options.OverlapMinFraction)
                        continue;

                    var stacked = Same(boxA, boxB, options.StackTolerance);
                    if (!stacked && (boxA.Contains(boxB, 1) || boxB.Contains(boxA, 1)))
                        continue;
                    if (built >= limit)
                    {
                        counted++;
                        continue;
                    }
                    built++;

                    // The later sibling paints on top unless z-index says otherwise.
                    var (top, below) = (a.ZIndex ?? 0) > (b.ZIndex ?? 0) ? (a, b) : (b, a);
                    var message = stacked
                        ? $"{Name(a)} and {Name(b)} are stacked at the same place ({Box(a.Bounds)}); {Name(below)} is hidden under {Name(top)} and can't be seen or pressed. Remove the duplicate or hide one of them."
                        : $"{Name(a)} and {Name(b)} overlap by {Px(overlap.Width)}x{Px(overlap.Height)} px ({Percent(overlap.Area / smaller)} of the smaller); {Name(top)} covers part of {Name(below)}.";
                    findings.Add(new HmiLayoutFinding(Overlap, HmiIssueSeverity.Warning,
                        [a.DisplayId, b.DisplayId], [a.Index, b.Index], message, overlap));
                }
            }
        }
        return counted;
    }

    // Small touch targets are a sizing convention more than a mistake: 52 copies of a 90x30 text box in one user
    // control are one decision. Four or more of the same type and size become one finding naming them all.
    private static List<HmiLayoutFinding> GroupTouchTargets(List<HmiLayoutFinding> findings, Dictionary<int, HmiRenderedControl> byIndex)
    {
        var result = new List<HmiLayoutFinding>(findings.Count);
        var groups = findings.Where(f => f.Code == SmallTouchTarget)
            .GroupBy(f => (byIndex[f.ControlIndexes[0]].ShortType, Math.Round(f.Bounds.Width), Math.Round(f.Bounds.Height)))
            .Where(g => g.Count() >= 4)
            .ToDictionary(g => g.First(), g => g.ToList());
        var grouped = groups.Values.SelectMany(g => g).ToHashSet();
        foreach (var f in findings)
        {
            if (groups.TryGetValue(f, out var group))
            {
                var names = string.Join(", ", group.Take(3).Select(g => g.ControlIds[0])) + (group.Count > 3 ? ", …" : "");
                result.Add(f with
                {
                    ControlIds = [.. group.SelectMany(g => g.ControlIds)],
                    ControlIndexes = [.. group.SelectMany(g => g.ControlIndexes)],
                    Message = $"{group.Count} {byIndex[f.ControlIndexes[0]].ShortType} controls of {Px(f.Bounds.Width)}x{Px(f.Bounds.Height)} px ({names}) are smaller than the touch target size; " + f.Message[(f.Message.IndexOf(" px; ", StringComparison.Ordinal) + 5)..],
                });
            }
            else if (!grouped.Contains(f))
                result.Add(f);
        }
        return result;
    }

    private static List<HmiLayoutFinding> Cap(List<HmiLayoutFinding> findings, int max, long overlapsNotBuilt)
    {
        if (max <= 0)
            return findings;
        var result = new List<HmiLayoutFinding>(findings.Count);
        foreach (var group in findings.GroupBy(f => f.Code).OrderBy(g => Order(g.Key)))
        {
            result.AddRange(group.Take(max));
            var dropped = group.Count() - max + (group.Key == Overlap ? overlapsNotBuilt : 0);
            if (dropped > 0)
                result.Add(new HmiLayoutFinding(FindingsCapped, HmiIssueSeverity.Info, [], [],
                    $"{dropped} more {group.Key} findings not listed (limit {max} per code).", default));
        }
        return result;
    }

    private static int Order(string code)
    {
        var i = Array.IndexOf(CodeOrder, code);
        return i < 0 ? int.MaxValue : i;
    }

    private static bool InScrollingAncestor(HmiRenderedControl c, Dictionary<int, HmiRenderedControl> byIndex)
    {
        // Each step must go to a lower index (document order), so a corrupted chain cannot loop.
        var below = c.Index;
        for (var p = c.ScrollParentIndex; p is { } i && i < below && byIndex.TryGetValue(i, out var s); p = s.ScrollParentIndex)
        {
            if (s.Type != ViewType)
                return true;
            below = i;
        }
        return false;
    }

    private static bool AnyAncestor(HmiRenderedControl c, HashSet<int> set, Func<HmiRenderedControl, HmiRenderedControl?> parent)
    {
        for (var p = parent(c); p is not null; p = parent(p))
        {
            if (set.Contains(p.Index))
                return true;
        }
        return false;
    }

    // An ancestor was already reported for this clip (same clipping control), so this control is part of that one.
    private static bool AncestorReported(HmiRenderedControl c, Dictionary<int, int?> reported, Func<HmiRenderedControl, HmiRenderedControl?> parent)
    {
        for (var p = parent(c); p is not null; p = parent(p))
        {
            if (reported.ContainsKey(p.Index))
                return true;
        }
        return false;
    }

    private static bool Same(HmiRect a, HmiRect b, double tolerance) =>
        Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance
        && Math.Abs(a.Right - b.Right) <= tolerance && Math.Abs(a.Bottom - b.Bottom) <= tolerance;

    // Largest distance any edge of inner lies outside outer.
    private static double Excess(HmiRect outer, HmiRect inner) =>
        Math.Max(Math.Max(outer.X - inner.X, outer.Y - inner.Y), Math.Max(inner.Right - outer.Right, inner.Bottom - outer.Bottom));

    // Largest amount cut off on any side.
    private static double Lost(HmiRect full, HmiRect visible) =>
        visible.IsEmpty ? Math.Max(full.Width, full.Height) : Excess(visible, full);

    private static HmiLayoutFinding Finding(string code, HmiIssueSeverity severity, HmiRenderedControl c, HmiRect bounds, string message) =>
        new(code, severity, [c.DisplayId], [c.Index], message, bounds);

    private static string Name(HmiRenderedControl c) => $"{c.DisplayId} ({c.ShortType})";

    private static string FontNote(HmiRenderedControl c) => c.FontSize is { } f ? $" at {Px(f)} px font" : "";

    private static string Box(HmiRect r) => $"{Px(r.X)},{Px(r.Y)} {Px(r.Width)}x{Px(r.Height)}";

    private static string Px(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);

    private static string Percent(double v) => Math.Round(v * 100).ToString("0", CultureInfo.InvariantCulture) + " %";

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..39] + "…";
}
