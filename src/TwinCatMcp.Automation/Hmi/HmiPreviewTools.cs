using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// The visual loop for TwinCAT HMI pages: a page rendered by the project's running engineering server in a pooled
/// headless Edge, under the preview write guard (<see cref="HmiPreviewGuard"/>) and the loopback-only network rule.
/// The browser never gets input events, and the only scripts run in a page are the guard, the layout harvest and
/// the fixed inspection templates below; nothing an agent passes is evaluated as JavaScript.
/// </summary>
[McpServerToolType]
public static partial class HmiPreviewTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string ProjectDescription =
        "HMI project: a .sln, .hmiproj or folder path, or the HMI project name. Omit to use the solution attached in XAE, else the server's project folder.";

    private const string PageDescription =
        "Page to render: a view, content or user control by project-relative path, e.g. 'Desktop.view', 'Pages/Overview.content', 'Controls/Motor.usercontrol'.";

    /// <summary>TcHmi's socket is up and the number of rendered controls has stopped changing.</summary>
    private const string ReadyExpression =
        "(typeof TcHmi !== 'undefined' && TcHmi.Server && TcHmi.Server.isWebsocketReady && TcHmi.Server.isWebsocketReady())"
        + " && document.querySelectorAll('[data-tchmi-type]').length > 0"
        + " ? document.querySelectorAll('[data-tchmi-type]').length : false";

    private const int MaxListed = 300;

    [McpServerTool(Name = "get_hmi_preview_url"), Description(
        "URL of a TwinCAT HMI page on the project's running engineering server (engineering.html?TargetPartial=<page>), for the user's own " +
        "browser or the built-in browser. That browser is NOT guarded: a page there reads and writes the PLC like the real HMI. The result " +
        "lists the page's triggers that may write when it loads (onAttached, onInitialized, symbol-change events with WriteToSymbol, " +
        "functions or JavaScript). Use screenshot_hmi_page for a guarded, headless look.")]
    public static async Task<string> GetHmiPreviewUrl(PlcProjectIndex index, XaeShellSession session,
        [Description(PageDescription + " Defaults to the startup view.")] string? page = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var target = await ResolveTargetAsync(index, session, project, page, requireServer: false, cancellationToken);
        return Serialize(new
        {
            target.Page,
            target.Url,
            target.Context.Mode,
            Server = target.Context.Server is { } s ? new { s.Endpoint, s.ProcessId, XaeProcessId = s.ParentProcessId, s.Listening } : null,
            Guarded = false,
            Warning = "A plain browser is unguarded: what the page writes on load or on a click reaches the PLC through the engineering server. " +
                      "In the designer look (engineering.html) TcHmi registers no triggers, but code-behind and user interaction still run.",
            StartupWriteTriggers = StartupWriteTriggers(target.Document) is { Count: > 0 } triggers ? triggers : null,
            Warnings = target.Warnings.Count > 0 ? target.Warnings : null,
        });
    }

    [McpServerTool(Name = "screenshot_hmi_page"), Description(
        "Renders a TwinCAT HMI page (view, content or user control) through the project's running engineering server in a headless browser " +
        "and returns the PNG plus layout findings, like render_visualization. The page is shown in the designer look (engineering.html): " +
        "layout, texts and styles as in the XAE designer, without live values and without triggers. With annotated=true (default) every " +
        "visible control is outlined and numbered; numbers match 'Items', controls with findings are red. Findings: TEXT_OVERFLOW, OVERLAP " +
        "(siblings), OUTSIDE_PARENT, OUTSIDE_VIEWPORT, ZERO_SIZE, SMALL_TOUCH_TARGET (under 32 px), HIDDEN_BY_CLIP. Also returns console " +
        "errors, failed requests and 'BlockedWrites': every write or server call the page tried, which the write guard dropped (expected " +
        "empty). Disk edits to a page show on the next call without a build. Needs the project open in an XAE (Mode Ide or IdeElsewhere), or a scratch server (project='scratch:<id>' from " +
        "start_hmi_scratch_server, where look='runtime' is the default and shows triggers and live bindings without a PLC). " +
        "The browser stays warm for 10 minutes; a page whose project files did not change since the last shot is not reloaded, so repeated " +
        "shots take well under 2 s.")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task<CallToolResult> ScreenshotHmiPage(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        HmiPreviewBrowser browser,
        [Description(PageDescription)] string page,
        [Description("Viewport width in CSS pixels; defaults to the page's own size, else the view's design resolution.")] int? width = null,
        [Description("Viewport height in CSS pixels; defaults like width.")] int? height = null,
        [Description("Device scale of the image, 0.25 to 4.")] double scale = 1,
        [Description("Return the numbered layout image (true) or the plain screenshot (false).")] bool annotated = true,
        [Description("Capture only this control (by id) with a small margin; the image is not annotated then.")] string? control = null,
        [Description("Capture the whole scrollable document instead of the viewport; not annotated.")] bool fullPage = false,
        [Description("How long to wait for the page to settle, in milliseconds (1000 to 60000).")] int waitMs = 15000,
        [Description("Lift the write guard (monitor mode: writes reach the PLC and are only recorded). Needs Safety:AllowAdsWrites; audited.")] bool allowPreviewWrites = false,
        [Description("Reload the page even when no project file changed since the last shot (after unsaved edits in the XAE designer).")] bool reload = false,
        [Description("Folder for the PNGs and the layout JSON; a new temporary folder when omitted.")] string? outputDirectory = null,
        [Description(LookDescription)] string? look = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        if (scale is < 0.25 or > 4 || double.IsNaN(scale))
            throw new ArgumentException("scale must be 0.25 to 4.");
        if (waitMs is < 1000 or > 60000)
            throw new ArgumentException("waitMs must be 1000 to 60000.");
        var total = Stopwatch.StartNew();
        var target = await ResolveTargetAsync(index, session, project, page, requireServer: true, cancellationToken);
        var viewport = Viewport(target, width, height, scale);
        target = PrepareLook(target, look, viewport, out var chosenLook);
        Check(safety, target, allowPreviewWrites);

        await using var rendered = await RenderAsync(browser, target, viewport, allowPreviewWrites, waitMs, cancellationToken, reload);
        var p = rendered.Page;
        var harvest = rendered.Harvest;
        var findings = HmiLayoutAnalyzer.Analyze(harvest.Controls, harvest.Viewport);

        PreviewRect? clip = null;
        if (control is not null)
        {
            var c = harvest.Controls.FirstOrDefault(x => string.Equals(x.Id, control, StringComparison.Ordinal))
                ?? harvest.Controls.FirstOrDefault(x => string.Equals(x.Id, control, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No control '{control}' is rendered on {target.Page}.");
            const double margin = 8;
            var x0 = Math.Max(0, c.Bounds.X + harvest.Viewport.ScrollX - margin);
            var y0 = Math.Max(0, c.Bounds.Y + harvest.Viewport.ScrollY - margin);
            clip = new PreviewRect(x0, y0, Math.Max(1, c.Bounds.Width + 2 * margin), Math.Max(1, c.Bounds.Height + 2 * margin));
        }
        var png = await p.CaptureScreenshotAsync(clip, fullPage && clip is null, TimeSpan.FromSeconds(30), cancellationToken);
        var report = await HmiPreviewGuard.ReadReportAsync(p, cancellationToken);

        var output = outputDirectory ?? Path.Combine(Path.GetTempPath(), "TwinCatMcp", "hmi-preview",
            $"{SafeName(target.Page)}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        Directory.CreateDirectory(output);
        var imagePath = Path.Combine(output, "page.png");
        await File.WriteAllBytesAsync(imagePath, png, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(output, "layout.json"), HmiHarvest.ToJson(harvest), cancellationToken);

        var overlay = HmiLayoutOverlay.Draw(png, harvest.Controls, findings, viewport.DeviceScale);
        string? annotatedPath = null;
        var drawOverlay = annotated && clip is null && !fullPage;
        if (drawOverlay)
        {
            annotatedPath = Path.Combine(output, "annotated.png");
            await File.WriteAllBytesAsync(annotatedPath, overlay.Png, cancellationToken);
        }

        var (pngWidth, pngHeight) = PngSize(png);
        var notes = new List<string>(target.Warnings);
        if (!rendered.Settled)
            notes.Add($"The page did not settle within {waitMs} ms (TcHmi socket not ready or controls still appearing); the image may be incomplete.");
        if (harvest.Truncated)
            notes.Add($"The page has {harvest.ElementCount} controls; only the first {harvest.Controls.Count} were measured.");
        if (fullPage && (pngHeight + 1 < harvest.Viewport.ScrollHeight * viewport.DeviceScale || pngWidth + 1 < harvest.Viewport.ScrollWidth * viewport.DeviceScale))
            notes.Add($"The full-page image was cut to {pngWidth}x{pngHeight} px (capture limit).");
        if (annotated && !drawOverlay)
            notes.Add("Annotation is drawn on viewport shots only; this image is plain.");
        if (allowPreviewWrites)
            notes.Add("The write guard was in monitor mode: the page's writes reached the server and are listed in BlockedWrites with Passed=true.");

        var summary = new
        {
            target.Page,
            target.Url,
            target.Context.Mode,
            Look = chosenLook.ToString(),
            Viewport = viewport.ToString(),
            ImageSize = $"{pngWidth}x{pngHeight}",
            Settled = rendered.Settled,
            Controls = harvest.ElementCount,
            TimingMs = new { Total = total.ElapsedMilliseconds, NavigateMs = rendered.Reused ? (long?)null : rendered.NavigateMs, SettleMs = rendered.Reused ? (long?)null : rendered.SettleMs, Cold = rendered.Cold ? true : (bool?)null, Reused = rendered.Reused ? true : (bool?)null },
            Image = imagePath,
            AnnotatedImage = annotatedPath,
            Findings = findings.Select(f => $"{f.Code} {string.Join(" / ", f.ControlIds.Select((id, i) => $"#{Number(overlay, f.ControlIndexes.ElementAtOrDefault(i))} {id}"))}: {f.Message}").ToList() is { Count: > 0 } list ? list : null,
            Items = overlay.Items.Take(MaxListed).Select(i => $"{i.Number} {i.Id} {i.Type} {string.Join(",", i.Bounds)}{(i.Codes.Count > 0 ? " [" + string.Join(",", i.Codes) + "]" : "")}"),
            ItemsTruncated = overlay.Items.Count > MaxListed ? overlay.Items.Count : (int?)null,
            Guard = new { Mode = report.BlockWrites ? "block" : "monitor", report.AllowedFrames, Blocked = report.BlockedRequests },
            BlockedWrites = report.Blocked.Take(50).Select(DescribeBlocked).ToList() is { Count: > 0 } blocked ? blocked : null,
            Console = ConsoleSummary(p),
            FailedRequests = p.FailedRequests.Take(30).Select(r => $"{(r.Status?.ToString(CultureInfo.InvariantCulture) ?? r.ErrorText)} {r.Url}").ToList() is { Count: > 0 } failed ? failed : null,
            RefusedRequests = p.BlockedRequests.Take(30).Select(r => $"{r.Url}: {r.Reason}").ToList() is { Count: > 0 } refused ? refused : null,
            Notes = notes.Count > 0 ? notes : null,
        };
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = JsonSerializer.Serialize(summary, Json) },
                ImageContentBlock.FromBytes(drawOverlay ? overlay.Png : png, "image/png"),
            ],
        };
    }

    [McpServerTool(Name = "inspect_hmi_preview"), Description(
        "Read-only questions to a rendered TwinCAT HMI page (same rendering and guard as screenshot_hmi_page), when the image alone does not " +
        "explain something. controlIds with properties reads control properties through their getters (property names as in " +
        "describe_hmi_control_type, e.g. Text, IsEnabled, Visibility; checked against the control's type), styles reads computed CSS " +
        "(e.g. font-size, color), and include adds 'controls' (every rendered control with bounds and text), 'console', 'network' and " +
        "'guard' (allowed and blocked server traffic). No free JavaScript is accepted.")]
    public static async Task<string> InspectHmiPreview(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        HmiPreviewBrowser browser,
        [Description(PageDescription)] string page,
        [Description("Control ids to inspect.")] string[]? controlIds = null,
        [Description("Property names to read on each control, e.g. ['Text','IsEnabled'].")] string[]? properties = null,
        [Description("Computed CSS properties to read on each control element, e.g. ['font-size','color'].")] string[]? styles = null,
        [Description("Extra sections: 'controls', 'console', 'network', 'guard'.")] string[]? include = null,
        [Description("Viewport width in CSS pixels; defaults to the page's own size.")] int? width = null,
        [Description("Viewport height in CSS pixels.")] int? height = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var sections = new HashSet<string>(include ?? [], StringComparer.OrdinalIgnoreCase);
        var unknown = sections.Except(["controls", "console", "network", "guard"], StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException($"Unknown include section(s): {string.Join(", ", unknown)}. Use controls, console, network or guard.");
        var ids = (controlIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count > 50)
            throw new ArgumentException("Inspect at most 50 controls at once.");
        if (ids.Count == 0 && ((properties?.Length ?? 0) > 0 || (styles?.Length ?? 0) > 0))
            throw new ArgumentException("properties and styles need controlIds.");
        foreach (var style in styles ?? [])
        {
            if (!CssPropertyPattern().IsMatch(style))
                throw new ArgumentException($"'{style}' is not a CSS property name.");
        }

        var target = await ResolveTargetAsync(index, session, project, page, requireServer: true, cancellationToken);
        var viewport = Viewport(target, width, height, 1);
        Check(safety, target, allowWrites: false);
        await using var rendered = await RenderAsync(browser, target, viewport, allowWrites: false, waitMs: 15000, cancellationToken);
        var p = rendered.Page;

        List<object>? controls = null;
        if (ids.Count > 0)
        {
            // Step 1: the type of each control as the framework created it, so property names can be checked
            // against that type's description before any getter is called.
            var types = await p.EvaluateAsync(TypesTemplate.Replace("__ARGS__", JsonSerializer.Serialize(ids), StringComparison.Ordinal), TimeSpan.FromSeconds(10), cancellationToken);
            var workspace = HmiWorkspace.Load(target.Context.Project.HmiprojPath);
            var requests = new List<object>();
            var problems = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var type = types.TryGetProperty(id, out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var getters = new List<string[]>();
                var notes = problems[id] = [];
                if (type is null)
                    notes.Add("not rendered on this page");
                else if ((properties?.Length ?? 0) > 0)
                {
                    var description = workspace.Catalog.Describe(type);
                    foreach (var name in properties!)
                    {
                        var attribute = description?.FindAttribute(name);
                        if (attribute?.PropertyName is not { Length: > 0 } property || !GetterPattern().IsMatch(property))
                            notes.Add($"{type[(type.LastIndexOf('.') + 1)..]} has no property '{name}'");
                        else
                            getters.Add([name, "get" + property]);
                    }
                }
                requests.Add(new { id, getters, styles = styles ?? [] });
            }

            // Step 2: getters by validated name and computed styles, nothing else.
            var values = await p.EvaluateAsync(ReadTemplate.Replace("__ARGS__", JsonSerializer.Serialize(requests), StringComparison.Ordinal), TimeSpan.FromSeconds(10), cancellationToken);
            controls = ids.Select(id =>
            {
                var v = values.TryGetProperty(id, out var e) ? e : default;
                return (object)new
                {
                    Id = id,
                    Type = types.TryGetProperty(id, out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                    Bounds = v.ValueKind == JsonValueKind.Object && v.TryGetProperty("bounds", out var b) ? b.Clone() : (JsonElement?)null,
                    Properties = v.ValueKind == JsonValueKind.Object && v.TryGetProperty("properties", out var pr) && pr.EnumerateObject().Any() ? pr.Clone() : (JsonElement?)null,
                    Styles = v.ValueKind == JsonValueKind.Object && v.TryGetProperty("styles", out var st) && st.EnumerateObject().Any() ? st.Clone() : (JsonElement?)null,
                    Problems = problems[id].Count > 0 ? problems[id] : null,
                };
            }).ToList();
        }

        var report = sections.Contains("guard") ? await HmiPreviewGuard.ReadReportAsync(p, cancellationToken) : null;
        return Serialize(new
        {
            target.Page,
            target.Url,
            Viewport = viewport.ToString(),
            rendered.Settled,
            Controls = controls,
            Rendered = sections.Contains("controls")
                ? rendered.Harvest.Controls.Take(MaxListed).Select(c =>
                    $"#{c.Index} {c.DisplayId} {c.ShortType} {string.Join(",", c.Bounds.ToArray())}{(c.Visible ? "" : " hidden:" + c.HiddenBy)}{(c.Text is { } text ? $" \"{Cut(text.Value, 80)}\"" : "")}")
                : null,
            Console = sections.Contains("console") ? ConsoleSummary(p, all: true) ?? [] : null,
            Network = sections.Contains("network")
                ? new
                {
                    Failed = p.FailedRequests.Take(50).Select(r => $"{(r.Status?.ToString(CultureInfo.InvariantCulture) ?? r.ErrorText)} {r.Url}"),
                    Refused = p.BlockedRequests.Take(50).Select(r => $"{r.Url}: {r.Reason}"),
                }
                : null,
            Guard = report is null ? null : new
            {
                Mode = report.BlockWrites ? "block" : "monitor",
                report.AllowedFrames,
                Blocked = report.Blocked.Take(100).Select(DescribeBlocked),
                Redirects = report.Redirects.Select(r => $"{r.From} -> {r.To}"),
            },
            Notes = target.Warnings.Count > 0 ? target.Warnings : null,
        });
    }

    // --- rendering ----------------------------------------------------------------------------------------------

    private sealed record PreviewTarget(HmiTools.HmiContext Context, string Page, string Url, HmiMarkupDocument Document,
        HmiWorkspace Workspace, IReadOnlyList<string> RuntimeNames, IReadOnlyList<string?> AdsNetIds, IReadOnlyList<string> Warnings);

    private sealed class RenderedPage(HmiPreviewLease lease, HmiHarvestPage harvest, bool settled, long navigateMs, long settleMs, bool cold, bool reused) : IAsyncDisposable
    {
        public HmiPreviewPage Page => lease.Page;
        public HmiHarvestPage Harvest { get; } = harvest;
        public bool Settled { get; } = settled;
        public long NavigateMs { get; } = navigateMs;
        public long SettleMs { get; } = settleMs;
        public bool Cold { get; } = cold;
        public bool Reused { get; } = reused;
        public ValueTask DisposeAsync() => lease.DisposeAsync();
    }

    /// <summary>The loaded document has the guard, in the expected mode (never reuse a page that runs unguarded).</summary>
    private static async Task<bool> GuardActiveAsync(HmiPreviewPage page, bool blockWrites, CancellationToken ct)
    {
        try
        {
            return (await HmiPreviewGuard.ReadReportAsync(page, ct)).BlockWrites == blockWrites;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PreviewScriptException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Newest write time and file count of the project's sources (build output, packages and the server
    /// folder left out): a page is reloaded when any of its markup, styles, scripts or images changed.</summary>
    private static string ProjectStamp(string directory)
    {
        long newest = 0;
        var count = 0;
        var pending = new Stack<string>([directory]);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    if (entry is DirectoryInfo sub)
                    {
                        if (!HmiPaths.IsIgnoredDirectory(sub.Name) && !(current == directory && sub.Name.Equals("Server", StringComparison.OrdinalIgnoreCase)))
                            pending.Push(sub.FullName);
                        continue;
                    }
                    count++;
                    newest = Math.Max(newest, entry.LastWriteTimeUtc.Ticks);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Guid.NewGuid().ToString("N"); // unreadable: never reuse
            }
        }
        return $"{newest}:{count}";
    }

    /// <summary>What each warm browser page last loaded, by CDP target id: a page is reused without reloading when
    /// it still shows the same URL in the same guard mode and no project file changed since.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoadedState> Loaded = new(StringComparer.Ordinal);

    private sealed record LoadedState(string Url, bool BlockWrites, string Prefixes, string Stamp, bool Settled);

    private static async Task<RenderedPage> RenderAsync(HmiPreviewBrowser browser, PreviewTarget target, PreviewViewport viewport,
        bool allowWrites, int waitMs, CancellationToken ct, bool reload = false)
    {
        var cold = !browser.IsRunning;
        var lease = await browser.AcquirePageAsync(target.Url, viewport, ct);
        try
        {
            var page = lease.Page;
            // The lease cleared the previous call's init scripts: the guard goes back on for any document the page
            // loads from here on, whether this call navigates or reuses the loaded one.
            await HmiPreviewGuard.InstallAsync(page, new HmiPreviewGuardOptions
            {
                BlockWrites = !allowWrites,
                DataSymbolPrefixes = target.RuntimeNames,
            }, ct);
            var state = new LoadedState(target.Url, !allowWrites, string.Join(",", target.RuntimeNames), ProjectStamp(target.Workspace.Project.Directory), false);
            var reused = !reload && Loaded.TryGetValue(page.TargetId, out var last) && last == state with { Settled = last.Settled }
                && last.Settled && page.Url == target.Url && await GuardActiveAsync(page, !allowWrites, ct);

            long navigateMs = 0, settleMs = 0;
            var settled = true;
            if (!reused)
            {
                Loaded.TryRemove(page.TargetId, out _);
                var watch = Stopwatch.StartNew();
                await page.NavigateAsync(target.Url, TimeSpan.FromSeconds(30), ct);
                navigateMs = watch.ElapsedMilliseconds;
                var wait = await page.WaitForAsync(ReadyExpression, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(waitMs), cancellationToken: ct);
                settleMs = watch.ElapsedMilliseconds - navigateMs;
                settled = wait.Satisfied;
                Loaded[page.TargetId] = state with { Settled = settled };
            }
            var value = await page.EvaluateAsync(HmiHarvest.Script, TimeSpan.FromSeconds(15), ct);
            if (value.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("The layout harvest returned nothing; the page may not have loaded.");
            var harvest = HmiHarvest.ParsePage(value.GetString()!);
            return new RenderedPage(lease, harvest, settled, navigateMs, settleMs, cold, reused);
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    private static async Task<PreviewTarget> ResolveTargetAsync(PlcProjectIndex index, XaeShellSession session, string? project, string? page,
        bool requireServer, CancellationToken ct)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, ct);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var directory = workspace.Project.Directory;
        var warnings = new List<string>(context.Warnings);

        var requested = page ?? workspace.Project.Config?.StartupView ?? "Desktop.view";
        var url = HmiPaths.ToUrl(requested.Trim());
        if (url.Split('/').Any(part => part is "" or "." or "..") || url.Contains(':', StringComparison.Ordinal) || !HmiWorkspace.IsPage(url))
            throw new ArgumentException($"'{requested}' is not a page path: pass a project-relative .view, .content or .usercontrol, e.g. 'Desktop.view'.");
        var key = workspace.Pages.Keys.FirstOrDefault(k => k.Equals(url, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No page '{url}' in {workspace.Project.Name}. Use list_hmi_items to see the pages.");
        var document = workspace.Pages[key];

        var origin = Origin(context);
        if (origin is null && requireServer)
            throw new InvalidOperationException(context.Mode == HmiTools.HmiMode.Files
                ? new TwinCatMcp.Hmi.Scratch.HmiScratchStore().FindByProjectDirectory(directory) is { } scratchCopy
                    ? $"Scratch copy '{scratchCopy.Id}' has no running server (start_hmi_scratch_server stops it when it answers HTTP 460 License Expired, or it was stopped). Open {scratchCopy.SolutionPath} with open_xae_project (an XAE this MCP launches; ask the user first) and render with project='scratch:{scratchCopy.Id}', or run start_hmi_scratch_server on a machine with a TF2000 license."
                    : $"No engineering server runs for {workspace.Project.Name}: the preview needs the project open in TwinCAT XAE (open_xae_project with its solution; ask the user first, it connects to the PLC), or a scratch copy with its own server (start_hmi_scratch_server, then project='scratch:<id>')."
                : $"The engineering server of {workspace.Project.Name} is not listening on a loopback endpoint ({context.Server?.Endpoint ?? "none"}).");
        if (!File.Exists(Path.Combine(directory, "engineering.html")))
        {
            var message = $"{workspace.Project.Name} has no engineering.html yet: TE2000 writes it when a page is first opened in the XAE designer. Open any page of the project in XAE once, then retry.";
            if (requireServer)
                throw new InvalidOperationException(message);
            warnings.Add(message);
        }

        var config = HmiServerConfigReader.Read(directory);
        var adsEnabled = config.Extensions.FirstOrDefault(e => e.Name.Equals("TcHmiAds", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("ADS", StringComparison.OrdinalIgnoreCase))?.Enabled != false;
        var netIds = adsEnabled ? config.AdsRuntimes.Where(r => r.Enabled != false).Select(r => r.NetId).ToList() : [];
        var previewUrl = (origin ?? context.Server?.Endpoint?.TrimEnd('/') ?? "http://127.0.0.1:<port>")
            + "/engineering.html?TargetPartial=" + Uri.EscapeDataString(key).Replace("%2F", "/", StringComparison.Ordinal);
        return new PreviewTarget(context, key, previewUrl, document, workspace, HmiPreviewGuard.ReadAdsRuntimeNames(directory), netIds, warnings);
    }

    /// <summary>The server's loopback origin; a server bound to all interfaces ("http://+:3000") is reached on 127.0.0.1.</summary>
    internal static string? Origin(HmiTools.HmiContext context)
    {
        if (context.Server is not { Endpoint: { } endpoint, Listening: true })
            return null;
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && PreviewNetworkPolicy.IsLoopbackHost(uri.Host))
            return $"{uri.Scheme}://{uri.Authority}";
        return context.Server.Port is { } port && Regex.IsMatch(endpoint, @"^https?://[*+]:\d+/?$")
            ? $"{endpoint[..endpoint.IndexOf("://", StringComparison.Ordinal)]}://127.0.0.1:{port}"
            : null;
    }

    private static void Check(SafetyGate safety, PreviewTarget target, bool allowWrites)
    {
        var decision = safety.CheckHmiPreview(target.AdsNetIds, allowWrites, $"{target.Context.Project.Name}/{target.Page}");
        if (!decision.IsAllowed)
            throw new InvalidOperationException(decision.Reason);
    }

    /// <summary>The page's own fixed px size, else its creator viewport, else the design resolution of a view, else 1366x768.</summary>
    private static PreviewViewport Viewport(PreviewTarget target, int? width, int? height, double scale)
    {
        var root = target.Document.Controls.FirstOrDefault();
        static double? Fixed(HmiLength? length, string? mode)
            => length is { IsPixels: true, Value: > 0 } && (mode is null || mode.Equals("Value", StringComparison.OrdinalIgnoreCase)) ? length.Value : null;
        static double? Number(string? text)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

        var designWidth = target.Workspace.Pages.Values.Where(d => d.Path?.EndsWith(".view", StringComparison.OrdinalIgnoreCase) == true)
            .Select(d => d.Controls.FirstOrDefault()).Select(r => (W: Number(r?.GetValue("creator-viewport-width")), H: Number(r?.GetValue("creator-viewport-height"))))
            .FirstOrDefault(s => s.W is not null && s.H is not null);
        var w = width ?? (int)Math.Ceiling(Fixed(root?.Width, root?.WidthMode) ?? Number(root?.GetValue("creator-viewport-width")) ?? designWidth.W ?? 1366);
        var h = height ?? (int)Math.Ceiling(Fixed(root?.Height, root?.HeightMode) ?? Number(root?.GetValue("creator-viewport-height")) ?? designWidth.H ?? 768);
        if (w is < 16 or > 8192 || h is < 16 or > 8192)
            throw new ArgumentException($"Viewport {w}x{h} must be 16 to 8192 pixels on each side.");
        return new PreviewViewport(w, h, scale);
    }

    // --- inspection templates ----------------------------------------------------------------------------------

    // Both take one JSON literal (ids, then validated getter names and CSS property names); nothing else is spliced in.
    private const string TypesTemplate = """
        (function (ids) {
          var out = {};
          for (var i = 0; i < ids.length; i++) {
            var c = (typeof TcHmi !== 'undefined' && TcHmi.Controls) ? TcHmi.Controls.get(ids[i]) : undefined;
            if (c && typeof c.getType === 'function') { out[ids[i]] = String(c.getType()); }
          }
          return out;
        })(__ARGS__)
        """;

    private const string ReadTemplate = """
        (function (requests) {
          function cut(v) {
            var s;
            try { s = JSON.stringify(v === undefined ? null : v); } catch (e) { s = JSON.stringify(String(v)); }
            if (s === undefined) { s = 'null'; }
            return s.length > 2000 ? { truncated: s.slice(0, 2000) } : JSON.parse(s);
          }
          var out = {};
          for (var i = 0; i < requests.length; i++) {
            var r = requests[i], entry = { properties: {}, styles: {} };
            var c = TcHmi.Controls.get(r.id);
            var el = document.getElementById(r.id);
            if (el) {
              var b = el.getBoundingClientRect();
              entry.bounds = [Math.round(b.left), Math.round(b.top), Math.round(b.width), Math.round(b.height)];
              var cs = getComputedStyle(el);
              for (var k = 0; k < r.styles.length; k++) { entry.styles[r.styles[k]] = cs.getPropertyValue(r.styles[k]); }
            }
            for (var j = 0; j < r.getters.length; j++) {
              var name = r.getters[j][0], getter = r.getters[j][1];
              try {
                entry.properties[name] = (c && typeof c[getter] === 'function') ? cut(c[getter]()) : { error: 'no getter ' + getter };
              } catch (e) { entry.properties[name] = { error: String(e && e.message || e) }; }
            }
            out[r.id] = entry;
          }
          return out;
        })(__ARGS__)
        """;

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{0,63}$")]
    private static partial Regex GetterPattern();

    [GeneratedRegex("^-{0,2}[a-z][a-z0-9-]{0,63}$")]
    private static partial Regex CssPropertyPattern();

    // --- static scan -------------------------------------------------------------------------------------------

    /// <summary>Triggers that can fire as a page loads and may write: lifecycle events and symbol-change events
    /// whose actions include WriteToSymbol, a function or JavaScript.</summary>
    internal static List<string> StartupWriteTriggers(HmiMarkupDocument document)
    {
        var result = new List<string>();
        foreach (var control in document.Controls)
        {
            if (control.GetValue("trigger") is not { Length: > 0 } json)
                continue;
            HmiTriggerList triggers;
            try { triggers = HmiTriggers.Parse(json); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { continue; }
            foreach (var e in triggers.Events)
            {
                var onLoad = e.EventName is "onAttached" or "onInitialized" || e.EventName is null;
                if (!onLoad)
                    continue;
                var kinds = Flatten(e.Actions).Where(a => a.Active && a.ObjectType is "WriteToSymbol" or "Function" or "JavaScript")
                    .Select(a => a.ObjectType == "WriteToSymbol" ? $"WriteToSymbol {a.SymbolExpression}" : a.ObjectType == "Function" ? $"Function {a.FunctionName}" : "JavaScript")
                    .Distinct().ToList();
                if (kinds.Count > 0)
                    result.Add($"{control.Id ?? control.ShortType} {e.Event}: {string.Join(", ", kinds)}");
            }
        }
        return result;
    }

    private static IEnumerable<HmiTriggerAction> Flatten(IEnumerable<HmiTriggerAction> actions)
    {
        foreach (var action in actions)
        {
            yield return action;
            foreach (var nested in Flatten(action.Branches.SelectMany(b => b.Actions)))
                yield return nested;
        }
    }

    // --- formatting --------------------------------------------------------------------------------------------

    private static string DescribeBlocked(HmiBlockedWrite b)
        => $"{b.Channel}/{b.Kind}{(b.Passed ? " (passed)" : "")}: {b.Symbol}{(b.Value is { } v ? " = " + v : "")}{(b.Detail is { } d ? " (" + Cut(d, 120) + ")" : "")}";

    private static List<string>? ConsoleSummary(HmiPreviewPage page, bool all = false)
    {
        var lines = page.ConsoleMessages
            .Where(m => all || m.Source is "exception" or "dialog" || m.Level is "error" or "assert" or "warning")
            .Take(all ? 100 : 30)
            .Select(m => $"{m.Source}/{m.Level}: {Cut(m.Text, 300)}{(m.Url is { Length: > 0 } u ? $" ({u}{(m.Line is { } l ? ":" + l : "")})" : "")}")
            .ToList();
        return lines.Count > 0 ? lines : null;
    }

    private static int Number(HmiLayoutOverlayResult overlay, int index)
        => overlay.Items.FirstOrDefault(i => i.Index == index)?.Number ?? 0;

    private static (int Width, int Height) PngSize(byte[] png)
        => png.Length >= 24
            ? ((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19], (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23])
            : (0, 0);

    private static string SafeName(string page)
        => string.Concat(page.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
