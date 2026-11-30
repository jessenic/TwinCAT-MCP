using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>How a preview page is rendered.</summary>
public enum HmiPreviewLook
{
    /// <summary>As the XAE designer shows it: TCHMI_DESIGNER, no triggers, no PLC reads.</summary>
    Designer,

    /// <summary>As the runtime shows it: triggers and bindings run (against the scratch server, under the write guard).</summary>
    Runtime,
}

/// <summary>What a generated preview page shows.</summary>
/// <param name="PageUrl">The page, project-relative ("Pages/Motors.content").</param>
/// <param name="PageMarkup">The page file's markup (used directly for a view).</param>
/// <param name="GlobalIncludes">The framework, control and function includes (import map and script tags), as TE2000 writes them.</param>
/// <param name="ProjectScripts">Project script dependencies from tchmiconfig.json (url, type JavaScript or EsModule).</param>
/// <param name="ServerPort">Designer look only: the server port the designer page's WebSocket is pointed at.</param>
public sealed record HmiPreviewPageRequest(
    string Title,
    string PageUrl,
    string PageMarkup,
    int Width,
    int Height,
    HmiPreviewLook Look,
    string GlobalIncludes,
    IReadOnlyList<(string Url, string Type)> ProjectScripts,
    string? Template = null,
    int? ServerPort = null);

/// <summary>
/// Builds the entry page for previews on a scratch server, where no XAE designer feeds <c>engineering.html</c> with
/// markup (the designer look normally gets the page through the designer domain's <c>CreateEvent</c>). The page is
/// TE2000's own start page template (<c>Properties\Default.tpl</c>: the LiveView_and_Build section for the runtime
/// look, the Designer section for the designer look) with the project's framework includes, and the page to show
/// placed in the body the way the runtime places its startup view:
/// <list type="bullet">
/// <item>a view is the body itself;</item>
/// <item>a content is shown in a region of a generated view (<c>TargetContent</c>);</item>
/// <item>a user control is hosted by a <c>TcHmiUserControlHost</c> of a generated view at its design size.</item>
/// </list>
/// The generated controls' ids start with <see cref="IdPrefix"/>. The file is written into the scratch copy only
/// (<see cref="FileName"/>), never into a real project.
/// </summary>
public static partial class HmiPreviewPageGenerator
{
    public const string IdPrefix = "McpPreview";
    private const string FilePrefix = "mcp-preview-";

    /// <summary>The generated page's file name in the project folder.</summary>
    public static string FileName(string pageUrl, HmiPreviewLook look)
    {
        var safe = new StringBuilder();
        foreach (var c in pageUrl)
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return $"{FilePrefix}{look.ToString().ToLowerInvariant()}-{safe}.html";
    }

    /// <summary>True for a page or host view this generator writes (never applied back from a scratch copy).</summary>
    public static bool IsGeneratedFileName(string name) => name.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The runtime look of a content or user control needs a view to show it in: the runtime only loads views. This is
    /// that view's file name (null for a view, which is loaded itself).
    /// </summary>
    public static string? HostViewFileName(string pageUrl)
    {
        if (pageUrl.EndsWith(".view", StringComparison.OrdinalIgnoreCase))
            return null;
        var runtime = FileName(pageUrl, HmiPreviewLook.Runtime);
        return FilePrefix + "host-" + runtime[(FilePrefix.Length + "runtime-".Length)..^".html".Length] + ".view";
    }

    /// <summary>The view the runtime look loads: the page itself, or <see cref="HostViewFileName"/>.</summary>
    public static string RuntimeViewUrl(string pageUrl) => HostViewFileName(pageUrl) ?? pageUrl.TrimStart('/');

    /// <summary>
    /// The runtime loads its startup view from tchmiconfig.json, whatever the body holds; once it is initialized, this
    /// fixed script shows the requested page instead with the public <c>TcHmi.View.load</c> (the view itself, or the
    /// host view of a content or user control). Only the view URL is filled in, as a JSON string literal.
    /// </summary>
    public static string RuntimeLoader(string pageUrl)
        => "<script>\n(function () {\n" +
           "  var target = " + JsString(RuntimeViewUrl(pageUrl)) + ";\n" +
           "  function show() { TcHmi.View.load(target); }\n" +
           "  function hook() {\n" +
           "    if (typeof TcHmi === 'undefined' || !TcHmi.EventProvider || !TcHmi.View) { setTimeout(hook, 50); return; }\n" +
           "    if (typeof TcHmi.isInitialized === 'function' && TcHmi.isInitialized()) { show(); return; }\n" +
           "    var destroy = TcHmi.EventProvider.register('onInitialized', function () { if (destroy) { destroy(); } show(); });\n" +
           "  }\n" +
           "  hook();\n" +
           "})();\n</script>";

    private static string JsString(string value)
        => System.Text.Json.JsonSerializer.Serialize(value).Replace("</", "<\\/", StringComparison.Ordinal);

    /// <summary>TE2000 14.x's start page template sections, used when the project has no Properties\Default.tpl.</summary>
    public const string BuiltInRuntimeTemplate = """
        <!DOCTYPE html>
        <html lang="en" class="tchmi-html-runtime">
        <head>
          <title>{{TITLE}}</title>
          <meta charset="utf-8">
          <meta name="viewport" content="{{METAVIEWPORT}}">
          {{GLOBAL_JS_INCLUDES}}
        </head>
        <body class="tchmi-body-runtime">
        	{{VIEWLEVEL}}
        </body>
        </html>
        """;

    public const string BuiltInDesignerTemplate = """
        <!DOCTYPE html>
        <html lang="en" class="tchmi-html-designer">
        <head>
          <title>{{TITLE}}</title>
          <meta charset="utf-8">
          <meta name="viewport" content="{{METAVIEWPORT}}">
          <script>
        		TCHMI_ENGINEERING = true;
        		TCHMI_DESIGNER = true;
        		TCHMI_CONFIG_OVERRIDE = {
        			"basePath": "{{BASEURL}}",
        			"tcHmiServer": {
        				"websocketOverwrite": {
        					"host": "{{SERVER_HOST}}",
        					"port": {{SERVER_PORT}}
        				},
        				"websocketIntervalTime": 200
        			}
        		};
        		TCHMI_ENGINEERING_VS_THEME = {{TCHMI_ENGINEERING_VS_THEME}};
          </script>
          {{GLOBAL_JS_INCLUDES}}
        </head>
        <body class="tchmi-body-designer">
        	{{VIEWLEVEL}}
        </body>
        </html>
        """;

    /// <summary>One section of a Default.tpl ("-- Designer --" … "-- /Designer --"), or null.</summary>
    public static string? TemplateSection(string defaultTpl, string section)
    {
        var start = defaultTpl.IndexOf($"-- {section} --", StringComparison.Ordinal);
        var end = defaultTpl.IndexOf($"-- /{section} --", StringComparison.Ordinal);
        if (start < 0 || end < start)
            return null;
        start = defaultTpl.IndexOf('\n', start) + 1;
        return defaultTpl[start..end].Trim('\r', '\n');
    }

    /// <summary>
    /// The global includes of an engineering.html: the import map and every external script tag in the head, in
    /// order (inline scripts are the designer's own settings and are left out).
    /// </summary>
    public static string ExtractGlobalIncludes(string engineeringHtml)
    {
        var headEnd = engineeringHtml.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        var head = headEnd < 0 ? engineeringHtml : engineeringHtml[..headEnd];
        var builder = new StringBuilder();
        foreach (Match match in ScriptTag().Matches(head))
        {
            var tag = match.Value;
            var open = tag[..(tag.IndexOf('>') + 1)];
            if (open.Contains("importmap", StringComparison.OrdinalIgnoreCase) || SrcAttribute().IsMatch(open))
                builder.Append(tag).Append('\n');
        }
        return builder.ToString().TrimEnd('\n');
    }

    /// <summary>The script sources an include block already loads.</summary>
    public static IReadOnlySet<string> ScriptSources(string includes)
        => SrcAttribute().Matches(includes).Select(m => WebUtility.HtmlDecode(m.Groups["v"].Value).TrimStart('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string Generate(HmiPreviewPageRequest request)
    {
        var section = request.Look == HmiPreviewLook.Runtime ? "LiveView_and_Build" : "Designer";
        var template = (request.Template is { } tpl ? TemplateSection(tpl, section) : null)
                       ?? (request.Look == HmiPreviewLook.Runtime ? BuiltInRuntimeTemplate : BuiltInDesignerTemplate);

        var includes = new StringBuilder();
        if (request.Look == HmiPreviewLook.Designer)
            includes.Append("<script>TCHMI_TARGET_PARTIAL = ").Append(JsString(request.PageUrl.TrimStart('/'))).Append(";</script>\n");
        includes.Append(request.GlobalIncludes);
        var loaded = ScriptSources(request.GlobalIncludes);
        foreach (var (url, type) in request.ProjectScripts)
        {
            if (loaded.Contains(url.TrimStart('/')))
                continue;
            var src = "/" + string.Join('/', url.TrimStart('/').Split('/').Select(Uri.EscapeDataString));
            includes.Append('\n').Append(type.Equals("EsModule", StringComparison.OrdinalIgnoreCase)
                ? $"<script src=\"{src}\" type=\"module\"></script>"
                : $"<script src=\"{src}\" defer=\"\"></script>");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TITLE"] = WebUtility.HtmlEncode(request.Title),
            ["METAVIEWPORT"] = "width=device-width",
            ["GLOBAL_JS_INCLUDES"] = includes.ToString(),
            ["VIEWLEVEL"] = request.Look == HmiPreviewLook.Runtime ? ViewLevel(request) + "\n" + RuntimeLoader(request.PageUrl) : request.PageMarkup.Trim(),
            ["BASEURL"] = "Beckhoff.TwinCAT.HMI.Framework",
            ["SERVER_HOST"] = "127.0.0.1",
            ["SERVER_PORT"] = (request.ServerPort ?? 0).ToString(CultureInfo.InvariantCulture),
            ["TCHMI_ENGINEERING_VS_THEME"] = "{}",
            ["YEAR"] = DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture),
            ["COMPANYNAME"] = "",
            ["COMPANYWEBSITE"] = "",
            ["VERSION"] = "preview",
            ["DATE"] = "",
            ["TIME"] = "",
        };
        var page = Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : "");
        // The runtime template's manifest and favicon links are not needed for a screenshot and would only add 404s.
        page = ManifestLink().Replace(page, "");
        return page.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>The body markup that shows the page the way the runtime would.</summary>
    public static string ViewLevel(HmiPreviewPageRequest request)
    {
        var url = request.PageUrl.TrimStart('/');
        if (url.EndsWith(".view", StringComparison.OrdinalIgnoreCase))
            return request.PageMarkup.Trim();
        var width = request.Width.ToString(CultureInfo.InvariantCulture);
        var height = request.Height.ToString(CultureInfo.InvariantCulture);
        var encoded = WebUtility.HtmlEncode(url);
        var inner = url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase)
            ? $"<div id=\"{IdPrefix}Host\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-left=\"0\" data-tchmi-top=\"0\" " +
              $"data-tchmi-width=\"{width}\" data-tchmi-height=\"{height}\" data-tchmi-target-user-control=\"{encoded}\"></div>"
            : $"<div id=\"{IdPrefix}Region\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-left=\"0\" data-tchmi-top=\"0\" " +
              $"data-tchmi-width=\"{width}\" data-tchmi-height=\"{height}\" data-tchmi-target-content=\"{encoded}\"></div>";
        return $"<div id=\"{IdPrefix}View\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\" data-tchmi-top=\"0\" data-tchmi-left=\"0\" " +
               $"data-tchmi-width=\"{width}\" data-tchmi-height=\"{height}\">\n{inner}\n</div>";
    }

    [GeneratedRegex(@"<script\b[^>]*>.*?</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTag();

    [GeneratedRegex("\\bsrc\\s*=\\s*\"(?<v>[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SrcAttribute();

    [GeneratedRegex(@"\{\{([A-Z_]+)\}\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"[ \t]*<link rel=""(?:manifest|icon)""[^>]*>\r?\n?")]
    private static partial Regex ManifestLink();
}
