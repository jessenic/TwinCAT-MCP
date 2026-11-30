using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.Versioning;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>One numbered control in the annotated image.</summary>
/// <param name="Number">The number drawn at the control's top-left corner.</param>
/// <param name="Index">Harvest index (<see cref="HmiRenderedControl.Index"/>).</param>
/// <param name="Bounds">CSS pixels (x, y, width, height), relative to the viewport.</param>
/// <param name="Codes">Finding codes on this control; the control is outlined in red when there are any.</param>
public sealed record HmiLayoutItem(int Number, int Index, string Id, string Type, int[] Bounds, IReadOnlyList<string> Codes);

/// <summary>The annotated PNG and the list its numbers refer to.</summary>
public sealed record HmiLayoutOverlayResult(byte[] Png, int Width, int Height, IReadOnlyList<HmiLayoutItem> Items);

/// <summary>
/// Draws the layout over a page screenshot, like <c>VisuRenderer</c>'s annotated image for PLC visualizations:
/// every visible control outlined and numbered in document order (parents before children), the controls with
/// findings outlined in red, so an agent can point at "number 14" and look it up in <see cref="HmiLayoutOverlayResult.Items"/>.
/// <para>
/// Control rects are CSS pixels relative to the viewport; the screenshot is in device pixels, so everything is
/// scaled by the device scale factor the page was captured with. A label that would land on one already drawn
/// (nested controls often share their top-left corner) moves right, so numbers stay readable.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class HmiLayoutOverlay
{
    public static HmiLayoutOverlayResult Draw(
        byte[] png, IReadOnlyList<HmiRenderedControl> controls, IReadOnlyList<HmiLayoutFinding> findings, double deviceScale = 1)
    {
        ArgumentNullException.ThrowIfNull(png);
        ArgumentNullException.ThrowIfNull(controls);
        findings ??= [];
        if (double.IsNaN(deviceScale) || deviceScale <= 0 || deviceScale > 8)
            throw new ArgumentException("deviceScale must be greater than 0 and at most 8.", nameof(deviceScale));

        var codes = new Dictionary<int, List<string>>();
        foreach (var f in findings)
        {
            foreach (var index in f.ControlIndexes)
            {
                if (!codes.TryGetValue(index, out var list))
                    codes[index] = list = [];
                if (!list.Contains(f.Code))
                    list.Add(f.Code);
            }
        }

        var items = new List<HmiLayoutItem>();
        foreach (var c in controls)
        {
            var r = c.Bounds;
            if (!c.Visible || r.IsEmpty || !double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.Width) || !double.IsFinite(r.Height))
                continue;
            items.Add(new HmiLayoutItem(items.Count + 1, c.Index, c.DisplayId, c.ShortType, c.Bounds.ToArray(),
                codes.TryGetValue(c.Index, out var list) ? list : []));
        }

        using var input = new MemoryStream(png, writable: false);
        using var source = Image.FromStream(input);
        using var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        bitmap.SetResolution(96, 96);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.DrawImage(source, 0, 0, source.Width, source.Height);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform((float)deviceScale, (float)deviceScale);
            // GDI+ throws OverflowException for coordinates far outside the image (a control scrolled or moved
            // millions of pixels away); everything is drawn clamped to a margin around the image instead.
            var margin = 64f;
            var view = RectangleF.FromLTRB(-margin, -margin,
                (float)(source.Width / deviceScale) + margin, (float)(source.Height / deviceScale) + margin);
            DrawItems(g, items, view);
        }

        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        return new HmiLayoutOverlayResult(output.ToArray(), bitmap.Width, bitmap.Height, items);
    }

    private static void DrawItems(Graphics g, IReadOnlyList<HmiLayoutItem> items, RectangleF view)
    {
        using var pen = new Pen(Color.FromArgb(210, 0, 100, 220), 1f) { DashStyle = DashStyle.Dash };
        using var warn = new Pen(Color.FromArgb(230, 220, 30, 30), 2f);
        using var label = new SolidBrush(Color.FromArgb(230, 0, 65, 150));
        using var font = new Font("Arial", 7, FontStyle.Bold, GraphicsUnit.Point);

        // Outlines first, red ones last so a neighbour's blue dash never covers them; then all labels on top.
        foreach (var item in items.OrderBy(i => i.Codes.Count > 0))
        {
            var b = item.Bounds;
            var r = RectangleF.Intersect(view, new RectangleF(b[0], b[1], Math.Max(1, b[2]), Math.Max(1, b[3])));
            if (r.Width > 0 && r.Height > 0)
                g.DrawRectangle(item.Codes.Count > 0 ? warn : pen, r.X, r.Y, r.Width, r.Height);
        }

        var placed = new List<RectangleF>();
        foreach (var item in items)
        {
            var b = item.Bounds;
            var text = item.Number.ToString(CultureInfo.InvariantCulture);
            var size = g.MeasureString(text, font);
            var box = new RectangleF(Math.Clamp(b[0], view.Left, view.Right), Math.Clamp(b[1], view.Top, view.Bottom), size.Width, size.Height);
            for (var tries = 0; tries < 6 && placed.Any(p => p.IntersectsWith(box)); tries++)
                box.X = placed.Where(p => p.IntersectsWith(box)).Max(p => p.Right) + 1;
            placed.Add(box);
            g.FillRectangle(item.Codes.Count > 0 ? Brushes.Firebrick : label, box);
            g.DrawString(text, font, Brushes.White, box.X, box.Y);
        }
    }
}
