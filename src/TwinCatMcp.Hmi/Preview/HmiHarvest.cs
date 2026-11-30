using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>
/// Reads the layout of a rendered TcHmi page: a JavaScript expression evaluated in the page (CDP
/// <c>Runtime.evaluate</c>) and the parser for the JSON it returns.
/// <para>
/// TcHmi keeps the markup element of each control as the control's DOM element (ControlManager passes the original
/// element to the control constructor and only clones it for the designer), so <c>[data-tchmi-type]</c> finds every
/// control with its id, including the ones inside user controls.
/// </para>
/// <para>
/// Text is measured on the element the control's template renders it into, learned from the Template.html and
/// script sources of Beckhoff.TwinCAT.HMI.Controls 14.5 and Framework 14.4: the button's
/// <c>-template-content-text</c> span (nowrap, width 100 %, also used by TcHmiToggleButton, which has no template of
/// its own), the textblock's <c>-template-text-container</c> (a shrink-to-fit grid item, so its own scroll size never
/// shows overflow; the control's inner box is the limit), the checkbox label div the script appends (also used by
/// the toggle switch and radio button, which reuse the checkbox template), the combobox's select content, and the
/// input elements of TcHmiInput, TcHmiNumericInput and TcHmiTextbox (an input, or a textarea when multiline).
/// The available room is the text element's client box cut at the control's inner box, because the control
/// element itself clips (most Beckhoff controls set overflow hidden).
/// </para>
/// <para>
/// The script only reads: computed styles, layout rects and scroll sizes, all memoised so ancestors shared by
/// hundreds of controls are styled once (one forced layout for the whole page). It never writes to the DOM, so the
/// page and its bindings are left exactly as they were.
/// </para>
/// </summary>
public static class HmiHarvest
{
    /// <summary>Version of the JSON shape; bump it when <see cref="Script"/> changes what it returns.</summary>
    public const int Version = 1;

    /// <summary>
    /// The expression to evaluate. It returns the harvest as a JSON string (cheaper over CDP than a by-value object
    /// tree): parse it with <see cref="ParsePage(string)"/>.
    /// </summary>
    public const string Script = """
        (() => {
          'use strict';
          const t0 = performance.now();
          const MAX_TEXT = 200, MAX_CONTROLS = 5000;
          const TEXT_SELECTOR = [
            '.TcHmi_Controls_Beckhoff_TcHmiButton-template-content-text',
            '.tchmi-button-template-content-text',
            '.TcHmi_Controls_Beckhoff_TcHmiTextblock-template-text-container',
            '.tchmi-textblock-template-text-container',
            '.TcHmi_Controls_Beckhoff_TcHmiCheckbox-label',
            '.TcHmi_Controls_Beckhoff_TcHmiCombobox-template-select-content',
            '.tchmi-combobox-template-select-content',
            'input.TcHmi_Controls_Beckhoff_TcHmiInput-template-input',
            'input.TcHmi_Controls_Beckhoff_TcHmiNumericInput-template-input',
            '.TcHmi_Controls_Beckhoff_TcHmiTextbox-template-input',
            '.tchmi-textbox-template-input'
          ].join(',');
          const all = document.querySelectorAll('[data-tchmi-type]');
          const els = Array.prototype.slice.call(all, 0, MAX_CONTROLS);
          const indexOf = new Map();
          els.forEach((e, i) => indexOf.set(e, i));
          const styles = new Map();
          const style = e => { let s = styles.get(e); if (!s) { s = getComputedStyle(e); styles.set(e, s); } return s; };
          const r1 = v => Math.round(v * 10) / 10;
          const isElement = e => !!e && e.nodeType === 1;

          // display none anywhere up the chain, or opacity 0 anywhere up the chain (opacity is not inherited).
          const hiddenMemo = new Map();
          const hiddenUp = e => {
            if (!isElement(e)) return null;
            if (hiddenMemo.has(e)) return hiddenMemo.get(e);
            const s = style(e);
            const reason = s.display === 'none' ? 'display' : parseFloat(s.opacity) === 0 ? 'opacity' : hiddenUp(e.parentElement);
            hiddenMemo.set(e, reason);
            return reason;
          };

          // Clip box that ancestors with overflow hidden or clip impose on e's descendants, per side with the element
          // that sets it. Scroll containers are left out: content scrolled away can still be reached.
          const clipMemo = new Map();
          const clipOf = e => {
            if (!isElement(e) || e === document.documentElement) return null;
            if (clipMemo.has(e)) return clipMemo.get(e);
            let c = clipOf(e.parentElement);
            const s = style(e);
            const cx = s.overflowX === 'hidden' || s.overflowX === 'clip';
            const cy = s.overflowY === 'hidden' || s.overflowY === 'clip';
            if ((cx || cy) && s.display !== 'inline' && s.display !== 'contents') {
              const r = e.getBoundingClientRect();
              const l = r.left + e.clientLeft, t = r.top + e.clientTop;
              c = c ? Object.assign({}, c) : { l: -Infinity, t: -Infinity, r: Infinity, b: Infinity, lb: null, tb: null, rb: null, bb: null };
              if (cx && l > c.l) { c.l = l; c.lb = e; }
              if (cx && l + e.clientWidth < c.r) { c.r = l + e.clientWidth; c.rb = e; }
              if (cy && t > c.t) { c.t = t; c.tb = e; }
              if (cy && t + e.clientHeight < c.b) { c.b = t + e.clientHeight; c.bb = e; }
            }
            clipMemo.set(e, c);
            return c;
          };
          const ownerOf = e => { while (e && !indexOf.has(e)) e = e.parentElement; return e ? indexOf.get(e) : null; };

          // The element each control renders its text into, found with one query for the whole page.
          const textOf = new Map();
          document.querySelectorAll(TEXT_SELECTOR).forEach(t => {
            const owner = t.closest('[data-tchmi-type]');
            if (owner && indexOf.has(owner) && !textOf.has(owner)) textOf.set(owner, t);
          });

          const out = new Array(els.length);
          els.forEach((e, i) => {
            let p = e.parentElement;
            while (p && !indexOf.has(p)) p = p.parentElement;
            const parent = p ? indexOf.get(p) : null;
            const pc = parent === null ? null : out[parent];
            const r = e.getBoundingClientRect();
            const s = style(e);
            const hiddenBy = hiddenUp(e) || (s.visibility !== 'visible' ? 'visibility' : null);
            const scrolls = /auto|scroll|overlay/.test(s.overflowX + ' ' + s.overflowY);

            let clipped = false, visibleRect = null, clippedBy = null;
            const c = clipOf(e.parentElement);
            if (c) {
              const vl = Math.max(r.left, c.l), vt = Math.max(r.top, c.t), vr = Math.min(r.right, c.r), vb = Math.min(r.bottom, c.b);
              const cut = [[vl - r.left, c.lb], [vt - r.top, c.tb], [r.right - vr, c.rb], [r.bottom - vb, c.bb]]
                .filter(x => x[0] > 0.5).sort((a, b) => b[0] - a[0]);
              if (cut.length) {
                clipped = true;
                visibleRect = { x: r1(vl), y: r1(vt), width: r1(Math.max(0, vr - vl)), height: r1(Math.max(0, vb - vt)) };
                clippedBy = ownerOf(cut[0][1]);
              }
            }

            let text = null, fontSize = parseFloat(s.fontSize);
            const t = textOf.get(e);
            if (t && t.getClientRects().length) {
              const isInput = t.tagName === 'INPUT' || t.tagName === 'TEXTAREA';
              // TcHmiPasswordInput renders into the TcHmiInput template's input with type=password: measure it,
              // but never return what was typed.
              const secret = isInput && String(t.type).toLowerCase() === 'password';
              let value = (isInput ? t.value : t.textContent) || '';
              value = value.replace(/\s+/g, ' ').trim();
              if (secret && value) value = '••••';
              // Cut on code points, and replace lone surrogates: System.Text.Json cannot read half an emoji.
              if (typeof value.toWellFormed === 'function') value = value.toWellFormed();
              if (value.length > MAX_TEXT) {
                const points = Array.from(value.slice(0, 2 * MAX_TEXT));
                if (points.length > MAX_TEXT || value.length > 2 * MAX_TEXT) value = points.slice(0, MAX_TEXT - 1).join('') + '…';
              }
              const tr = t.getBoundingClientRect();
              const il = r.left + e.clientLeft, it = r.top + e.clientTop;
              const ir = il + e.clientWidth, ib = it + e.clientHeight;
              const cl = tr.left + t.clientLeft, ct = tr.top + t.clientTop;
              const availRight = Math.min(cl + t.clientWidth, ir), availBottom = Math.min(ct + t.clientHeight, ib);
              const availLeft = Math.max(cl, il), availTop = Math.max(ct, it);
              text = {
                value: value,
                scrollWidth: t.scrollWidth,
                scrollHeight: t.scrollHeight,
                availableWidth: r1(Math.max(0, availRight - availLeft)),
                availableHeight: r1(Math.max(0, availBottom - availTop)),
                overflowX: value ? r1(Math.max(0, cl + t.scrollWidth - availRight, availLeft - cl)) : 0,
                overflowY: value ? r1(Math.max(0, ct + t.scrollHeight - availBottom, availTop - ct)) : 0
              };
              fontSize = parseFloat(style(t).fontSize);
            }

            const z = parseInt(s.zIndex, 10);
            out[i] = {
              index: i,
              id: e.id || null,
              type: e.getAttribute('data-tchmi-type'),
              depth: pc ? pc.depth + 1 : 0,
              parent: parent,
              parentId: pc ? pc.id : null,
              rect: { x: r1(r.left), y: r1(r.top), width: r1(r.width), height: r1(r.height) },
              visible: !hiddenBy,
              hiddenBy: hiddenBy,
              clipped: clipped,
              visibleRect: visibleRect,
              clippedBy: clippedBy,
              clippedById: clippedBy === null ? null : (els[clippedBy].id || null),
              scrolls: scrolls,
              scrollParent: pc ? (pc.scrolls ? parent : pc.scrollParent) : null,
              zIndex: isNaN(z) ? null : z,
              fontSize: isNaN(fontSize) ? null : fontSize,
              text: text
            };
          });

          const root = document.documentElement, se = document.scrollingElement || root;
          return JSON.stringify({
            version: 1,
            viewport: { width: root.clientWidth, height: root.clientHeight, devicePixelRatio: window.devicePixelRatio || 1 },
            document: { scrollWidth: se.scrollWidth, scrollHeight: se.scrollHeight, scrollX: window.scrollX, scrollY: window.scrollY },
            elementCount: all.length,
            truncated: all.length > els.length,
            durationMs: r1(performance.now() - t0),
            controls: out
          });
        })()
        """;

    /// <summary>Parses the string <see cref="Script"/> returns.</summary>
    public static HmiHarvestPage ParsePage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParsePage(doc.RootElement);
    }

    /// <summary>Parses the harvest object (or a JSON string holding it, as a CDP result value is).</summary>
    public static HmiHarvestPage ParsePage(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.String)
            return ParsePage(root.GetString()!);
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException($"A layout harvest is a JSON object, not {root.ValueKind}.");

        var viewport = root.TryGetProperty("viewport", out var v) ? v : default;
        var document = root.TryGetProperty("document", out var d) ? d : default;
        var controls = Parse(root);
        return new HmiHarvestPage(
            new HmiViewport(
                Number(viewport, "width") ?? 0,
                Number(viewport, "height") ?? 0,
                Number(viewport, "devicePixelRatio") ?? 1,
                Number(document, "scrollWidth") ?? 0,
                Number(document, "scrollHeight") ?? 0,
                Number(document, "scrollX") ?? 0,
                Number(document, "scrollY") ?? 0),
            controls,
            (int)(Number(root, "elementCount") ?? controls.Count),
            Bool(root, "truncated"),
            Number(root, "durationMs") ?? 0);
    }

    /// <summary>The controls of a harvest (the whole object, its <c>controls</c> array, or a JSON string of either).</summary>
    public static IReadOnlyList<HmiRenderedControl> Parse(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.String)
        {
            using var doc = JsonDocument.Parse(root.GetString()!);
            return Parse(doc.RootElement);
        }
        var array = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("controls", out var c) ? c : root;
        if (array.ValueKind != JsonValueKind.Array)
            throw new FormatException("A layout harvest needs a controls array.");

        var list = new List<HmiRenderedControl>(array.GetArrayLength());
        foreach (var e in array.EnumerateArray())
        {
            // The page decides what the script returns; an entry that is not an object is not a control.
            if (e.ValueKind != JsonValueKind.Object)
                continue;
            var index = (int)(Number(e, "index") ?? list.Count);
            list.Add(new HmiRenderedControl(
                index,
                String(e, "id"),
                String(e, "type") ?? "",
                (int)(Number(e, "depth") ?? 0),
                Int(e, "parent"),
                String(e, "parentId"),
                Rect(e, "rect") ?? default,
                !e.TryGetProperty("visible", out var vis) || vis.ValueKind != JsonValueKind.False,
                String(e, "hiddenBy"),
                Bool(e, "clipped"),
                Rect(e, "visibleRect"),
                Int(e, "clippedBy"),
                String(e, "clippedById"),
                Bool(e, "scrolls"),
                Int(e, "scrollParent"),
                Int(e, "zIndex"),
                Number(e, "fontSize"),
                e.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.Object
                    ? new HmiRenderedText(
                        String(t, "value") ?? "",
                        Number(t, "scrollWidth") ?? 0,
                        Number(t, "scrollHeight") ?? 0,
                        Number(t, "availableWidth") ?? 0,
                        Number(t, "availableHeight") ?? 0,
                        Number(t, "overflowX") ?? 0,
                        Number(t, "overflowY") ?? 0)
                    : null));
        }
        return list;
    }

    /// <summary>
    /// Writes a harvest back in the shape <see cref="Script"/> returns, so captured or hand-made pages can be stored
    /// as fixtures and read with <see cref="ParsePage(string)"/>.
    /// </summary>
    public static string ToJson(HmiHarvestPage page, bool indented = true)
    {
        static JsonObject? RectNode(HmiRect? r) => r is { } x
            ? new JsonObject { ["x"] = x.X, ["y"] = x.Y, ["width"] = x.Width, ["height"] = x.Height }
            : null;

        var controls = new JsonArray();
        foreach (var c in page.Controls)
        {
            controls.Add(new JsonObject
            {
                ["index"] = c.Index,
                ["id"] = c.Id,
                ["type"] = c.Type,
                ["depth"] = c.Depth,
                ["parent"] = c.ParentIndex,
                ["parentId"] = c.ParentId,
                ["rect"] = RectNode(c.Bounds),
                ["visible"] = c.Visible,
                ["hiddenBy"] = c.HiddenBy,
                ["clipped"] = c.Clipped,
                ["visibleRect"] = RectNode(c.VisibleBounds),
                ["clippedBy"] = c.ClippedByIndex,
                ["clippedById"] = c.ClippedById,
                ["scrolls"] = c.Scrolls,
                ["scrollParent"] = c.ScrollParentIndex,
                ["zIndex"] = c.ZIndex,
                ["fontSize"] = c.FontSize,
                ["text"] = c.Text is { } t
                    ? new JsonObject
                    {
                        ["value"] = t.Value,
                        ["scrollWidth"] = t.ScrollWidth,
                        ["scrollHeight"] = t.ScrollHeight,
                        ["availableWidth"] = t.AvailableWidth,
                        ["availableHeight"] = t.AvailableHeight,
                        ["overflowX"] = t.OverflowX,
                        ["overflowY"] = t.OverflowY,
                    }
                    : null,
            });
        }

        var v = page.Viewport;
        var root = new JsonObject
        {
            ["version"] = Version,
            ["viewport"] = new JsonObject { ["width"] = v.Width, ["height"] = v.Height, ["devicePixelRatio"] = v.DevicePixelRatio },
            ["document"] = new JsonObject { ["scrollWidth"] = v.ScrollWidth, ["scrollHeight"] = v.ScrollHeight, ["scrollX"] = v.ScrollX, ["scrollY"] = v.ScrollY },
            ["elementCount"] = page.ElementCount,
            ["truncated"] = page.Truncated,
            ["durationMs"] = page.DurationMs,
            ["controls"] = controls,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
    }

    private static string? String(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return p.GetString();
        }
        catch (InvalidOperationException)
        {
            // A lone surrogate (page text holding half an emoji): JSON.stringify writes it as an escape that
            // System.Text.Json will not decode. Decode it by hand and put U+FFFD in its place.
            return DecodeLenient(p.GetRawText());
        }
    }

    private static string DecodeLenient(string quoted)
    {
        var s = quoted.Length >= 2 ? quoted[1..^1] : quoted;
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length)
            {
                sb.Append(s[i]);
                continue;
            }
            var esc = s[++i];
            switch (esc)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u' when i + 4 < s.Length
                              && int.TryParse(s.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code):
                    sb.Append((char)code);
                    i += 4;
                    break;
                default: sb.Append(esc); break;
            }
        }
        for (var i = 0; i < sb.Length; i++)
        {
            if (char.IsHighSurrogate(sb[i]) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1]))
                i++;
            else if (char.IsSurrogate(sb[i]))
                sb[i] = '�';
        }
        return sb.ToString();
    }

    // Non-finite values ("NaN", "Infinity", 1e400) cannot come from the script (JSON.stringify writes null for
    // them) and would poison every comparison and the overlay's drawing calls, so they read as missing.
    private static double? Number(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p))
            return null;
        double? value = p.ValueKind switch
        {
            JsonValueKind.Number => p.GetDouble(),
            JsonValueKind.String when double.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) => x,
            _ => null,
        };
        return value is { } v && double.IsFinite(v) ? v : null;
    }

    private static int? Int(JsonElement e, string name) => Number(e, name) is { } x ? (int)x : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static HmiRect? Rect(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var r) || r.ValueKind != JsonValueKind.Object)
            return null;
        return new HmiRect(Number(r, "x") ?? 0, Number(r, "y") ?? 0, Number(r, "width") ?? 0, Number(r, "height") ?? 0);
    }
}
