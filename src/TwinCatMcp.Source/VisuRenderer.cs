using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Source;

public sealed record VisuRenderOptions(
    string OutputDirectory,
    double Scale = 1,
    int? Width = null,
    int? Height = null,
    bool SampleValues = false);

/// <summary>One drawn element; bounds are visualization pixels (x, y, width, height), groups resolved.</summary>
public sealed record VisuLayoutItem(
    int Id,
    string Identifier,
    string Type,
    string? Group,
    int[] Bounds,
    string? Text = null,
    bool TextOverflow = false,
    bool OutsideCanvas = false,
    bool Placeholder = false,
    IReadOnlyList<string>? Variables = null);

public sealed record VisuRenderResult(
    string Visualization,
    int Width,
    int Height,
    double Scale,
    string Image,
    string AnnotatedImage,
    string Report,
    IReadOnlyList<VisuLayoutItem> Items,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Draws a visualization to PNG for checking its layout: a plain image, the same image with each element outlined
/// and numbered, and a layout report (bounds, text that doesn't fit, elements outside the display).
///
/// It is a static engineering preview, not the TwinCAT runtime: variables have no values (text fields show sample
/// numbers), styles come from the colors stored in the file, and element types without a drawing are hatched
/// placeholders. Several text and color properties have no published member path; their Ids were identified from
/// what they hold across 185 project visualizations (e.g. the one that is always LEFT/HCENTER/RIGHT is the
/// horizontal alignment).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VisuRenderer
{
    // Text properties shared by most elements (VisuStructTextProperties), and the variant used by check boxes,
    // radio buttons and combo boxes.
    private static readonly TextIds[] TextIdSets =
    [
        new(HAlign: 2340015797, VAlign: 2565699834, Flags: 4134387352, FontName: 1603690730, FontSize: 4253639993, FontColor: 3488306084),
        new(HAlign: 2028009121, VAlign: 3191134607, Flags: 3218484809, FontName: 2919971128, FontSize: 1546705513, FontColor: 2814868741),
    ];

    // Normal and alarm colors of elements that have no named m_StaticColors members.
    private const uint FillColorId = 2812299069;
    private const uint FrameColorId = 494569607;

    // Text output variable of text fields (the value printed into the "%d mm" format).
    private const uint TextVariableId = 2477733581;

    private static readonly HashSet<uint> NonPointIds =
    [
        .. TextIdSets.SelectMany(s => new[] { s.FontSize, s.FontColor }), 2729990903, 1213979116, 3398726742, 596717991,
        FillColorId, FrameColorId, 493260384, 135947015,
    ];

    private readonly VisuDocument _doc;
    private readonly VisuProject _project;
    private readonly List<VisuLayoutItem> _layout = [];
    private readonly SortedSet<string> _warnings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Image?> _images = new(StringComparer.OrdinalIgnoreCase);
    private int _width;
    private int _height;
    private bool _sampleValues;

    private VisuRenderer(VisuDocument doc, VisuProject project)
    {
        _doc = doc;
        _project = project;
    }

    public static VisuRenderResult Render(VisuDocument doc, VisuProject project, VisuRenderOptions options)
    {
        var renderer = new VisuRenderer(doc, project);
        try { return renderer.Run(options); }
        finally
        {
            foreach (var image in renderer._images.Values)
                image?.Dispose();
        }
    }

    private VisuRenderResult Run(VisuRenderOptions options)
    {
        if (double.IsNaN(options.Scale) || options.Scale < 0.25 || options.Scale > 4)
            throw new ArgumentException("scale must be between 0.25 and 4.");

        _sampleValues = options.SampleValues;
        (_width, _height) = options switch
        {
            { Width: > 0, Height: > 0 } => (options.Width.Value, options.Height.Value),
            _ when _project.ClientSize is { } size => size,
            _ => Extent(),
        };
        if (options.Width is null && _project.ClientSize is null)
            _warnings.Add($"No display size is set in the visualization manager; the image is sized to the elements ({_width}x{_height}).");

        var pixelWidth = (int)Math.Ceiling(_width * options.Scale);
        var pixelHeight = (int)Math.Ceiling(_height * options.Scale);
        if (pixelWidth > 8192 || pixelHeight > 8192)
            throw new ArgumentException($"The image would be {pixelWidth}x{pixelHeight} pixels; the limit is 8192 per side. Use a smaller scale.");

        var output = Directory.CreateDirectory(options.OutputDirectory).FullName;
        var stem = Regex.Replace(_doc.Name, @"[^\w.-]", "_");
        var png = Path.Combine(output, stem + ".png");
        var annotated = Path.Combine(output, stem + ".layout.png");
        var report = Path.Combine(output, stem + ".layout.json");

        using (var bitmap = new Bitmap(pixelWidth, pixelHeight))
        {
            bitmap.SetResolution(96, 96);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.ScaleTransform((float)options.Scale, (float)options.Scale);
                g.Clear(Color.White);
                foreach (var element in _doc.Elements.Where(e => e.Parent is null))
                    Draw(g, element, 0, 0);
            }
            bitmap.Save(png, ImageFormat.Png);

            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform((float)options.Scale, (float)options.Scale);
                DrawOverlay(g);
            }
            bitmap.Save(annotated, ImageFormat.Png);
        }

        _warnings.Add("Static engineering preview, not a runtime screenshot: variables have no values" + (_sampleValues ? "; text fields show sample numbers." : "; text fields show their format, as in the editor."));
        var result = new VisuRenderResult(_doc.Name, _width, _height, options.Scale, png, annotated, report, _layout, _warnings.ToList());
        File.WriteAllText(report, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return result;
    }

    private void Draw(Graphics g, VisuElement e, int offsetX, int offsetY)
    {
        var rect = Bounds(e, offsetX, offsetY);
        var type = e.TypeName;
        var text = TextOf(e);
        var variables = e.Properties.Where(p => p.LooksLikeVariable).Select(p => p.Value!).Distinct().ToList();

        var state = g.Save();
        var angle = Int(e.FindPath("m_StaticPosition.m_iAngle")) ?? 0;
        if (angle != 0)
        {
            var cx = rect.X + rect.Width / 2f;
            var cy = rect.Y + rect.Height / 2f;
            g.TranslateTransform(cx, cy);
            g.RotateTransform(angle);
            g.TranslateTransform(-cx, -cy);
        }

        var placeholder = false;
        var overflow = false;
        try
        {
            switch (type.ToUpperInvariant())
            {
                case "VISUFBGROUP":
                    break;  // children are drawn below, relative to the group
                case "VISUFBELEMSIMPLE":
                    overflow = DrawShape(g, e, rect, Scalar(e, "m_StaticType") ?? "", text);
                    break;
                case "VISUFBELEMPOLYGON":
                    DrawPolygon(g, e);
                    break;
                case "VISUFBELEMLINE":
                    DrawLine(g, e, rect);
                    break;
                case "VISUFBELEMBUTTON":
                    overflow = DrawButton(g, e, rect, text);
                    break;
                case "VISUFBLABEL":
                    overflow = DrawText(g, e, rect, text);
                    break;
                case "VISUFBELEMTEXTFIELD":
                    overflow = DrawBox(g, e, rect, text, Color.White, Color.Black);
                    break;
                case "VISUFBELEMIMAGE":
                    DrawImage(g, e, Scalar(e, "m_stStaticID"), rect);
                    break;
                case "VISUFBIMAGESWITCHER":
                    DrawImage(g, e, Scalar(e, "m_BitmapInfo.m_stStaticIDOFF") ?? Scalar(e, "m_BitmapInfo.m_stStaticIDON"), rect);
                    break;
                case "VISUFBELEMLAMP":
                    DrawLamp(g, e, rect);
                    break;
                case "VISUFBELEMTABLE":
                    DrawTable(g, e, rect);
                    break;
                case "VISUFBCHECKBOX":
                case "VISUFBRADIOBUTTON":
                    overflow = DrawCheck(g, e, rect, text, round: type.Equals("VisuFbRadioButton", StringComparison.OrdinalIgnoreCase));
                    break;
                case "VISUFBGROUPBOX":
                    overflow = DrawGroupBox(g, e, rect, text);
                    break;
                case "VISUFBFRAME":
                    Placeholder(g, rect, "Frame");
                    _warnings.Add("Frames are drawn as placeholders; render the referenced visualizations separately.");
                    placeholder = true;
                    break;
                default:
                    Placeholder(g, rect, type.Replace("VisuFb", "", StringComparison.OrdinalIgnoreCase));
                    _warnings.Add($"{type} is drawn as a placeholder.");
                    placeholder = true;
                    break;
            }
        }
        finally { g.Restore(state); }

        var outside = rect.Right > _width || rect.Bottom > _height || rect.X < 0 || rect.Y < 0;
        if (outside && type is not "VisuFbElemLine")
            _warnings.Add($"{e.Identifier} reaches outside the {_width}x{_height} display.");
        _layout.Add(new VisuLayoutItem(_layout.Count + 1, e.Identifier, type, e.Parent?.Identifier,
            [rect.X, rect.Y, rect.Width, rect.Height], string.IsNullOrEmpty(text) ? null : text, overflow, outside, placeholder,
            variables.Count > 0 ? variables : null));

        foreach (var child in _doc.Elements.Where(c => c.Parent == e))
            Draw(g, child, rect.X, rect.Y);
    }

    private bool DrawShape(Graphics g, VisuElement e, Rectangle rect, string shape, string? text)
    {
        using var path = new GraphicsPath();
        if (shape.Contains("ELLIPSE", StringComparison.OrdinalIgnoreCase))
            path.AddEllipse(rect);
        else if (shape.Contains("ROUNDRECT", StringComparison.OrdinalIgnoreCase))
            AddRoundRect(path, rect, Math.Min(10, Math.Min(rect.Width, rect.Height) / 4f));
        else if (shape.Contains("LINE", StringComparison.OrdinalIgnoreCase))
            path.AddLine(rect.Left, rect.Top, rect.Right, rect.Bottom);
        else
            path.AddRectangle(rect);
        FillAndFrame(g, e, path, Color.LightGray, Color.Black);
        return DrawText(g, e, rect, text);
    }

    private void DrawPolygon(Graphics g, VisuElement e)
    {
        // The points are consecutive x/y members with no published name; the static position is unused.
        var numbers = e.Properties.Where(p => p.Name is null && !NonPointIds.Contains(p.Id) && IsInteger(p.Scalar))
            .Select(p => int.Parse(p.Scalar!, CultureInfo.InvariantCulture)).ToList();
        var points = Enumerable.Range(0, numbers.Count / 2).Select(i => new Point(numbers[2 * i], numbers[2 * i + 1])).ToArray();
        if (points.Length < 2)
            return;
        var kind = Scalar(e, "m_StaticType") ?? "";
        using var path = new GraphicsPath();
        if (kind.Contains("BEZIER", StringComparison.OrdinalIgnoreCase) && (points.Length - 1) % 3 == 0)
            path.AddBeziers(points);
        else if (kind.Contains("POLYLINE", StringComparison.OrdinalIgnoreCase))
            path.AddLines(points);
        else
            path.AddPolygon(points);
        if (kind.Contains("POLYGON", StringComparison.OrdinalIgnoreCase))
            FillAndFrame(g, e, path, Color.LightGray, Color.Black);
        else
            using (var pen = FramePen(e, Color.Black)) g.DrawPath(pen, path);
    }

    private void DrawLine(Graphics g, VisuElement e, Rectangle rect)
    {
        // A line runs from (x, y) by (width, height); Bounds normalised it, so read the raw values again.
        var x = Int(e.FindPath("m_StaticPosition.iX")) ?? 0;
        var y = Int(e.FindPath("m_StaticPosition.iY")) ?? 0;
        var dx = Int(e.FindPath("m_StaticPosition.iWidth")) ?? 0;
        var dy = Int(e.FindPath("m_StaticPosition.iHeight")) ?? 0;
        var origin = new Point(rect.X - Math.Min(0, dx) - x, rect.Y - Math.Min(0, dy) - y);  // group offset
        using var pen = new Pen(ColorOf(e, "m_StaticColors.dwNormalColor", null, Color.Black), Math.Max(1, Int(e.FindPath("m_StaticElementLook.iLineWidth")) ?? 1));
        g.DrawLine(pen, origin.X + x, origin.Y + y, origin.X + x + dx, origin.Y + y + dy);
    }

    private bool DrawButton(Graphics g, VisuElement e, Rectangle rect, string? text)
    {
        var fill = ColorOf(e, "m_StaticColors.dwNormalColor", null, Color.FromArgb(0xD4, 0xD0, 0xC8));
        using (var path = new GraphicsPath())
        {
            AddRoundRect(path, rect, 3);
            using var brush = new LinearGradientBrush(rect.IsEmpty ? new Rectangle(0, 0, 1, 1) : rect, Lighten(fill), fill, LinearGradientMode.Vertical);
            g.FillPath(brush, path);
            using var pen = new Pen(Darken(fill), 1);
            g.DrawPath(pen, path);
        }
        if (Scalar(e, "m_BitmapInfo.m_stStaticID") is { Length: > 0 } image)
            DrawImage(g, e, image, Rectangle.Inflate(rect, -3, -3));
        return DrawText(g, e, rect, text);
    }

    private bool DrawBox(Graphics g, VisuElement e, Rectangle rect, string? text, Color fill, Color frame)
    {
        using (var path = new GraphicsPath())
        {
            path.AddRectangle(rect);
            FillAndFrame(g, e, path, fill, frame);
        }
        return DrawText(g, e, Rectangle.Inflate(rect, -2, -1), text);
    }

    private bool DrawCheck(Graphics g, VisuElement e, Rectangle rect, string? text, bool round)
    {
        var box = new Rectangle(rect.X + 2, rect.Y + (rect.Height - 13) / 2, 13, 13);
        g.FillRectangle(Brushes.White, box);
        if (round) g.DrawEllipse(Pens.DimGray, box);
        else g.DrawRectangle(Pens.DimGray, box);
        return DrawText(g, e, Rectangle.FromLTRB(box.Right + 4, rect.Top, rect.Right, rect.Bottom), text, StringAlignment.Near);
    }

    private bool DrawGroupBox(Graphics g, VisuElement e, Rectangle rect, string? text)
    {
        using var font = FontOf(e);
        var titleHeight = (int)Math.Ceiling(font.GetHeight(g));
        using var pen = new Pen(ColorOf(e, "m_StaticColors.dwFrameColor", FrameColorId, Color.Gray));
        g.DrawRectangle(pen, rect.X, rect.Y + titleHeight / 2, rect.Width, Math.Max(0, rect.Height - titleHeight / 2));
        if (string.IsNullOrEmpty(text))
            return false;
        var size = g.MeasureString(text, font);
        var title = new RectangleF(rect.X + 8, rect.Y, size.Width + 4, titleHeight);
        g.FillRectangle(Brushes.White, title);
        using var brush = new SolidBrush(FontColor(e));
        g.DrawString(text, font, brush, title.X + 2, title.Y);
        return size.Width > rect.Width - 12;
    }

    private void DrawLamp(Graphics g, VisuElement e, Rectangle rect)
    {
        var background = Scalar(e, "m_Background.m_stBitmapID") ?? "";
        if (_project.ResolveImage(background) is not null)
        {
            DrawImage(g, e, background, rect);
            return;
        }
        // Built-in lamp images (e.g. "Element-Lamp-Lamp1-Red") come from TwinCAT's own image pools.
        var color = new[] { "Red", "Green", "Yellow", "Blue", "Gray", "Orange", "White" }
            .FirstOrDefault(c => background.Contains(c, StringComparison.OrdinalIgnoreCase)) is { } name
            ? Color.FromName(name) : Color.Gray;
        // Without a PLC value the lamp is off, as in the editor: a dark lens in a light ring.
        var size = Math.Min(rect.Width, rect.Height);
        var circle = new Rectangle(rect.X + (rect.Width - size) / 2, rect.Y + (rect.Height - size) / 2, size, size);
        if (circle.Width < 4)
            return;
        g.FillEllipse(Brushes.Silver, circle);
        g.DrawEllipse(Pens.DimGray, circle);
        var lens = Rectangle.Inflate(circle, -Math.Max(2, size / 8), -Math.Max(2, size / 8));
        using var brush = new LinearGradientBrush(lens, Darken(color), Darken(Darken(color)), 90f);
        g.FillEllipse(brush, lens);
    }

    private void DrawTable(Graphics g, VisuElement e, Rectangle rect)
    {
        // Rows of the configured height and a vertical scroll bar; cell contents come from PLC arrays at runtime.
        g.FillRectangle(new SolidBrush(ColorOf(e, "m_StaticColors.dwFillColor", FillColorId, Color.FromArgb(0xD4, 0xD0, 0xC8))), rect);
        var rowHeight = Int(e.FindPath("m_iRowheight")) ?? Int(e.Find(3649724534)) ?? 30;
        var bar = Int(e.FindPath("ScrollbarSize")) ?? 32;
        if (rowHeight > 4 && rect.Height >= 2 * rowHeight)
        {
            var body = Rectangle.FromLTRB(rect.Left, rect.Top, Math.Max(rect.Left, rect.Right - bar), rect.Bottom);
            g.FillRectangle(Brushes.White, body);
            for (var y = body.Top + rowHeight; y < body.Bottom; y += rowHeight)
                g.DrawLine(Pens.Black, body.Left, y, body.Right, y);
            g.FillRectangle(Brushes.Gainsboro, body.Right, rect.Top, rect.Right - body.Right, rect.Height);
            g.DrawRectangle(Pens.Gray, body.Right, rect.Top, rect.Right - body.Right, rect.Height);
        }
        g.DrawRectangle(Pens.Gray, rect);
    }

    private void DrawImage(Graphics g, VisuElement e, string? imageId, Rectangle rect)
    {
        if (string.IsNullOrEmpty(imageId) || rect.Width <= 0 || rect.Height <= 0)
            return;
        var image = LoadImage(imageId);
        if (image is null)
        {
            Placeholder(g, rect, imageId);
            _warnings.Add($"Image '{imageId}' is not in the project's image pools (library or TwinCAT images are not drawn).");
            return;
        }

        var target = rect;
        var scaling = Scalar(e, "m_nIsotropicType") ?? Scalar(e, "m_BitmapInfo.m_nIsotropicType") ?? "ANISOTROPIC";
        if (scaling.Contains("FIXED", StringComparison.OrdinalIgnoreCase))
            target = new Rectangle(rect.X, rect.Y, Math.Min(rect.Width, image.Width), Math.Min(rect.Height, image.Height));
        else if (scaling.Equals("ISOTROPIC", StringComparison.OrdinalIgnoreCase))
        {
            var ratio = Math.Min(rect.Width / (double)image.Width, rect.Height / (double)image.Height);
            var w = (int)(image.Width * ratio);
            var h = (int)(image.Height * ratio);
            target = new Rectangle(rect.X + (rect.Width - w) / 2, rect.Y + (rect.Height - h) / 2, w, h);
        }

        if (Bool(e, "m_bTransparent") == true && e.FindPath("m_dwTransparentColor")?.Argb is { } key)
        {
            using var attributes = new ImageAttributes();
            var transparent = Color.FromArgb((int)(key | 0xFF000000));
            attributes.SetColorKey(transparent, transparent);
            g.DrawImage(image, target, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
        }
        else
            g.DrawImage(image, target);
    }

    private Image? LoadImage(string imageId)
    {
        if (_images.TryGetValue(imageId, out var cached))
            return cached;
        Image? image = null;
        if (_project.ResolveImage(imageId) is { } file)
        {
            try
            {
                if (file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                    _warnings.Add($"SVG image '{imageId}' is not drawn.");
                else
                    image = Image.FromStream(new MemoryStream(File.ReadAllBytes(file)));  // not FromFile: it locks the file
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or OutOfMemoryException) { }
        }
        _images[imageId] = image;
        return image;
    }

    /// <summary>Draws the element's text; returns true when it doesn't fit.</summary>
    private bool DrawText(Graphics g, VisuElement e, RectangleF rect, string? text, StringAlignment? horizontal = null)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 0 || rect.Height <= 0)
            return false;
        var ids = TextIdsOf(e);
        using var font = FontOf(e);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = horizontal ?? Scalar(e, ids?.HAlign) switch { "LEFT" => StringAlignment.Near, "RIGHT" => StringAlignment.Far, _ => StringAlignment.Center };
        format.LineAlignment = Scalar(e, ids?.VAlign) switch { "TOP" => StringAlignment.Near, "BOTTOM" => StringAlignment.Far, _ => StringAlignment.Center };
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var flags = Scalar(e, ids?.Flags) ?? "NONE";
        var wrap = flags.Contains("LINEBREAK", StringComparison.OrdinalIgnoreCase) || text.Contains('\n');
        if (!wrap) format.FormatFlags |= StringFormatFlags.NoWrap;
        if (flags.Contains("ELLIPSIS", StringComparison.OrdinalIgnoreCase)) format.Trimming = StringTrimming.EllipsisCharacter;

        var measured = g.MeasureString(text, font, new SizeF(wrap ? rect.Width : 100000, 100000), format);
        var state = g.Save();
        g.SetClip(rect, CombineMode.Intersect);
        using var brush = new SolidBrush(FontColor(e));
        g.DrawString(text, font, brush, rect, format);
        g.Restore(state);
        return measured.Width > rect.Width + 1 || measured.Height > rect.Height + 1;
    }

    private void FillAndFrame(Graphics g, VisuElement e, GraphicsPath path, Color fallbackFill, Color fallbackFrame)
    {
        if (!(Scalar(e, "m_StaticElementLook.dwFillFlags") ?? "").Contains("NULL", StringComparison.OrdinalIgnoreCase))
        {
            using var brush = new SolidBrush(ColorOf(e, "m_StaticColors.dwFillColor", FillColorId, fallbackFill));
            g.FillPath(brush, path);
        }
        if (!(Scalar(e, "m_StaticElementLook.dwFrameFlags") ?? "").Contains("NULL", StringComparison.OrdinalIgnoreCase))
        {
            using var pen = FramePen(e, fallbackFrame);
            g.DrawPath(pen, path);
        }
    }

    private Pen FramePen(VisuElement e, Color fallback)
    {
        var pen = new Pen(ColorOf(e, "m_StaticColors.dwFrameColor", FrameColorId, fallback), Math.Max(1, Int(e.FindPath("m_StaticElementLook.iLineWidth")) ?? 1));
        var style = Scalar(e, "m_StaticElementLook.dwFrameFlags") ?? "";
        if (style.Contains("DASHDOT", StringComparison.OrdinalIgnoreCase)) pen.DashStyle = DashStyle.DashDot;
        else if (style.Contains("DASH", StringComparison.OrdinalIgnoreCase)) pen.DashStyle = DashStyle.Dash;
        else if (style.Contains("DOT", StringComparison.OrdinalIgnoreCase)) pen.DashStyle = DashStyle.Dot;
        return pen;
    }

    private static void Placeholder(Graphics g, Rectangle rect, string label)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;
        using var brush = new HatchBrush(HatchStyle.LightDownwardDiagonal, Color.FromArgb(90, 148, 163, 184), Color.FromArgb(245, 247, 250));
        g.FillRectangle(brush, rect);
        using var pen = new Pen(Color.SlateGray, 1) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(pen, rect);
        using var font = new Font("Arial", 9, GraphicsUnit.Point);
        var state = g.Save();
        g.SetClip(rect, CombineMode.Intersect);
        g.DrawString(label, font, Brushes.DimGray, rect);
        g.Restore(state);
    }

    private void DrawOverlay(Graphics g)
    {
        using var pen = new Pen(Color.FromArgb(210, 0, 100, 220), 1f) { DashStyle = DashStyle.Dash };
        using var warn = new Pen(Color.FromArgb(230, 220, 30, 30), 1.5f);
        using var label = new SolidBrush(Color.FromArgb(230, 0, 65, 150));
        using var font = new Font("Arial", 7, FontStyle.Bold, GraphicsUnit.Point);
        foreach (var item in _layout)
        {
            var b = item.Bounds;
            g.DrawRectangle(item.TextOverflow || item.OutsideCanvas ? warn : pen, b[0], b[1], Math.Max(1, b[2]), Math.Max(1, b[3]));
            var id = item.Id.ToString(CultureInfo.InvariantCulture);
            var size = g.MeasureString(id, font);
            g.FillRectangle(item.TextOverflow || item.OutsideCanvas ? Brushes.Firebrick : label, b[0], b[1], size.Width, size.Height);
            g.DrawString(id, font, Brushes.White, b[0], b[1]);
        }
    }

    // --- element values -----------------------------------------------------------------------------------------

    private static Rectangle Bounds(VisuElement e, int offsetX, int offsetY)
    {
        var x = Int(e.FindPath("m_StaticPosition.iX")) ?? 0;
        var y = Int(e.FindPath("m_StaticPosition.iY")) ?? 0;
        var w = Int(e.FindPath("m_StaticPosition.iWidth")) ?? 0;
        var h = Int(e.FindPath("m_StaticPosition.iHeight")) ?? 0;
        // Lines store a direction, so width and height may be negative.
        return Rectangle.FromLTRB(offsetX + Math.Min(x, x + w), offsetY + Math.Min(y, y + h), offsetX + Math.Max(x, x + w), offsetY + Math.Max(y, y + h));
    }

    private (int, int) Extent()
    {
        int right = 1, bottom = 1;
        void Walk(VisuElement e, int ox, int oy)
        {
            var r = Bounds(e, ox, oy);
            right = Math.Max(right, r.Right);
            bottom = Math.Max(bottom, r.Bottom);
            foreach (var c in _doc.Elements.Where(c => c.Parent == e))
                Walk(c, r.X, r.Y);
        }
        foreach (var e in _doc.Elements.Where(e => e.Parent is null))
            Walk(e, 0, 0);
        return (right, bottom);
    }

    private string? TextOf(VisuElement e)
    {
        var text = e.FindPath("m_StaticTexts.pstText")?.Value;
        if (string.IsNullOrEmpty(text))
            return null;
        // Text with a variable is a printf format ("%d mm"). The editor shows the format; sample values show
        // roughly how wide a runtime value is.
        if (!_sampleValues || !text.Contains('%'))
            return text;
        return Regex.Replace(text, @"%(?:%|[-+ #0]*\d*(?:\.(\d+))?(?:l|ll|h)?([diuxXfFeEgGsct]))", m =>
        {
            if (m.Value == "%%") return "%";
            var precision = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 2;
            return m.Groups[2].Value switch
            {
                "s" => e.Find(TextVariableId)?.Value is { Length: > 0 } v ? "<" + v.Split('.')[^1] + ">" : "Text",
                "f" or "F" or "e" or "E" or "g" or "G" => 123.ToString("F" + Math.Min(precision, 6), CultureInfo.InvariantCulture),
                "x" or "X" => "7B",
                "c" => "A",
                "t" => "12:34:56",
                _ => "123",
            };
        });
    }

    private Font FontOf(VisuElement e)
    {
        // The font description (what the editor's font property sets) wins over the older text-property font.
        var described = FontDescription(e);
        var ids = TextIdsOf(e);
        var name = described?.Name is { Length: > 0 } dn ? dn : Scalar(e, ids?.FontName) is { Length: > 0 } n ? n : "Arial";
        var size = described?.Size is > 0 and < 500 ? described.Size
            : float.TryParse(Scalar(e, ids?.FontSize), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s is > 0 and < 500 ? s : 12f;
        var font = new Font(name, size, (FontStyle)((described?.Style ?? 0) & 0xF), GraphicsUnit.Pixel);
        if (!font.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            _warnings.Add($"Font '{name}' is not installed; '{font.Name}' was used, so text widths may differ.");
        return font;
    }

    private static Color FontColor(VisuElement e)
        => FontDescription(e)?.Argb is { } described ? ToColor(described)
            : TextIdsOf(e) is { } ids && e.Find(ids.FontColor)?.Argb is { } argb ? ToColor(argb) : Color.Black;

    private static VisuFont? FontDescription(VisuElement e) => e.Properties.Select(p => p.Font).FirstOrDefault(f => f is not null);

    private static TextIds? TextIdsOf(VisuElement e) => TextIdSets.FirstOrDefault(s => e.Find(s.FontName) is not null);

    private static Color ColorOf(VisuElement e, string path, uint? fallbackId, Color fallback)
        => (e.FindPath(path)?.Argb ?? (fallbackId is { } id ? e.Find(id)?.Argb : null)) is { } argb ? ToColor(argb) : fallback;

    // Colors are ARGB DWORDs; an alpha of 0 on an otherwise set color means "opaque" in older projects.
    private static Color ToColor(uint argb) => Color.FromArgb((int)((argb >> 24) == 0 ? argb | 0xFF000000 : argb));

    private static string? Scalar(VisuElement e, string path) => e.FindPath(path)?.Scalar;

    private static string? Scalar(VisuElement e, uint? id) => id is { } i ? e.Find(i)?.Scalar : null;

    private static bool? Bool(VisuElement e, string path) => bool.TryParse(Scalar(e, path), out var b) ? b : null;

    private static int? Int(VisuProperty? p) => int.TryParse(p?.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool IsInteger(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static Color Lighten(Color c) => Color.FromArgb(c.A, c.R + (255 - c.R) * 3 / 5, c.G + (255 - c.G) * 3 / 5, c.B + (255 - c.B) * 3 / 5);

    private static Color Darken(Color c) => Color.FromArgb(c.A, c.R * 3 / 5, c.G * 3 / 5, c.B * 3 / 5);

    private static void AddRoundRect(GraphicsPath path, Rectangle r, float radius)
    {
        if (radius <= 0 || r.Width < 2 * radius || r.Height < 2 * radius)
        {
            path.AddRectangle(r);
            return;
        }
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
    }

    private sealed record TextIds(uint HAlign, uint VAlign, uint Flags, uint FontName, uint FontSize, uint FontColor);
}
