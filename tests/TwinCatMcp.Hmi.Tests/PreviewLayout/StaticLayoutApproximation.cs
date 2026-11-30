using System.Globalization;
using System.Text.Json;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>
/// Builds an approximate harvest from page markup, without a browser: positions and sizes (px, %, right/bottom
/// anchors), TcHmiGrid cells from the column and row options, user controls expanded into their hosts, region
/// target contents expanded, overflow-hidden clipping of the framework containers, and an estimated text width
/// (0.55 em per character) for static texts of buttons, textblocks and check boxes.
/// <para>
/// It exists to calibrate <see cref="HmiLayoutAnalyzer"/> on real pages before a live server may be used, and to
/// make geometry-only fixtures. It is not the renderer: controls whose visibility is bound to a symbol are left out
/// (their state is decided by the PLC), and bound texts have no measurements.
/// </para>
/// </summary>
internal sealed class StaticLayoutApproximation
{
    private readonly string _hmiRoot;
    private readonly List<HmiRenderedControl> _controls = [];
    private readonly HashSet<string> _expanding = new(StringComparer.OrdinalIgnoreCase);

    public int BoundVisibility { get; private set; }

    public int UnknownSize { get; private set; }

    private StaticLayoutApproximation(string hmiRoot) => _hmiRoot = hmiRoot;

    public static (HmiHarvestPage Page, int BoundVisibility, int UnknownSize) Build(string hmiRoot, string pagePath, double viewportWidth, double viewportHeight)
    {
        var builder = new StaticLayoutApproximation(hmiRoot);
        var doc = HmiMarkupDocument.Load(Path.Combine(hmiRoot, pagePath));
        var screen = new HmiRect(0, 0, viewportWidth, viewportHeight);
        foreach (var root in doc.TopLevel.Where(n => n.IsControl))
            builder.Place(root, screen, parent: null, idPrefix: "", clip: null, hidden: false, scrollParent: null);
        var page = new HmiHarvestPage(new HmiViewport(viewportWidth, viewportHeight, 1, viewportWidth, viewportHeight),
            builder._controls, builder._controls.Count, false, 0);
        return (page, builder.BoundVisibility, builder.UnknownSize);
    }

    private void Place(HmiControlNode node, HmiRect container, HmiRenderedControl? parent, string idPrefix, HmiRect? clip, bool hidden, int? scrollParent)
    {
        var type = node.Type!;
        var shortType = type[(type.LastIndexOf('.') + 1)..];
        var userControl = shortType == "TcHmiUserControlHost" ? LoadUserControl(node) : null;

        var width = Size(node, "width", container.Width, node.WidthMode) ?? userControl?.Root.Width?.Value;
        var height = Size(node, "height", container.Height, node.HeightMode) ?? userControl?.Root.Height?.Value;
        var boundSize = node.Width is { Value: null } || node.Height is { Value: null };
        if (width is null && node.Width is null && Length(node.Left, container.Width) is { } l && Length(node.Right, container.Width) is { } r)
            width = container.Width - l - r;
        if (height is null && node.Height is null && Length(node.Top, container.Height) is { } t && Length(node.Bottom, container.Height) is { } b)
            height = container.Height - t - b;
        if (node.WidthMode == "Content" || node.HeightMode == "Content")
        {
            // Sized by children: measure them against a provisional box first.
            var (cw, ch) = ContentExtent(userControl?.Root ?? node, container, width, height);
            if (node.WidthMode == "Content") width = Math.Max(cw, Size(node, "min-width", container.Width, null) ?? 0);
            if (node.HeightMode == "Content") height = Math.Max(ch, Size(node, "min-height", container.Height, null) ?? 0);
        }
        if (width is null || height is null || boundSize)
            UnknownSize++;
        var w = width ?? 0;
        var h = height ?? 0;
        var x = Length(node.Left, container.Width) ?? (Length(node.Right, container.Width) is { } right ? container.Width - right - w : 0);
        var y = Length(node.Top, container.Height) ?? (Length(node.Bottom, container.Height) is { } bottom ? container.Height - bottom - h : 0);
        var bounds = new HmiRect(container.X + x, container.Y + y, w, h);

        var visibility = node.GetValue("visibility");
        var bound = visibility is not null && visibility.Contains('%');
        if (bound)
            BoundVisibility++;
        var isHidden = hidden || bound || visibility is "Hidden" or "Collapsed" || width is null || height is null || boundSize;

        HmiRect? visible = null;
        if (clip is { } c && !c.Contains(bounds, 0.01))
            visible = c.Intersect(bounds);

        var index = _controls.Count;
        var id = node.Id is { } nodeId ? idPrefix + nodeId : null;
        var scrolls = shortType is "TcHmiRegion" or "TcHmiView";
        var control = new HmiRenderedControl(
            index, id, type, parent is null ? 0 : parent.Depth + 1, parent?.Index, parent?.Id, bounds,
            !isHidden, isHidden ? (bound ? "bound" : "visibility") : null,
            visible is not null, visible, visible is null ? null : ClipOwner(bounds, clip), null,
            scrolls, scrollParent,
            int.TryParse(node.GetValue("zindex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var z) ? z : null,
            FontSize(node), Text(node, shortType, w, h));
        if (control.ClippedByIndex is { } ci)
            control = control with { ClippedById = _controls[ci].Id };
        _controls.Add(control);

        // Framework containers clip their children (overflow hidden); regions and views scroll instead.
        var childClip = scrolls || shortType == "TcHmiContainer" ? clip : clip is { } pc ? pc.Intersect(bounds) : bounds;
        _clipOwners.Add((childClip, index));
        var childScroll = scrolls ? index : scrollParent;

        if (userControl is not null)
        {
            var prefix = (id ?? "uc") + ".";
            Place(userControl.Root, bounds with { X = bounds.X, Y = bounds.Y }, control, prefix, childClip, isHidden, childScroll, asRootOf: bounds);
            _expanding.Remove(node.GetValue("target-user-control")!);
            return;
        }

        if (shortType == "TcHmiGrid")
        {
            PlaceGrid(node, bounds, control, idPrefix, childClip, isHidden, childScroll);
            return;
        }

        foreach (var child in node.Children.Where(n => n.IsControl))
            Place(child, bounds, control, idPrefix, childClip, isHidden, childScroll);

        if (shortType == "TcHmiRegion" && node.GetValue("target-content") is { } target && !target.Contains('%')
            && File.Exists(Path.Combine(_hmiRoot, target)) && _expanding.Add(target))
        {
            var content = HmiMarkupDocument.Load(Path.Combine(_hmiRoot, target));
            foreach (var root in content.TopLevel.Where(n => n.IsControl))
                Place(root, bounds, control, idPrefix, childClip, isHidden, childScroll);
            _expanding.Remove(target);
        }
    }

    // The user control's root fills its host.
    private void Place(HmiControlNode root, HmiRect host, HmiRenderedControl parent, string prefix, HmiRect? clip, bool hidden, int? scrollParent, HmiRect asRootOf)
    {
        var index = _controls.Count;
        var control = new HmiRenderedControl(index, prefix + (root.Id ?? "root"), root.Type!, parent.Depth + 1, parent.Index, parent.Id,
            asRootOf, !hidden, hidden ? "visibility" : null, false, null, null, null, false, scrollParent, null, null, null);
        _controls.Add(control);
        var childClip = clip is { } c ? c.Intersect(host) : host;
        _clipOwners.Add((childClip, index));
        foreach (var child in root.Children.Where(n => n.IsControl))
            Place(child, host, control, prefix, childClip, hidden, scrollParent);
    }

    private readonly List<(HmiRect? Clip, int Owner)> _clipOwners = [];

    private int? ClipOwner(HmiRect bounds, HmiRect? clip)
    {
        // The innermost control whose clip box equals the one applied.
        for (var i = _clipOwners.Count - 1; i >= 0; i--)
        {
            if (_clipOwners[i].Clip == clip)
                return _clipOwners[i].Owner;
        }
        return null;
    }

    private void PlaceGrid(HmiControlNode grid, HmiRect bounds, HmiRenderedControl control, string prefix, HmiRect? clip, bool hidden, int? scrollParent)
    {
        var children = grid.Children.Where(n => n.IsControl).ToList();
        var columns = Tracks(grid.GetValue("column-options"), "width", bounds.Width,
            i => children.Where(c => (c.GridColumn ?? 0) == i).Select(c => Measure(c, bounds, control, horizontal: true)).DefaultIfEmpty(0).Max());
        var rows = Tracks(grid.GetValue("row-options"), "height", bounds.Height,
            i => children.Where(c => (c.GridRow ?? 0) == i).Select(c => Measure(c, bounds, control, horizontal: false)).DefaultIfEmpty(0).Max());
        foreach (var child in children)
        {
            var col = Math.Min(child.GridColumn ?? 0, columns.Count - 1);
            var row = Math.Min(child.GridRow ?? 0, rows.Count - 1);
            var cell = new HmiRect(bounds.X + columns.Take(col).Sum(), bounds.Y + rows.Take(row).Sum(), columns[col], rows[row]);
            Place(child, cell, control, prefix, clip, hidden, scrollParent);
        }
    }

    // Lays a grid child out at the grid's origin to learn its far edge, then forgets it.
    private double Measure(HmiControlNode child, HmiRect grid, HmiRenderedControl gridControl, bool horizontal)
    {
        var (count, clips, bound, unknown) = (_controls.Count, _clipOwners.Count, BoundVisibility, UnknownSize);
        Place(child, grid with { Width = horizontal ? 0 : grid.Width, Height = horizontal ? grid.Height : 0 }, gridControl, "", null, false, null);
        var placed = _controls[count].Bounds;
        _controls.RemoveRange(count, _controls.Count - count);
        _clipOwners.RemoveRange(clips, _clipOwners.Count - clips);
        (BoundVisibility, UnknownSize) = (bound, unknown);
        return horizontal ? placed.Right - grid.X : placed.Bottom - grid.Y;
    }

    // Track sizes: px values as given, "Content" tracks from their children, factors share what is left.
    private static List<double> Tracks(string? optionsJson, string key, double total, Func<int, double> contentSize)
    {
        var tracks = new List<(double Value, string Unit, string Mode)>();
        if (!string.IsNullOrWhiteSpace(optionsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(optionsJson);
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    var value = t.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 1;
                    var unit = t.TryGetProperty(key + "Unit", out var u) ? u.GetString() ?? "px" : "px";
                    var mode = t.TryGetProperty(key + "Mode", out var m) ? m.GetString() ?? "Value" : "Value";
                    tracks.Add((value, unit, mode));
                }
            }
            catch (JsonException)
            {
            }
        }
        if (tracks.Count == 0)
            return [total];

        var sizes = new double[tracks.Count];
        double fixedSum = 0, factors = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            var (value, unit, mode) = tracks[i];
            if (mode == "Content")
                sizes[i] = contentSize(i);
            else if (unit == "factor")
            {
                factors += value;
                continue;
            }
            else
                sizes[i] = unit == "%" ? total * value / 100 : value;
            fixedSum += sizes[i];
        }
        var left = Math.Max(0, total - fixedSum);
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].Unit == "factor" && tracks[i].Mode != "Content")
                sizes[i] = factors > 0 ? left * tracks[i].Value / factors : 0;
        }
        return [.. sizes];
    }

    private static double Extent(HmiControlNode c, bool horizontal)
    {
        var pos = (horizontal ? c.Left : c.Top) is { IsPixels: true, Value: { } p } ? p : 0;
        var size = (horizontal ? c.Width : c.Height) is { IsPixels: true, Value: { } s } ? s : 0;
        return pos + size;
    }

    private (double Width, double Height) ContentExtent(HmiControlNode node, HmiRect container, double? width, double? height)
    {
        double w = 0, h = 0;
        foreach (var child in node.Children.Where(n => n.IsControl))
        {
            w = Math.Max(w, Extent(child, horizontal: true));
            h = Math.Max(h, Extent(child, horizontal: false));
        }
        return (width ?? Math.Max(w, 0), height ?? Math.Max(h, 0));
    }

    private static double? Size(HmiControlNode node, string name, double containerSize, string? mode)
    {
        if (mode is "Parent")
            return containerSize;
        if (mode is "Content")
            return null;
        return Length(node.GetLength(name), containerSize);
    }

    private static double? Length(HmiLength? length, double containerSize) => length switch
    {
        { Value: { } v, Unit: "%" } => containerSize * v / 100,
        { Value: { } v } => v,
        _ => null,
    };

    private HmiMarkupDocument? LoadUserControl(HmiControlNode host)
    {
        var target = host.GetValue("target-user-control");
        if (target is null || target.Contains('%'))
            return null;
        var path = Path.Combine(_hmiRoot, target);
        if (!File.Exists(path) || !_expanding.Add(target))
            return null;
        var doc = HmiMarkupDocument.Load(path);
        return doc.TopLevel.Any(n => n.IsControl) ? doc : null;
    }

    private static double? FontSize(HmiControlNode node) =>
        double.TryParse(node.GetValue("text-font-size"), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static HmiRenderedText? Text(HmiControlNode node, string shortType, double width, double height)
    {
        if (shortType is not ("TcHmiButton" or "TcHmiToggleButton" or "TcHmiTextblock" or "TcHmiCheckbox"))
            return null;
        var text = node.GetValue("text");
        if (string.IsNullOrWhiteSpace(text) || text.Contains('%'))
            return null;
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var font = FontSize(node) ?? 12;
        var charWidth = font * 0.55;
        var lineHeight = font * 1.2;
        var wrap = shortType == "TcHmiTextblock" && string.Equals(node.GetValue("word-wrap"), "true", StringComparison.OrdinalIgnoreCase);
        // Check boxes put the label right of a box as high as the control.
        var available = shortType == "TcHmiCheckbox" ? Math.Max(0, width - height) : width;
        double needW, needH;
        if (wrap && available > 0)
        {
            var lines = 1;
            double line = 0, widest = 0;
            foreach (var word in text.Split(' '))
            {
                var ww = word.Length * charWidth;
                if (line > 0 && line + charWidth + ww > available)
                {
                    lines++;
                    widest = Math.Max(widest, line);
                    line = ww;
                }
                else
                    line += (line > 0 ? charWidth : 0) + ww;
            }
            needW = Math.Max(widest, line);
            needH = lines * lineHeight;
        }
        else
        {
            needW = text.Length * charWidth;
            needH = lineHeight;
        }
        return new HmiRenderedText(text, Math.Round(needW, 1), Math.Round(needH, 1), available, height,
            Math.Round(Math.Max(0, needW - available), 1), Math.Round(Math.Max(0, needH - height), 1));
    }
}
