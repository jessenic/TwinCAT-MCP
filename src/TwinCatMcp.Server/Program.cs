using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation;
using TwinCatMcp.Runtime;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

var builder = Host.CreateApplicationBuilder(args);

// stdio transport requires stdout to carry only protocol frames — route logs to stderr.
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

// --- Options: bound from appsettings.json / environment variables (see docs/claude-desktop-config.sample.json) ---
builder.Services.Configure<SafetyOptions>(builder.Configuration.GetSection(SafetyOptions.SectionName));
builder.Services.Configure<RuntimeOptions>(builder.Configuration.GetSection(RuntimeOptions.SectionName));
builder.Services.Configure<AutomationOptions>(builder.Configuration.GetSection(AutomationOptions.SectionName));

// --- Cross-cutting safety (shared by Source/Runtime/Automation tools) ---
// The audit log is always on at a fixed path under the PLC project root (the process cwd) — it is not
// configurable, so there is no way to run the server without recording every mutating attempt.
builder.Services.AddSingleton(sp => new OperationAuditLog(
    Path.Combine(ResolveProjectRoot(), "twincat-mcp-audit.jsonl"),
    sp.GetRequiredService<ILogger<OperationAuditLog>>()));
builder.Services.AddSingleton<SafetyGate>();

// --- Scope 1: file-based PLC source (portable, no TwinCAT dependency) ---
builder.Services.AddSingleton(_ => new PlcProjectIndex(ResolveProjectRoot()));

// --- Scope 2: live runtime access via ADS ---
builder.Services.AddSingleton<AdsConnectionManager>();
builder.Services.AddSingleton<SymbolBrowser>();
builder.Services.AddSingleton<NotificationHub>();
builder.Services.AddSingleton<EtherCatDiagnostics>();

// --- Scope 3: XAE Shell automation (COM, Windows-only — see XaeShellSession for the platform guard) ---
builder.Services.AddSingleton<StaThreadDispatcher>();
builder.Services.AddSingleton<XaeShellSession>();
// File-writing tools close the file's XAE tab first (the IDE only offers to reload files open in a tab).
builder.Services.AddSingleton<IOpenDocumentCloser>(sp => sp.GetRequiredService<XaeShellSession>());
// TwinCAT HMI previews: one headless Edge (or Chrome), started on the first screenshot and closed after 10 idle
// minutes; Hmi:PreviewBrowser picks another executable.
builder.Services.AddSingleton(_ => new TwinCatMcp.Hmi.Preview.HmiPreviewBrowser(new TwinCatMcp.Hmi.Preview.HmiPreviewBrowserOptions
{
    BrowserPath = builder.Configuration["Hmi:PreviewBrowser"] is { Length: > 0 } previewBrowser ? previewBrowser : null,
}));
// TwinCAT HMI scratch servers: TcHmiSrv processes this server starts for scratch copies; stopped on shutdown.
builder.Services.AddSingleton<TwinCatMcp.Hmi.Scratch.HmiScratchServers>(_ => new TwinCatMcp.Hmi.Scratch.HmiScratchServers());

// --- Beckhoff Infosys documentation lookup (HTTP only, no TwinCAT dependency) ---
builder.Services.AddSingleton<TwinCatMcp.Docs.IInfosysFetcher, TwinCatMcp.Docs.HttpInfosysFetcher>();
builder.Services.AddSingleton(sp => new TwinCatMcp.Docs.BeckhoffDocs(
    sp.GetRequiredService<TwinCatMcp.Docs.IInfosysFetcher>(),
    builder.Configuration["Docs:CacheDirectory"] is { Length: > 0 } cacheDir
        ? cacheDir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "infosys")));

// WithToolsFromAssembly() defaults to Assembly.GetCallingAssembly() — it does NOT scan referenced
// assemblies, so each tool-family assembly must be registered explicitly.
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(Program).Assembly)
    .WithToolsFromAssembly(typeof(TwinCatMcp.Source.SourceTools).Assembly)
    .WithToolsFromAssembly(typeof(TwinCatMcp.Runtime.RuntimeTools).Assembly)
    .WithToolsFromAssembly(typeof(TwinCatMcp.Automation.AutomationTools).Assembly)
    .WithToolsFromAssembly(typeof(TwinCatMcp.Docs.DocsTools).Assembly)
    .WithRequestFilters(filters => filters.AddCallToolFilter(TwinCatMcp.Server.ToolErrorFilter.Create));

var host = builder.Build();

// When a solution is opened in the XAE Shell, re-point the file-based source index at it so Source tools
// follow the project actually being worked on (until then they index the startup cwd — see
// ResolveProjectRoot). Only the solution's own PLC project folders are scanned (PlcSourceScope): a
// repository can hold old copies or other PLCs next to it, which made names ambiguous. Wired here because
// Automation deliberately doesn't reference Source. Best-effort: a re-root failure must never break the COM
// open flow.
{
    var projectIndex = host.Services.GetRequiredService<PlcProjectIndex>();
    var shellSession = host.Services.GetRequiredService<XaeShellSession>();
    var startupLogger = host.Services.GetRequiredService<ILogger<Program>>();
    shellSession.ProjectOpened += solutionPath =>
    {
        try
        {
            var solutionDir = Path.GetDirectoryName(solutionPath)!;
            projectIndex.Reroot(solutionDir, PlcSourceScope.Directories(solutionPath));
        }
        catch (Exception ex)
        {
            startupLogger.LogWarning(ex, "Could not re-root the PLC source index to '{SolutionPath}' — file-based tools keep indexing the previous root.", solutionPath);
        }
    };
}

// PlcProjectIndex/AdsConnectionManager/NotificationHub/XaeShellSession/StaThreadDispatcher are all
// singletons implementing IDisposable/IAsyncDisposable — the host's root service provider disposes
// them automatically (in reverse registration order) when it shuts down, so no manual lifecycle
// hookup is needed here.
await host.RunAsync();

/// <summary>
/// The PLC project root to index is always the server process's current working directory. An MCP
/// client launches this server as a child process inheriting its own cwd, so running the client from
/// (or pointed at) a folder containing a PLC project is enough to have it indexed automatically — no
/// path configuration of any kind, fixed or overridable. <see cref="TwinCatMcp.Source.PlcProjectIndex"/>
/// walks the tree it's given for PLC object files and is happy to find none, so this is safe even when
/// cwd isn't a PLC project.
/// </summary>
static string ResolveProjectRoot() => Directory.GetCurrentDirectory();
