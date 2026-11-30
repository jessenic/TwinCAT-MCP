using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>
/// Hand-designed harvests behind the geometry fixtures in PreviewLayout/Fixtures: a start view with a header, a
/// navigation row and a status bar; a settings page of nested user controls; and a dense motor overview of 120
/// user-control tiles in a scrolling container. Everything is computed here (no project is read), so the fixtures
/// can be regenerated with <see cref="LayoutCalibrationTests.WriteFixtures"/> and checked against this code. Each
/// page carries a few deliberate defects (cut-off texts, small touch targets, zero-size and clipped controls) so the
/// analyzer has something to find; the rest of the layout is clean (no overlaps, nothing outside its parent).
/// </summary>
public static class SyntheticLayoutPages
{
    public const double Width = LayoutCalibrationTests.ViewportWidth;
    public const double Height = LayoutCalibrationTests.ViewportHeight;

    private const string Sys = "TcHmi.Controls.System.";
    private const string Bk = "TcHmi.Controls.Beckhoff.";

    /// <summary>A start view: logo, title and clock, a row of navigation buttons, a region, a side panel and a status bar.</summary>
    public static HmiHarvestPage StartView()
    {
        var b = new Builder();
        var view = b.Add(Sys + "TcHmiView", null, new(0, 0, Width, Height), scrolls: true);
        var grid = b.Add(Sys + "TcHmiGrid", view, new(0, 0, Width, Height));

        // Header: logo, title, clock, user name.
        var header = b.Add(Sys + "TcHmiContainer", grid, new(0, 0, Width, 60));
        b.Add(Bk + "TcHmiImage", header, new(0, 0, 180, 60));
        b.Text(Bk + "TcHmiTextblock", header, new(200, 10, 500, 40), 24, 320, 30);
        b.Text(Bk + "TcHmiTextblock", header, new(1060, 10, 140, 40), 16, 120, 20);
        b.Text(Bk + "TcHmiTextblock", header, new(1210, 10, 146, 40), 16, 100, 20);

        // Navigation row: eight buttons, two of them with a label that does not fit.
        var nav = b.Add(Sys + "TcHmiContainer", grid, new(0, 64, Width, 56));
        for (var i = 0; i < 8; i++)
            b.Text(Bk + "TcHmiButton", nav, new(8 + i * 168, 67, 160, 50), 16, i is 2 or 5 ? 188 : 110, 20);

        // Content region (scrolls) with the start content inside.
        var region = b.Add(Sys + "TcHmiRegion", grid, new(0, 124, 1100, 600), scrolls: true);
        var content = b.Add(Sys + "TcHmiContent", region, new(0, 124, 1100, 600));
        for (var row = 0; row < 4; row++)
        {
            for (var col = 0; col < 3; col++)
            {
                var x = 20 + col * 360;
                var y = 140 + row * 145;
                var card = b.Add(Bk + "TcHmiRectangle", content, new(x, y, 340, 130));
                b.Text(Bk + "TcHmiTextblock", card, new(x + 10, y + 8, 320, 30), 18, 150, 20);
                b.Text(Bk + "TcHmiTextblock", card, new(x + 10, y + 48, 200, 30), 14, 90, 18);
                b.Text(Bk + "TcHmiButton", card, new(x + 220, y + 78, 110, 44), 14, 60, 18);
            }
        }

        // Side panel: twelve status lamps with a label each, plus two hidden service buttons.
        var side = b.Add(Sys + "TcHmiContainer", grid, new(1104, 124, 262, 600));
        for (var i = 0; i < 12; i++)
        {
            var y = 134 + i * 46;
            b.Add(Bk + "TcHmiEllipse", side, new(1114, y + 8, 24, 24));
            b.Text(Bk + "TcHmiTextblock", side, new(1146, y, 210, 40), 14, 120, 18);
        }
        for (var i = 0; i < 2; i++)
            b.Text(Bk + "TcHmiButton", side, new(1114 + i * 125, 690, 120, 40), 14, 70, 18, hiddenBy: "display");

        // Status bar: alarm line, language selection (too small to touch), version text.
        var status = b.Add(Sys + "TcHmiContainer", grid, new(0, 728, Width, 40));
        b.Text(Bk + "TcHmiTextblock", status, new(8, 732, 900, 32), 14, 420, 18);
        b.Add(Bk + "TcHmiLocalizationSelect", status, new(1180, 734, 60, 28));
        b.Text(Bk + "TcHmiTextblock", status, new(1250, 732, 108, 32), 12, 60, 16);
        return b.Page();
    }

    /// <summary>A settings page: four parameter groups, each a user control of rows that are user controls themselves.</summary>
    public static HmiHarvestPage SettingsPage()
    {
        var b = new Builder();
        var root = b.Add(Sys + "TcHmiContent", null, new(0, 0, Width, Height));
        b.Text(Bk + "TcHmiTextblock", root, new(10, 8, 600, 40), 24, 260, 32);
        int[] rows = [5, 4, 5, 3];
        for (var g = 0; g < 4; g++)
        {
            var x = 10 + (g % 2) * 680;
            var y = 53 + (g / 2) * 355;
            var host = b.Add(Sys + "TcHmiUserControlHost", root, new(x, y, 660, 340));
            var uc = b.Add(Sys + "TcHmiUserControl", host, new(x, y, 660, 340));
            b.Text(Bk + "TcHmiTextblock", uc, new(x, y, 660, 28), 18, 200, 18);
            for (var r = 0; r < rows[g]; r++)
            {
                var ry = y + 34 + r * 44;
                var rowHost = b.Add(Sys + "TcHmiUserControlHost", uc, new(x, ry, 660, 40));
                var rowUc = b.Add(Sys + "TcHmiUserControl", rowHost, new(x, ry, 660, 40));
                // One parameter label in the third group is too long for its column.
                b.Text(Bk + "TcHmiTextblock", rowUc, new(x + 8, ry + 4, 300, 32), 14, g == 2 && r == 1 ? 336 : 180, 18);
                b.Text(Bk + "TcHmiNumericInput", rowUc, new(x + 320, ry + 4, 160, 32), 14, 50, 18);
                b.Text(Bk + "TcHmiTextblock", rowUc, new(x + 490, ry + 4, 60, 32), 14, 30, 18);
            }
            // The last group has small check boxes instead of a save button.
            if (g == 3)
            {
                for (var i = 0; i < 2; i++)
                    b.Add(Bk + "TcHmiCheckbox", uc, new(x + 8 + i * 200, y + 300, 24, 24));
            }
            else
            {
                b.Text(Bk + "TcHmiButton", uc, new(x + 500, y + 290, 150, 44), 14, 60, 18);
            }
        }
        // A spinbox and a combobox below the touch size, and a hidden editor hint.
        b.Text(Bk + "TcHmiSpinboxInput", root, new(700, 8, 120, 28), 14, 40, 18);
        b.Text(Bk + "TcHmiCombobox", root, new(830, 8, 160, 30), 14, 80, 18);
        b.Text(Bk + "TcHmiTextblock", root, new(1000, 8, 356, 40), 14, 200, 18, hiddenBy: "visibility");
        return b.Page();
    }

    /// <summary>
    /// A dense motor overview: a header bar and a scrolling container of 120 motor tiles (user controls) in four
    /// columns. Some tiles have a long name, a few small reset buttons, two empty placeholders and one clipped badge.
    /// </summary>
    public static HmiHarvestPage MotorOverview()
    {
        var b = new Builder();
        var root = b.Add(Sys + "TcHmiContent", null, new(0, 0, Width, Height));
        var bar = b.Add(Sys + "TcHmiContainer", root, new(0, 0, Width, 40));
        b.Text(Bk + "TcHmiTextblock", bar, new(8, 4, 400, 32), 20, 220, 22);
        b.Text(Bk + "TcHmiButton", bar, new(1100, 2, 120, 36), 14, 60, 18);
        b.Text(Bk + "TcHmiButton", bar, new(1230, 2, 128, 36), 14, 60, 18);

        var list = b.Add(Sys + "TcHmiContainer", root, new(0, 44, Width, 724), scrolls: true);
        for (var i = 0; i < 120; i++)
        {
            var x = 8 + (i % 4) * 338;
            var y = 48 + (i / 4) * 104;
            var host = b.Add(Sys + "TcHmiUserControlHost", list, new(x, y, 330, 100));
            var uc = b.Add(Sys + "TcHmiUserControl", host, new(x, y, 330, 100));
            // Every eleventh motor name is too long for the title.
            b.Text(Bk + "TcHmiTextblock", uc, new(x + 8, y + 4, 240, 28), 16, i % 11 == 3 ? 268 : 130, 20);
            if (i is 17 or 92)
                b.Add(Bk + "TcHmiEllipse", uc, new(x + 300, y + 8, 0, 0));
            else
                b.Add(Bk + "TcHmiEllipse", uc, new(x + 296, y + 6, 24, 24));
            b.Text(Bk + "TcHmiTextblock", uc, new(x + 8, y + 38, 140, 26), 14, 60, 18);
            // Six tiles have a reset button below the touch size, each a different size so they stay separate findings.
            var small = i is 5 or 26 or 47 or 68 or 89 or 110;
            var buttonHeight = small ? 24 + (i / 21) : 40;
            b.Text(Bk + "TcHmiButton", uc, new(x + 160, y + 56, 76, buttonHeight), 14, 40, 18);
            if (i == 63)
            {
                // A warning badge placed past the tile's padding: the tile clips it at the 10 px border.
                b.Add(Bk + "TcHmiRectangle", uc, new(x + 246, y + 70, 80, 28), clip: (uc, new(x + 246, y + 70, 74, 20)));
            }
            else
            {
                b.Text(Bk + "TcHmiButton", uc, new(x + 246, y + 56, 76, 40), 14, 40, 18);
            }
        }
        return b.Page();
    }

    private sealed class Builder
    {
        private readonly List<HmiRenderedControl> _controls = [];

        public int Add(string type, int? parent, HmiRect rect, bool scrolls = false, string? hiddenBy = null,
            (int By, HmiRect Visible)? clip = null, HmiRenderedText? text = null, double? fontSize = null)
        {
            var index = _controls.Count;
            var p = parent is { } pi ? _controls[pi] : null;
            var hidden = hiddenBy ?? (p is { Visible: false } ? p.HiddenBy : null);
            int? scrollParent = p is null ? null : p.Scrolls ? p.Index : p.ScrollParentIndex;
            _controls.Add(new HmiRenderedControl(index, null, type, p is null ? 0 : p.Depth + 1, parent, null, rect,
                hidden is null, hidden, clip is not null, clip?.Visible, clip?.By, null, scrolls, scrollParent, null,
                fontSize, text));
            return index;
        }

        /// <summary>A control with a text: <paramref name="need"/> wide in a box with 4 px padding on each side.</summary>
        public int Text(string type, int parent, HmiRect rect, double fontSize, double need, double needHeight,
            string? hiddenBy = null)
        {
            var availableWidth = rect.Width - 8;
            var availableHeight = rect.Height - 8;
            var text = new HmiRenderedText(new string('x', Math.Max(1, (int)(need / (fontSize * 0.55)))),
                need, needHeight, availableWidth, availableHeight,
                Math.Max(0, need - availableWidth), Math.Max(0, needHeight - availableHeight));
            return Add(type, parent, rect, hiddenBy: hiddenBy, text: text, fontSize: fontSize);
        }

        public HmiHarvestPage Page() =>
            new(new HmiViewport(Width, Height, 1, Width, Height), _controls, _controls.Count, false, 0);
    }
}
