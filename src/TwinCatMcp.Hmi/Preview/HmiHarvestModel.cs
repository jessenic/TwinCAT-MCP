namespace TwinCatMcp.Hmi.Preview;

/// <summary>A rectangle in CSS pixels, relative to the top-left corner of the browser viewport.</summary>
public readonly record struct HmiRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>The overlapping part of both rectangles; empty (zero width or height) when they do not overlap.</summary>
    public HmiRect Intersect(HmiRect other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>True when <paramref name="inner"/> lies inside this rectangle, allowing <paramref name="tolerance"/> px on each side.</summary>
    public bool Contains(HmiRect inner, double tolerance = 0) =>
        inner.X >= X - tolerance && inner.Y >= Y - tolerance && inner.Right <= Right + tolerance && inner.Bottom <= Bottom + tolerance;

    /// <summary>(x, y, width, height) rounded to whole CSS pixels, the shape the tools report.</summary>
    public int[] ToArray() => [(int)Math.Round(X), (int)Math.Round(Y), (int)Math.Round(Width), (int)Math.Round(Height)];

    public override string ToString() => $"{X:0.#},{Y:0.#} {Width:0.#}x{Height:0.#}";
}

/// <summary>
/// The text a control renders and how much room it has, read from the inner element TcHmi draws the text into
/// (see <see cref="HmiHarvest"/> for which element that is per control type).
/// </summary>
/// <param name="Value">Visible text, whitespace collapsed, capped at 200 characters; for inputs the current value.</param>
/// <param name="ScrollWidth">Width the text needs (the text element's scrollWidth).</param>
/// <param name="ScrollHeight">Height the text needs (scrollHeight).</param>
/// <param name="AvailableWidth">Width the text may use: the text element's client width, cut at the control's inner box.</param>
/// <param name="AvailableHeight">Height the text may use, likewise.</param>
/// <param name="OverflowX">Pixels of text past the available width (0 when it fits).</param>
/// <param name="OverflowY">Pixels of text past the available height (0 when it fits).</param>
public sealed record HmiRenderedText(
    string Value,
    double ScrollWidth,
    double ScrollHeight,
    double AvailableWidth,
    double AvailableHeight,
    double OverflowX,
    double OverflowY);

/// <summary>
/// One element with <c>data-tchmi-type</c> in a rendered page, as <see cref="HmiHarvest.Script"/> reads it.
/// Controls come in document order, so a parent always precedes its children.
/// </summary>
/// <param name="Index">Position in the harvest; the stable key (ids can be missing or repeated, e.g. inside user controls).</param>
/// <param name="ParentIndex">Nearest ancestor control, or null for the root.</param>
/// <param name="Bounds">Border box from getBoundingClientRect.</param>
/// <param name="Visible">False when the control or an ancestor has display none or opacity 0, or the control's computed visibility is not visible. Zero size does not make a control invisible here; that is <see cref="HmiLayoutAnalyzer"/>'s ZERO_SIZE.</param>
/// <param name="HiddenBy">Why the control is not visible: display, opacity or visibility.</param>
/// <param name="Clipped">An ancestor with overflow hidden or clip cuts part of the control off.</param>
/// <param name="VisibleBounds">The part of <see cref="Bounds"/> left after that clipping (empty when fully cut off), or null when not clipped.</param>
/// <param name="ClippedByIndex">The control that owns the clipping element.</param>
/// <param name="Scrolls">The control element has overflow auto or scroll (a region, a view): children past its edges can be scrolled to.</param>
/// <param name="ScrollParentIndex">Nearest ancestor control that scrolls.</param>
public sealed record HmiRenderedControl(
    int Index,
    string? Id,
    string Type,
    int Depth,
    int? ParentIndex,
    string? ParentId,
    HmiRect Bounds,
    bool Visible,
    string? HiddenBy,
    bool Clipped,
    HmiRect? VisibleBounds,
    int? ClippedByIndex,
    string? ClippedById,
    bool Scrolls,
    int? ScrollParentIndex,
    int? ZIndex,
    double? FontSize,
    HmiRenderedText? Text)
{
    /// <summary>The id, or <c>#index</c> for a control without one, so findings and overlay items always name something.</summary>
    public string DisplayId => string.IsNullOrEmpty(Id) ? "#" + Index : Id;

    /// <summary>Type without its namespace (TcHmiButton).</summary>
    public string ShortType => Type[(Type.LastIndexOf('.') + 1)..];
}

/// <summary>Page-level numbers from the harvest: the viewport the page was laid out in and the document's scroll size.</summary>
/// <param name="Width">Layout viewport width in CSS px (documentElement.clientWidth, scroll bars excluded).</param>
/// <param name="Height">Layout viewport height in CSS px.</param>
/// <param name="DevicePixelRatio">Screenshot pixels per CSS pixel.</param>
/// <param name="ScrollWidth">Width of the scrollable document; larger than <see cref="Width"/> when the page scrolls sideways.</param>
/// <param name="ScrollHeight">Height of the scrollable document.</param>
/// <param name="ScrollX">Horizontal scroll position when harvested (control rects are relative to the viewport, not the document).</param>
/// <param name="ScrollY">Vertical scroll position.</param>
public sealed record HmiViewport(
    double Width,
    double Height,
    double DevicePixelRatio = 1,
    double ScrollWidth = 0,
    double ScrollHeight = 0,
    double ScrollX = 0,
    double ScrollY = 0)
{
    public HmiRect Rect => new(0, 0, Width, Height);
}

/// <summary>Everything one harvest returns.</summary>
/// <param name="ElementCount">Elements with data-tchmi-type in the page (may exceed <see cref="Controls"/> when <see cref="Truncated"/>).</param>
/// <param name="DurationMs">Time the script took in the page.</param>
public sealed record HmiHarvestPage(
    HmiViewport Viewport,
    IReadOnlyList<HmiRenderedControl> Controls,
    int ElementCount,
    bool Truncated,
    double DurationMs);
