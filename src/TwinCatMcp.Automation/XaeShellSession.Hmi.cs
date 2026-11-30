using System.Runtime.InteropServices;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Hmi.Interop;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Automation;

/// <summary>A TwinCAT HMI (TE2000) project loaded in the attached XAE Shell.</summary>
public sealed record HmiProjectSummary(string Name, string ProjectDirectory, bool IsReady, string? StartupView);

public sealed partial class XaeShellSession
{
    /// <summary>The DTE automation object TE2000 registers (TcHmiPackage.pkgdef, "Automation" key).</summary>
    internal const string HmiAutomationName = "Beckhoff.TcHmi.1.12";

    private Task? _hmiPending;
    private int _hmiProcessId;
    private int _hmiPendingProcessId;

    /// <summary>
    /// Runs <paramref name="work"/> against the attached XAE's TwinCAT HMI automation object on the STA thread.
    /// TE2000 can raise modal prompts that block the IDE; instead of waiting out the busy-retry window, the call
    /// is watched and, if the XAE process shows a modal dialog, an <see cref="HmiIdeBlockedException"/> names it.
    /// The blocked call stays pending on the STA thread until the user answers the dialog; until then further HMI
    /// calls fail fast with the same report.
    /// </summary>
    internal async Task<T> WithHmiAsync<T>(Func<ITcHmiAutomation, T> work, CancellationToken ct)
    {
        if (_hmiPending is { IsCompleted: false })
            throw new HmiIdeBlockedException(_hmiPendingProcessId, HmiIdeGuard.FindModalDialogs(_hmiPendingProcessId) is { Count: > 0 } open
                ? open
                : [new HmiIdeDialog("(busy)", "An earlier TwinCAT HMI call is still running in XAE.", [])]);

        var call = RunAsync(() =>
        {
            var dte = _dte ?? throw new InvalidOperationException(
                "No XAE Shell is attached. Attach to the XAE that has the TwinCAT HMI project open (attach_xae_shell) or open the solution (open_xae_project).");
            var automation = RetryIfComBusy(() => (object?)dte.GetObject(HmiAutomationName)) as ITcHmiAutomation
                ?? throw new NotSupportedException($"This XAE Shell has no '{HmiAutomationName}' automation object. Is TwinCAT HMI Engineering (TE2000) installed?");
            try
            {
                var version = RetryIfComBusy(() => automation.Version);
                if (version != 1)
                    throw new NotSupportedException($"TwinCAT HMI automation version {version} is not supported (expected 1).");
                if (XaeProcessId == 0)
                    _hmiProcessId = RetryIfComBusy(() => automation.GetProcessId());
                return work(automation);
            }
            finally
            {
                Marshal.ReleaseComObject(automation);
            }
        });

        while (!call.IsCompleted)
        {
            await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(1.5), ct));
            ct.ThrowIfCancellationRequested();
            if (call.IsCompleted)
                break;
            var pid = XaeProcessId;
            var dialogs = HmiIdeGuard.FindModalDialogs(pid);
            if (dialogs.Count > 0)
            {
                _hmiPending = call;
                _hmiPendingProcessId = pid;
                throw new HmiIdeBlockedException(pid, dialogs);
            }
        }
        return await call;
    }

    public Task<IReadOnlyList<HmiProjectSummary>> ListHmiProjectsAsync(CancellationToken ct) =>
        WithHmiAsync<IReadOnlyList<HmiProjectSummary>>(automation =>
            RetryIfComBusy(() => automation.GetHmiProjects())
                .OfType<ITcHmiProject>()
                .Select(Summarize)
                .ToList(), ct);

    /// <summary>
    /// The HMI project by name or project directory; with none given, the only HMI project in the solution.
    /// Waits for the project to report ready (it is not while it loads or restores packages).
    /// </summary>
    internal static ITcHmiProject FindHmiProject(ITcHmiAutomation automation, string? nameOrDirectory)
    {
        var projects = RetryIfComBusy(() => automation.GetHmiProjects()).OfType<ITcHmiProject>().ToList();
        var matches = string.IsNullOrWhiteSpace(nameOrDirectory)
            ? projects
            : projects.Where(p => string.Equals(((ITcHmiItem)p).name, nameOrDirectory, StringComparison.OrdinalIgnoreCase)
                || SameDirectory(HmiProjectDirectory(p), nameOrDirectory)).ToList();
        var project = matches.Count switch
        {
            1 => matches[0],
            0 => throw new ArgumentException(projects.Count == 0
                ? "The attached XAE solution has no TwinCAT HMI project."
                : $"No TwinCAT HMI project '{nameOrDirectory}'. Projects: {string.Join(", ", projects.Select(p => ((ITcHmiItem)p).name))}."),
            _ => throw new ArgumentException($"The solution has several TwinCAT HMI projects ({string.Join(", ", matches.Select(p => ((ITcHmiItem)p).name))}); name one."),
        };
        for (var i = 0; i < 60 && !RetryIfComBusy(() => project.IsReady()); i++)
            Thread.Sleep(500);
        return project;
    }

    /// <summary>Same folder in any spelling (junction, subst drive, UNC share, short name).</summary>
    private static bool SameDirectory(string ideDirectory, string nameOrDirectory)
    {
        if (!HmiProjectLocator.LooksLikePath(nameOrDirectory))
            return false;
        try
        {
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ideDirectory)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(nameOrDirectory)), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return HmiPathIdentity.Same(ideDirectory, nameOrDirectory);
    }

    private static string HmiProjectDirectory(ITcHmiProject project) => RetryIfComBusy(() => project.GetProjectInformation().ProjectDirectory);

    private static HmiProjectSummary Summarize(ITcHmiProject project)
    {
        var ready = RetryIfComBusy(() => project.IsReady());
        string? startup = null;
        try { startup = ready ? RetryIfComBusy(() => project.GetConfigValue(ConfigFields.StartupView)) as string : null; }
        catch (COMException) { }
        return new HmiProjectSummary(RetryIfComBusy(() => ((ITcHmiItem)project).name), HmiProjectDirectory(project), ready, startup);
    }
}
