using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>Hand-made harvests for the analyzer and overlay tests: controls are added parent first, like the page script returns them.</summary>
internal sealed class LayoutBuilder
{
    public const string View = "TcHmi.Controls.System.TcHmiView";
    public const string Content = "TcHmi.Controls.System.TcHmiContent";
    public const string Container = "TcHmi.Controls.System.TcHmiContainer";
    public const string Region = "TcHmi.Controls.System.TcHmiRegion";
    public const string Host = "TcHmi.Controls.System.TcHmiUserControlHost";
    public const string Button = "TcHmi.Controls.Beckhoff.TcHmiButton";
    public const string Textblock = "TcHmi.Controls.Beckhoff.TcHmiTextblock";
    public const string Textbox = "TcHmi.Controls.Beckhoff.TcHmiTextbox";
    public const string Rectangle = "TcHmi.Controls.Beckhoff.TcHmiRectangle";
    public const string ImageType = "TcHmi.Controls.Beckhoff.TcHmiImage";

    private readonly List<HmiRenderedControl> _controls = [];

    public IReadOnlyList<HmiRenderedControl> Controls => _controls;

    public HmiViewport Viewport { get; set; } = new(1024, 768);

    /// <summary>A page root (a view by default) filling the viewport.</summary>
    public static LayoutBuilder WithRoot(string type = View, double width = 1024, double height = 768)
    {
        var builder = new LayoutBuilder();
        builder.Add("Root", type, 0, 0, width, height, parent: null, scrolls: type is View);
        return builder;
    }

    public HmiRenderedControl Add(
        string id, string type, double x, double y, double w, double h,
        string? parent = "Root", bool visible = true, bool scrolls = false,
        HmiRect? visibleRect = null, string? clippedBy = null, int? zIndex = null, HmiRenderedText? text = null)
    {
        var p = parent is null ? null : _controls.Single(c => c.Id == parent);
        var clipper = clippedBy is null ? null : _controls.Single(c => c.Id == clippedBy);
        var control = new HmiRenderedControl(
            _controls.Count, id, type, p is null ? 0 : p.Depth + 1, p?.Index, p?.Id, new HmiRect(x, y, w, h),
            visible, visible ? null : "visibility", visibleRect is not null, visibleRect, clipper?.Index, clipper?.Id,
            scrolls, p is null ? null : p.Scrolls ? p.Index : p.ScrollParentIndex, zIndex, 12, text);
        _controls.Add(control);
        return control;
    }

    public IReadOnlyList<HmiLayoutFinding> Analyze(HmiLayoutOptions? options = null) =>
        HmiLayoutAnalyzer.Analyze(_controls, Viewport, options);

    public static HmiRenderedText Text(string value, double needW, double haveW, double needH = 14, double haveH = 20) =>
        new(value, needW, needH, haveW, haveH, Math.Max(0, needW - haveW), Math.Max(0, needH - haveH));
}
