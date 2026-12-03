using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>
/// Creates or attaches to a single TwinCAT XAE Shell instance, driven through its COM-based Automation
/// Interface (<c>DTE</c> + <c>ITcSysManager</c>).
///
/// This is COM late-binding via <c>dynamic</c> rather than a compile-time reference to the <c>EnvDTE</c>/
/// <c>EnvDTE80</c>/<c>TcatSysManagerLib</c> interop assemblies — those ship with the local TwinCAT/Visual
/// Studio install rather than NuGet, so a hard reference would make this project (and the whole solution)
/// fail to restore/build anywhere except a fully-provisioned Windows engineering workstation. Every COM
/// touch happens inside <see cref="StaThreadDispatcher.RunAsync{T}"/> — see that type for why.
///
/// Hard Windows-only requirement: <see cref="EnsureSupportedPlatform"/> fails fast with a clear message
/// everywhere else, so the rest of the server (Source/Runtime tools, which are portable) keeps working.
/// </summary>
public sealed partial class XaeShellSession : IAsyncDisposable, TwinCatMcp.Source.IOpenDocumentCloser
{
    private readonly StaThreadDispatcher _dispatcher;
    private readonly AutomationOptions _options;
    private readonly ILogger<XaeShellSession> _logger;

    private dynamic? _dte;
    private object? _sysManager;
    private string? _openProjectPath;
    private bool _ownsDte;
    private XaeShellInstance? _attachedInstance;
    private readonly Func<IReadOnlyList<RunningXaeShell>> _discoverInstances;

    // Markers used by ReadLicenseState to recognize the target's renewable 7-day trial license in the
    // XAE project tree's license node and to flag when it needs a manual renewal (the Beckhoff captcha
    // flow). Heuristic by design — an unrecognized state never forces a bogus failure.
    private static readonly string[] TrialLicenseNameMarkers = { "trial", "7 day", "7-day", "7 days", "free day" };
    private static readonly string[] TrialRenewalRequiredMarkers = { "expired", "expiry", "no valid license", "invalid license", "not available", "not active", "inactive", "please renew", "renewal required", "trial has ended", "no license", "needs to be regenerated" };

    public XaeShellSession(StaThreadDispatcher dispatcher, IOptions<AutomationOptions> options, ILogger<XaeShellSession> logger)
        : this(dispatcher, options, logger, () => RunningXaeShells.Enumerate(logger))
    {
    }

    internal XaeShellSession(StaThreadDispatcher dispatcher, IOptions<AutomationOptions> options,
        ILogger<XaeShellSession> logger, Func<IReadOnlyList<RunningXaeShell>> discoverInstances,
        IConfigurationDispatch? configurationDispatch = null, Func<object>? configurationSystemManager = null)
    {
        _dispatcher = dispatcher;
        _options = options.Value;
        _logger = logger;
        _discoverInstances = discoverInstances;
        _configurationDispatch = configurationDispatch ?? new NativeConfigurationDispatch();
        _configurationSystemManager = configurationSystemManager ?? GetOrCreateSysManager;
    }

    public Task<IReadOnlyList<XaeShellInstance>> ListXaeShellInstancesAsync(CancellationToken ct) =>
        RunAsync<IReadOnlyList<XaeShellInstance>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var instances = _discoverInstances();
            try { return instances.Select(instance => instance.Info).ToArray(); }
            finally { foreach (var instance in instances) instance.Dispose(); }
        });

    public Task<XaeShellConnection> AttachXaeShellAsync(string? instanceId, string? solutionPath, CancellationToken ct) =>
        RunAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(instanceId) && !string.IsNullOrWhiteSpace(solutionPath))
                throw new ArgumentException("Specify instanceId or solutionPath, not both.");

            var instances = _discoverInstances();
            try
            {
                var matches = instances.Where(candidate =>
                    !string.IsNullOrWhiteSpace(instanceId)
                        ? string.Equals(candidate.Info.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)
                        : string.IsNullOrWhiteSpace(solutionPath) ||
                          (candidate.Info.SolutionPath is { } path && string.Equals(Path.GetFullPath(path),
                              Path.GetFullPath(solutionPath), StringComparison.OrdinalIgnoreCase))).ToArray();
                if (matches.Length == 0)
                    throw new InvalidOperationException("No matching running XAE Shell is accessible. Use list_xae_shell_instances; run the server as the same Windows user and at the same elevation as the IDE.");
                if (matches.Length > 1)
                    throw new InvalidOperationException("Multiple running XAE Shells match. Select an instanceId from list_xae_shell_instances.");
                var selected = matches[0];
                if (_dte is not null)
                {
                    if (_attachedInstance?.InstanceId == selected.Info.InstanceId)
                        return ReadConnection();
                    throw new InvalidOperationException("An XAE Shell is already connected. Call disconnect_xae_shell before attaching another instance.");
                }

                _dte = selected.TakeDte();
                _ownsDte = false;
                _attachedInstance = selected.Info;
                _openProjectPath = selected.Info.SolutionPath;
                _sysManager = null;
                if (_openProjectPath is { } openPath)
                    ProjectOpened?.Invoke(Path.GetFullPath(openPath));
                return new XaeShellConnection(true, false, _attachedInstance, _openProjectPath);
            }
            finally { foreach (var instance in instances) instance.Dispose(); }
        });

    public Task<XaeShellConnection> GetXaeShellConnectionAsync(CancellationToken ct) =>
        RunAsync(ReadConnection);

    /// <summary>
    /// Ends the XAE process this server launched, for when it stopped responding (a stalled open, a hidden modal):
    /// killing it fails the pending COM call, which frees the STA thread, and the session then disconnects. Refused
    /// for an attached XAE, which belongs to the user. Unsaved changes in that XAE are lost.
    /// </summary>
    public async Task<string> TerminateOwnedXaeAsync(CancellationToken ct)
    {
        if (!_ownsDte || _ownedProcessId is not { } pid)
            throw new InvalidOperationException(_attachedInstance is { } attached
                ? $"The attached XAE (process {attached.ProcessId}) was not launched by this server; it is never terminated. Close it yourself if it is stuck."
                : "This server has not launched an XAE (or could not tell which process it was), so there is nothing to terminate.");

        using (var process = System.Diagnostics.Process.GetProcessById(pid))
        {
            if (!process.ProcessName.Equals("TcXaeShell", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Process {pid} is no longer an XAE Shell; nothing terminated.");
            process.Kill();
            process.WaitForExit(10_000);
        }
        // The stalled call (if any) now fails; let it finish so the STA thread is free again.
        if (_pendingOpen is { } pending)
        {
            try { await pending.WaitAsync(TimeSpan.FromSeconds(30), ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
            (_pendingOpen, _pendingOpenPath) = (null, null);
        }
        // The process is gone: only release the proxy. Quitting it (DisconnectCore's path for an owned XAE) would
        // fail with RPC_S_SERVER_UNAVAILABLE.
        await RunAsync(() =>
        {
            _ownsDte = false;
            DisconnectCore();
            return 0;
        });
        return $"Terminated the XAE this server launched (process {pid}) and disconnected; unsaved changes in it are lost.";
    }

    public Task<XaeShellConnection> DisconnectXaeShellAsync(CancellationToken ct) =>
        RunAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            DisconnectCore();
            return new XaeShellConnection(false, false, null, null);
        });

    private void RefreshAttachedProject()
    {
        if (_attachedInstance is null || _dte is null)
            return;
        string path = RetryIfComBusy(() => (string)_dte.Solution.FullName);
        var current = string.IsNullOrWhiteSpace(path) ? null : path;
        if (!string.Equals(current, _openProjectPath, StringComparison.OrdinalIgnoreCase))
        {
            _selectedTwinCatProject = null;
            ReleaseComObject(ref _sysManager);
            _openProjectPath = current;
            _written.Clear();
            _unsavedTreeChanges.Clear();
            if (current is not null)
                ProjectOpened?.Invoke(Path.GetFullPath(current));
        }
        _attachedInstance = _attachedInstance with { SolutionPath = current };
    }

    private XaeShellConnection ReadConnection()
    {
        RefreshAttachedProject();
        return new XaeShellConnection(_dte is not null, _ownsDte, _attachedInstance, _openProjectPath);
    }

    public bool IsProjectOpen => _openProjectPath is not null;

    /// <summary>
    /// Raised (on the STA thread) with the full path of the opened solution (or project file) after a successful
    /// open, attach or detected interactive solution change — lets the server re-point the file-based source index at the
    /// project actually being worked on (wired up in Program.cs; Automation doesn't reference Source).
    /// </summary>
    public event Action<string>? ProjectOpened;

    private Task<ProjectInfo>? _pendingOpen;
    private string? _pendingOpenPath;
    private int? _ownedProcessId;

    /// <summary>
    /// Opens a solution, watching the call instead of blocking blind. Solution.Open runs on the STA thread and can
    /// stall: TE2000 waits on modal prompts that SuppressUI does not silence, and an invisible automation-launched
    /// XAE was seen to stall for minutes with no dialog at all (not reproducible afterwards). Every other XAE tool
    /// queues behind such a call, so after <see cref="AutomationOptions.OpenTimeoutSeconds"/> (or as soon as the XAE
    /// shows a modal dialog) the tool returns an error naming the process; the open itself keeps running and
    /// completes the session state if it finishes later. <see cref="TerminateOwnedXaeAsync"/> recovers when it never
    /// does.
    /// </summary>
    public async Task<ProjectInfo> OpenProjectAsync(string path, CancellationToken ct)
    {
        if (_pendingOpen is { IsCompleted: false })
            throw new InvalidOperationException(
                $"XAE is still opening '{_pendingOpenPath}'. Wait and check get_project_status, or end the server-launched XAE with disconnect_xae_shell terminate=true.");

        var call = OpenCoreAsync(path, ct);
        var timeout = TimeSpan.FromSeconds(Math.Max(30, _options.OpenTimeoutSeconds));
        var started = DateTime.UtcNow;
        while (!call.IsCompleted)
        {
            await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(2), ct));
            ct.ThrowIfCancellationRequested();
            if (call.IsCompleted)
                break;
            var processId = _ownedProcessId ?? _attachedInstance?.ProcessId;
            if (processId is { } pid && Hmi.HmiIdeGuard.FindModalDialogs(pid) is { Count: > 0 } dialogs)
            {
                (_pendingOpen, _pendingOpenPath) = (call, path);
                throw new InvalidOperationException(
                    $"XAE (process {pid}) is waiting for a dialog while opening '{path}': {string.Join("; ", dialogs)}. " +
                    "Answer it in XAE (the server never answers IDE dialogs); the open then continues.");
            }
            if (DateTime.UtcNow - started > timeout)
            {
                (_pendingOpen, _pendingOpenPath) = (call, path);
                throw new TimeoutException(
                    $"XAE{(processId is { } p ? $" (process {p})" : "")} has not finished opening '{path}' after {(int)timeout.TotalSeconds} s and shows no dialog. " +
                    "Other XAE tools wait behind it. Check again later with get_project_status, or, if it stays stuck, end it with disconnect_xae_shell terminate=true" +
                    (_ownsDte ? " (allowed: this server launched it)" : " (not allowed: this XAE was attached, close it yourself)") + " and open the project again.");
            }
        }
        return await call;
    }

    private Task<ProjectInfo> OpenCoreAsync(string path, CancellationToken ct) =>
        RunAsync(() =>
        {
            RefreshAttachedProject();
            // Idempotency guard: agents occasionally retry open_xae_project while the project is already
            // open (unaware the first open is just slow — see the tool description). Re-running
            // dte.Solution.Open would block on the STA thread for the full load again for zero benefit,
            // so short-circuit and report the already-open state instead. Only applies to the same
            // project; a different path still opens normally below.
            if (_openProjectPath is { } openPath &&
                string.Equals(Path.GetFullPath(openPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                var currentName = _dte is { } knownDte ? TryGetString(() => (string)knownDte.Solution.FullName) : null;
                return new ProjectInfo(Open: true, path, currentName);
            }

            var dte = GetOrCreateDte();
            if (_ownsDte)
                RetryIfComBusy(() => dte.MainWindow.Visible = _options.ShowIde);
            RetryIfComBusy(() => dte.Solution.Open(path));
            _openProjectPath = path;
            _written.Clear();
            _unsavedTreeChanges.Clear();
            _selectedTwinCatProject = null;
            ReleaseComObject(ref _sysManager); // re-resolved lazily for the new project

            ProjectOpened?.Invoke(Path.GetFullPath(path));

            string? fullName = TryGetString(() => (string)dte.Solution.FullName);
            return new ProjectInfo(Open: true, path, fullName);
        });

    public Task<ProjectInfo> GetProjectStatusAsync(CancellationToken ct) =>
        // While a stalled open holds the STA thread, answer without queueing behind it.
        _pendingOpen is { IsCompleted: false }
            ? Task.FromResult(new ProjectInfo(Open: false, _pendingOpenPath, FullName: "(still opening)"))
            : RunAsync(() =>
        {
            RefreshAttachedProject();
            return new ProjectInfo(
            Open: _openProjectPath is not null,
            Path: _openProjectPath,
            FullName: _dte is { } dte && _openProjectPath is not null ? TryGetString(() => (string)dte.Solution.FullName) : null);
        });

    /// <summary>
    /// Closes the editor tab of a file about to be written on disk (see <see cref="TwinCatMcp.Source.IOpenDocumentCloser"/>).
    /// Never starts or attaches an IDE: without one there is nothing to close.
    /// </summary>
    public Task<string?> CloseIfOpenAsync(string path, CancellationToken ct)
    {
        if (_dte is null || !OperatingSystem.IsWindows())
            return Task.FromResult<string?>(null);
        return RunAsync<string?>(() =>
        {
            if (_dte is not { } dte)
                return null;
            var full = Path.GetFullPath(path);
            // Every document of the file: its editor tab and the hidden per-member documents
            // ("<file>;<POU>.<member>") an Automation Interface write leaves open. One that stayed open would keep
            // the old text and could be written over the file later.
            var closed = 0;
            var savedFirst = 0;
            var documents = RetryIfComBusy(() => dte.Documents);
            var count = (int)RetryIfComBusy(() => (int)documents.Count);
            for (var i = count; i >= 1; i--)
            {
                var index = i;
                dynamic document;
                string? name;
                try
                {
                    document = RetryIfComBusy(() => documents.Item(index));
                    name = TryGetString(() => (string)document.FullName);
                }
                catch (Exception ex) when (!IsComBusy(ex)) { continue; } // closing one document can close others
                if (string.IsNullOrEmpty(name) || !DocumentBelongsTo(name, full))
                    continue;
                var saved = RetryIfComBusy(() => (bool)document.Saved);
                // vsSaveChanges: 1 = Yes, 2 = No. Unsaved edits are saved so the tool's change applies on top of them.
                RetryIfComBusy(() => { document.Close(saved ? 2 : 1); });
                closed++;
                if (!saved) savedFirst++;
            }
            if (closed == 0)
                return null;
            var what = closed == 1 ? $"'{Path.GetFileName(full)}'" : $"{closed} documents of '{Path.GetFileName(full)}'";
            return savedFirst == 0
                ? $"Closed {what} in XAE before writing it."
                : $"Saved and closed {what} in XAE before writing it (unsaved edits are kept).";
        });
    }

    public Task<BuildResult> BuildAsync(string? configuration, CancellationToken ct) =>
        RunAsync(() =>
        {
            var result = RunBuildOperation(build: true, configuration);
            // A build saves the project; objects this session wrote must still hold their text, in the IDE and on disk.
            // The check only looks: save_project reports the same findings again and fails on the loud ones.
            var findings = CheckWrittenObjects(disk: true, repair: false, acknowledge: false);
            return findings.Count == 0 ? result : result with
            {
                WrittenObjectWarnings = findings.Select(f => f.Message).ToList(),
                WrittenCodeLost = findings.Any(f => f.Loud) ? true : null,
            };
        });

    public Task<BuildResult> CleanAsync(string? configuration, CancellationToken ct) =>
        RunAsync(() => RunBuildOperation(build: false, configuration));

    public Task<BuildResult> GetBuildErrorsAsync(CancellationToken ct) =>
        RunAsync(() => new BuildResult(Succeeded: true, 0, 0, ReadErrorList()));

    public Task<IReadOnlyList<IoDevice>> ListIoDevicesAsync(CancellationToken ct) =>
        RunAsync(() =>
        {
            var sysManager = GetOrCreateSysManager();
            var devices = (IReadOnlyList<IoDevice>?)null;

            // "TIID" is Beckhoff's documented LookupTreeItem shortcut for "I/O Configuration^I/O Devices" —
            // its children are the configured I/O devices, each with a Name and a Disabled flag. This
            // degrades to an empty list with a logged warning rather than throwing, keeping read-only
            // browsing resilient to shell/version differences.
            try
            {
                var ioDevices = new List<IoDevice>();
                var root = ComInvoke(sysManager, "LookupTreeItem", "TIID")!;
                var childCount = Convert.ToInt32(ComGet(root, "ChildCount"));
                for (var i = 1; i <= childCount; i++)
                {
                    // Disabled is a DISABLED_STATE number (0 enabled, 1 disabled, 2 parent disabled), not a
                    // bool: unboxing it as bool threw on the first device and the whole list came back empty.
                    // One unreadable device is skipped, not allowed to hide the others.
                    try
                    {
                        var child = ComGetIndexed(root, "Child", i)!;
                        var state = TryGetInt(() => Convert.ToInt32(ComGet(child, "Disabled")));
                        ioDevices.Add(new IoDevice(
                            (string)ComGet(child, "Name")!,
                            Enabled: state == 0,
                            TreePath: TryGetString(() => (string)ComGet(child, "PathName")!),
                            ChildCount: TryGetInt(() => Convert.ToInt32(ComGet(child, "ChildCount"))),
                            DisabledState: state));
                    }
                    catch (Exception ex) when (!IsComBusy(ex))
                    {
                        _logger.LogWarning(ex, "Could not read I/O device {Index} under TIID; skipping it.", i);
                    }
                }
                devices = ioDevices;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not enumerate I/O devices from ITcSysManager — returning an empty list.");
            }

            return devices ?? [];
        });

    public Task<AutomationOperationResult> ActivateConfigurationAsync(string safetyReason, CancellationToken ct) =>
        RunAsync(() =>
        {
            try
            {
                // ITcSysManager::ActivateConfiguration() takes no arguments — it activates the project's
                // current configuration (the IDE's "Activate Configuration" / "Save to Registry" command).
                // There is no documented concept of multiple named configurations to choose between.
                //
                // The call's S_OK must NOT be taken as "activated": Beckhoff documents it as "the function
                // returned a value", while the implicit build (and license check) it runs can still abort
                // the download silently — a failed build or an expired 7-day trial license both come back
                // as a successful invocation. So after the call we verify the activation actually applied
                // and report NOT-success (with the reason) when it didn't.
                var sysManager = GetOrCreateSysManager();
                var solutionBuild = GetOrCreateDte().Solution.SolutionBuild;

                var licenseBefore = ReadLicenseState(sysManager);

                ComInvoke(sysManager, "ActivateConfiguration");

                var buildAfter = ReadSettledBuildState(solutionBuild, ct);
                var licenseAfter = ReadLicenseState(sysManager) ?? licenseBefore;

                if (buildAfter.HasErrors)
                {
                    return new AutomationOperationResult(Applied: false, Succeeded: false, FormatBuildErrors(buildAfter), safetyReason,
                        "Configuration was NOT activated — the build the activation ran produced errors. Fix the errors, then run activate_configuration again.");
                }

                if (licenseAfter is { NeedsRenewal: true })
                {
                    return new AutomationOperationResult(Applied: false, Succeeded: false, licenseAfter.Detail, safetyReason,
                        "Configuration was NOT activated — the target's trial license needs renewal. Complete the Beckhoff license update (captcha) in the XAE Shell, then run activate_configuration again.");
                }

                return new AutomationOperationResult(Applied: true, Succeeded: true, Error: null, safetyReason, "Activated the project's current configuration.");
            }
            catch (Exception ex)
            {
                return new AutomationOperationResult(Applied: true, Succeeded: false, ex.Message, safetyReason, Detail: null);
            }
        });

    public Task<AutomationOperationResult> RestartTwinCatAsync(string safetyReason, CancellationToken ct) =>
        RunAsync(() =>
        {
            try
            {
                // ITcSysManager::StartRestartTwinCAT() takes no arguments — it starts/restarts the
                // TwinCAT runtime (full cold restart). There is no documented "reload only" variant in
                // the Automation Interface.
                var sysManager = GetOrCreateSysManager();
                ComInvoke(sysManager, "StartRestartTwinCAT");
                return new AutomationOperationResult(Applied: true, Succeeded: true, Error: null, safetyReason, "Requested a TwinCAT restart.");
            }
            catch (Exception ex)
            {
                return new AutomationOperationResult(Applied: true, Succeeded: false, ex.Message, safetyReason, Detail: null);
            }
        });

    public Task<PlcTreeNode?> GetProjectTreeAsync(string? treePath, int maxDepth, CancellationToken ct) =>
        RunAsync(() =>
        {
            try
            {
                // "TIPC" is Beckhoff's documented LookupTreeItem shortcut for the PLC configuration
                // node — the same convention as the "TIID" lookup in ListIoDevicesAsync. Exact child
                // navigation below a given path is otherwise driven entirely by what LookupTreeItem
                // returns, so any valid PathName reported by a previous browse can be passed back in.
                var sysManager = GetOrCreateSysManager();
                var root = ComInvoke(sysManager, "LookupTreeItem", string.IsNullOrWhiteSpace(treePath) ? "TIPC" : treePath)!;
                return WalkTree(sysManager, root, Math.Max(0, maxDepth));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not browse the PLC project tree at '{TreePath}'.", treePath ?? "TIPC");
                return null;
            }
        });

    public Task<PlcObjectCreationResult> CreatePlcObjectAsync(
        string parentTreePath, string name, string kind, string? pouType, string? returnType, string safetyReason, CancellationToken ct) =>
        CreatePlcObjectAsync(parentTreePath, name, kind, new PlcObjectCreateOptions(PouType: pouType, ReturnType: returnType), safetyReason, ct);

    /// <summary>TwinCAT's CreateChild errors name the parent and child types; strip the reflection wrapper around them.</summary>
    private static string UnwrapComMessage(Exception ex)
        => (ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex).Message;

    /// <summary>
    /// Resolves a tree path read-only (LookupTreeItem) and reports what it found — the COM error text
    /// on a miss is surfaced verbatim, since it often hints at the valid sibling/parent names.
    /// </summary>
    public Task<TreePathValidation> ValidateTreePathAsync(string treePath, CancellationToken ct) =>
        RunAsync(() =>
        {
            try
            {
                var item = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", treePath)!;
                var resolvedPath = TryGetString(() => (string)ComGet(item, "PathName")!) ?? treePath;
                var kind = DescribeItem(item);
                return new TreePathValidation(Exists: true, resolvedPath, kind, Error: null);
            }
            catch (Exception ex)
            {
                return new TreePathValidation(Exists: false, TreePath: null, Kind: null, ex.Message);
            }
        });

    public Task<PlcObjectCodeResult> ReadPlcObjectCodeAsync(string treePath, CancellationToken ct) =>
        RunAsync(() =>
        {
            try
            {
                var item = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", treePath)!;
                var kind = DescribeItem(item);

                // The cast/'as' on the RCW is a QueryInterface — it decides what the item supports:
                // POUs (and their method/property/action children) expose both aspects, GVLs/DUTs only
                // the declaration, folders neither.
                var declaration = item is ITcPlcDeclaration decl
                    ? RetryIfComBusy(() => decl.DeclarationText) : null;
                var implementation = item is ITcPlcImplementation impl
                    ? RetryIfComBusy(() => impl.ImplementationText) : null;

                if (declaration is null && implementation is null)
                    return new PlcObjectCodeResult(Succeeded: false, treePath, kind, Declaration: null, Implementation: null,
                        Error: kind is "Visualization"
                            ? $"'{treePath}' is a visualization; read and edit it with read_visualization and set_visualization_properties."
                            : kind is "ExternalType" or "ExternalTypes" or "LibraryReference" or "PlaceholderReference" or "LibraryManager" or "TmcFile" or "PlcTask" or "TaskProgramCall" or "VisualizationManager" or "GlobalTextList" or "ImagePool"
                            ? $"'{treePath}' is a {kind} item, which has no source code."
                            : MissingPlcAspect(treePath, "declaration/implementation"));

                // A fresh read shows the caller the state an edit with a failed rollback left: writes are allowed again.
                Unblock(treePath, descendants: false);
                return new PlcObjectCodeResult(Succeeded: true, treePath, kind, declaration, implementation, Error: null,
                    ImplementationLanguage: implementation is null ? null : GraphicalLanguage(implementation) ?? "ST",
                    ImplementationView: TwinCatMcp.Source.GraphicalCodeRenderer.Render(implementation),
                    DeclarationHash: declaration is null ? null : PlcWriteProtocol.Hash(declaration),
                    ImplementationHash: implementation is null ? null : PlcWriteProtocol.Hash(implementation));
            }
            catch (Exception ex)
            {
                return new PlcObjectCodeResult(Succeeded: false, treePath, Kind: null, Declaration: null, Implementation: null, ex.Message);
            }
        });

    /// <summary>
    /// The language of a graphical implementation (FBD or LD for NWL networks, SFC, CFC), or null for Structured
    /// Text. TwinCAT returns graphical bodies as XML whose root tag is the storage format; ST never starts with a tag.
    /// </summary>
    internal static string? GraphicalLanguage(string? implementationText) => TwinCatMcp.Source.GraphicalCodeRenderer.LanguageOf(implementationText);

    /// <summary>The storage format of a graphical body (NWL holds both FBD and LD), or null for ST.</summary>
    private static string? StorageFormat(string? implementationText) => TwinCatMcp.Source.GraphicalCodeRenderer.RootTag(implementationText);

    public Task<AutomationOperationResult> ImportPlcObjectAsync(
        string parentTreePath, string exportFilePath, string safetyReason, CancellationToken ct) =>
        ImportPlcObjectAsync(parentTreePath, exportFilePath, dryRun: false, safetyReason, ct);

    /// <summary>
    /// PLCopen import. The file is read first (strict encoding, PLCopen root, what it holds) and a file that is not a
    /// PLCopen file is refused before XAE sees it. A dry run stops there and returns what would land where, with the
    /// objects that exist already at a landing path; it changes nothing.
    /// </summary>
    public Task<AutomationOperationResult> ImportPlcObjectAsync(
        string parentTreePath, string exportFilePath, bool dryRun, string safetyReason, CancellationToken ct) =>
        RunAsync(() =>
        {
            PlcOpenManifest manifest;
            string projectPath;
            try
            {
                (projectPath, _) = SplitPlcProjectPath(parentTreePath);
                manifest = PlcOpenManifest.Read(exportFilePath);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return new AutomationOperationResult(Applied: false, Succeeded: false, $"{ex.Message} Nothing was imported.", safetyReason, Detail: null);
            }

            var warnings = manifest.Warnings.ToList();
            var objects = string.Join(", ", manifest.Objects.Select(o => $"{o.Kind} {o.LandingPath}{(o.Language is { } l ? $" ({l})" : "")}" +
                                                                          (o.Children.Count > 0 ? $" with {string.Join(", ", o.Children)}" : "")));
            if (dryRun)
            {
                try
                {
                    var sysManager = GetOrCreateSysManager();
                    ComInvoke(sysManager, "LookupTreeItem", projectPath);
                    foreach (var o in manifest.Objects)
                    {
                        if (TryLookup(sysManager, $"{projectPath}^{o.LandingPath}"))
                            warnings.Add($"'{projectPath}^{o.LandingPath}' exists already. What PlcOpenImport does on a name conflict (error, rename or replace) is not verified; " +
                                         "delete or rename the existing object first if it is to be replaced.");
                    }
                }
                catch (Exception ex)
                {
                    return new AutomationOperationResult(Applied: false, Succeeded: false, $"The PLC project '{projectPath}' could not be resolved: {ex.Message}", safetyReason,
                        Detail: null, warnings);
                }
                return new AutomationOperationResult(Applied: false, Succeeded: true, Error: null, safetyReason,
                    $"Would import '{manifest.Path}' ({manifest.Bytes} bytes, SHA-256 {manifest.Sha256}) into PLC project '{projectPath}': {objects}.",
                    warnings.Count > 0 ? warnings : null);
            }

            try
            {
                // PLCopen XML import on the nested IEC project (see ExportPlcObjectAsync for why the
                // PLCopen route). ITcPlcIECProject::PlcOpenImport(bstrFile, options, bstrSelection,
                // bSubTree): options 0 = none (assumed to fail on a name conflict; not verified),
                // empty selection = everything in the file, bSubTree true = keep folder structure —
                // imported objects land at the paths recorded in the file, relative to the project root.
                var iecProject = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", projectPath)!;
                ComInvoke(iecProject, "PlcOpenImport", manifest.Path, 0, "", true);
                NoteTreeChange($"imported {Path.GetFileName(manifest.Path)} into {projectPath}");
                return new AutomationOperationResult(Applied: true, Succeeded: true, Error: null, safetyReason,
                    $"Imported '{manifest.Path}' into PLC project '{projectPath}' (objects land at the paths recorded in the file): {objects}. Run SaveProject to keep it.",
                    warnings.Count > 0 ? warnings : null);
            }
            catch (Exception ex)
            {
                return new AutomationOperationResult(Applied: true, Succeeded: false, ex.Message, safetyReason, Detail: null);
            }
        });

    /// <summary>
    /// PLCopen export that replaces an existing file, as this overload did before the overwrite option existed. The
    /// other checks of the target still apply. The ExportPlcObject tool uses the overload below, where overwrite is
    /// false by default.
    /// </summary>
    public Task<AutomationOperationResult> ExportPlcObjectAsync(
        string treePath, string exportFilePath, string safetyReason, CancellationToken ct) =>
        ExportPlcObjectAsync(treePath, exportFilePath, overwrite: true, dryRun: false, safetyReason, ct);

    /// <summary>
    /// PLCopen export. Before XAE is called: the tree path resolves, none of its segments holds '.' or ';' (the
    /// selection syntax), and the target is not a TwinCAT file, not inside a PLC project folder of the open solution
    /// and not an existing file unless <paramref name="overwrite"/>. A dry run stops there and says what it would do.
    /// </summary>
    public Task<AutomationOperationResult> ExportPlcObjectAsync(
        string treePath, string exportFilePath, bool overwrite, bool dryRun, string safetyReason, CancellationToken ct) =>
        RunAsync(() =>
        {
            string projectPath, selection, target, kind;
            bool exists;
            try
            {
                (projectPath, var relativePath) = SplitPlcProjectPath(treePath);
                selection = PlcOpenSelection.FromRelativePath(relativePath);
                (target, exists) = PlcExportTarget.Check(exportFilePath, OpenPlcProjectDirectories(), overwrite);
                var item = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", treePath)!;
                kind = DescribeItem(item);
            }
            catch (Exception ex)
            {
                return new AutomationOperationResult(Applied: false, Succeeded: false, $"{ex.Message} Nothing was exported.", safetyReason, Detail: null);
            }

            var what = selection.Length == 0 ? "the whole PLC project" : $"'{treePath}' ({kind}, selection '{selection}')";
            if (dryRun)
                return new AutomationOperationResult(Applied: false, Succeeded: true, Error: null, safetyReason,
                    $"Would export {what} to '{target}'{(exists ? ", replacing the existing file (overwrite=true)" : "")}.");

            try
            {
                // PLC objects (POUs/GVLs/DUTs/folders) export as PLCopen XML via the nested IEC
                // project's PlcOpenExport(bstrFile, bstrSelection) — ITcSmTreeItem::ExportChild is
                // for whole-project zip archives (.tpzip) and rejects individual PLC items
                // ("doesn't specify a zip archive", observed on TwinCAT.XAE.Automation.17.0).
                // The selection is the item's path relative to the PLC project root in DOT notation
                // (e.g. "MyFolder.FB_Sample"), not the caret notation tree paths use.
                var iecProject = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", projectPath)!;
                var before = exists ? File.GetLastWriteTimeUtc(target) : (DateTime?)null;
                ComInvoke(iecProject, "PlcOpenExport", target, selection);
                var file = new FileInfo(target);
                if (!file.Exists || file.Length == 0 || (before is { } b && file.LastWriteTimeUtc == b))
                    return new AutomationOperationResult(Applied: true, Succeeded: false,
                        $"XAE reported no error, but '{target}' {(file.Exists ? file.Length == 0 ? "is empty" : "was not rewritten" : "was not created")}.", safetyReason, Detail: null);
                return new AutomationOperationResult(Applied: true, Succeeded: true, Error: null, safetyReason,
                    $"Exported {what} to '{target}' (PLCopen XML, {file.Length} bytes).");
            }
            catch (Exception ex)
            {
                return new AutomationOperationResult(Applied: true, Succeeded: false, ex.Message, safetyReason, Detail: null);
            }
        });

    /// <summary>The PLC project folders of the open solution; empty when no solution is open or it cannot be read.</summary>
    private IReadOnlyList<string> OpenPlcProjectDirectories()
    {
        if (_openProjectPath is null)
            return [];
        try
        {
            var directories = PlcSourceScope.Directories(_openProjectPath);
            // PlcSourceScope falls back to the solution folder when it finds no PLC project; that folder is not a PLC project folder.
            return directories.Count == 1 && string.Equals(directories[0], Path.GetDirectoryName(Path.GetFullPath(_openProjectPath)), StringComparison.OrdinalIgnoreCase)
                ? []
                : directories;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static bool TryLookup(object sysManager, string treePath)
    {
        try
        {
            return ComInvoke(sysManager, "LookupTreeItem", treePath) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Splits a PLC tree path into the nested IEC project node and the item path relative to it.
    /// Tree paths look like "TIPC^&lt;PlcProject&gt;^&lt;PlcProject&gt; Project^Folder^Item" — the
    /// first three segments address the nested project, the rest the item inside it.
    /// </summary>
    private static (string ProjectPath, string RelativePath) SplitPlcProjectPath(string treePath)
    {
        var segments = treePath.Split('^');
        if (segments.Length < 3)
            throw new ArgumentException(
                $"'{treePath}' is not a path inside a PLC project — expected at least 'TIPC^<project>^<project> Project'.", nameof(treePath));

        return (string.Join('^', segments[..3]), string.Join('^', segments[3..]));
    }

    private static PlcTreeNode WalkTree(object sysManager, object item, int remainingDepth)
    {
        // Convert.ToInt32 rather than a direct cast: numeric properties come back as whatever VARTYPE
        // the shell chose (VT_I2 has been observed for ItemSubType) and unboxing a short as int throws.
        var name = TryGetString(() => (string)ComGet(item, "Name")!) ?? "(unknown)";
        var path = TryGetString(() => (string)ComGet(item, "PathName")!) ?? name;
        var kind = DescribeItem(item);

        IReadOnlyList<PlcTreeNode> children = [];
        if (remainingDepth > 0)
        {
            var list = new List<PlcTreeNode>();
            var count = TryGetInt(() => Convert.ToInt32(ComGet(item, "ChildCount")));
            for (var i = 1; i <= count; i++)
            {
                var child = ComGetIndexed(item, "Child", i)!;
                list.Add(WalkTree(sysManager, child, remainingDepth - 1));
            }

            // A PLC project node does NOT enumerate its nested IEC project — the node where
            // POUs/GVLs/DUTs live and where CreatePlcObject parents belong — among its children
            // (only '<name> Instance' shows up). Probe for it by Beckhoff's naming convention
            // ('<path>^<name> Project') and graft it in, so browsing yields the tree paths the
            // mutation tools actually accept instead of a dead end.
            var nestedProjectPath = $"{path}^{name} Project";
            if (!list.Any(c => string.Equals(c.TreePath, nestedProjectPath, StringComparison.OrdinalIgnoreCase))
                && TryLookupTreeItem(sysManager, nestedProjectPath) is { } nestedProject)
            {
                list.Add(WalkTree(sysManager, nestedProject, remainingDepth - 1));
            }

            if (list.Count > 0)
                children = list;
        }

        return new PlcTreeNode(name, path, kind, children);
    }

    private static object? TryLookupTreeItem(object sysManager, string treePath)
    {
        try { return ComInvoke(sysManager, "LookupTreeItem", treePath); }
        catch { return null; } // a miss throws — absence is the expected answer for most nodes
    }

    // IEC objects expose 601/602/.../615 as ItemType; ItemSubType can be zero in 4024.
    private static string DescribeItem(object item)
    {
        var type = TryGetInt(() => Convert.ToInt32(ComGet(item, "ItemType")));
        return DescribeTreeItemKind(type, TryGetInt(() => Convert.ToInt32(ComGet(item, "ItemSubType"))));
    }

    internal static string DescribeTreeItemKind(int type, int subType) =>
        PlcObjectKinds.Describe(type >= 600 && type <= 699 ? type : subType);

    private static string MissingPlcAspect(string treePath, string aspect) =>
        $"'{treePath}' does not expose its {aspect} COM interface. If this is a valid PLC object, " +
        $"check COM interface registration and use an MCP process matching XAE bitness. " +
        $"Current MCP process: {IntPtr.Size * 8}-bit. No source was changed.";

    /// <summary>
    /// Snapshot of the IDE's build state: error/warning counts from the error list plus the number of
    /// projects that failed in the last build (<c>SolutionBuild.LastBuildInfo</c>).
    /// </summary>
    private sealed record BuildState(int ErrorCount, int WarningCount, int FailedProjects, IReadOnlyList<BuildErrorInfo> Errors)
    {
        public bool HasErrors => ErrorCount > 0 || FailedProjects > 0;
    }

    /// <summary>Best-effort license-state probe of the target, as far as the XAE project tree reports it.</summary>
    private sealed record LicenseState(bool NeedsRenewal, string Detail);

    private BuildResult RunBuildOperation(bool build, string? configuration)
    {
        var dte = GetOrCreateDte();
        // A shell that is still loading or saving rejects these calls as busy (seen in the probes right after a
        // write): every COM call before the build retries like the build itself.
        dynamic solutionBuild = RetryIfComBusy(() => (object)dte.Solution.SolutionBuild);

        if (!string.IsNullOrWhiteSpace(configuration))
        {
            // EnvDTE Item(string) accepts a configuration name, not Name|Platform.
            // Enumerate SolutionConfiguration2 and select both fields before changing state.
            dynamic configurations = RetryIfComBusy(() => (object)solutionBuild.SolutionConfigurations);
            var available = new List<(string Name, string Platform)>();
            var configurationCount = RetryIfComBusy(() => (int)configurations.Count);
            for (var i = 1; i <= configurationCount; i++)
            {
                var at = i;
                available.Add(RetryIfComBusy(() =>
                {
                    dynamic candidate = configurations.Item(at);
                    return ((string)candidate.Name, (string)candidate.PlatformName);
                }));
            }
            var index = SolutionConfigurationSelection.Select(configuration, available);
            RetryIfComBusy(() => configurations.Item(index).Activate());
        }

        // Positional arguments: the wait parameter is named differently per method (Build's is
        // 'WaitForBuildToFinish', Clean's is 'WaitForClean') and a wrong name surfaces as
        // DISP_E_UNKNOWNNAME from the dynamic binder's named-parameter lookup.
        if (build)
            RetryIfComBusy(() => solutionBuild.Build(true));
        else
            RetryIfComBusy(() => solutionBuild.Clean(true));

        var state = ReadBuildState(solutionBuild);
        return new BuildResult(Succeeded: !state.HasErrors, state.ErrorCount, state.WarningCount, state.Errors);
    }

    /// <summary>
    /// Captures the build state the way build/clean tools report it: errors/warnings from the error list
    /// plus the number of projects that failed in the last build. Shared by <see cref="RunBuildOperation"/>
    /// and the post-activation verification in <see cref="ActivateConfigurationAsync"/>.
    /// </summary>
    private BuildState ReadBuildState(dynamic solutionBuild)
    {
        var errors = ReadErrorList();
        var errorCount = errors.Count(e => string.Equals(e.Severity, "Error", StringComparison.OrdinalIgnoreCase));
        var warningCount = errors.Count(e => string.Equals(e.Severity, "Warning", StringComparison.OrdinalIgnoreCase));

        // The error list is best-effort (not every shell exposes it — see ReadErrorList), so don't
        // let an unreadable list masquerade as success: LastBuildInfo is the number of projects that
        // failed in the last build and lives on the base SolutionBuild interface.
        var failedProjects = TryGetInt(() => Convert.ToInt32(solutionBuild.LastBuildInfo));

        return new BuildState(errorCount, warningCount, failedProjects, errors);
    }

    private List<BuildErrorInfo> ReadErrorList()
    {
        var errors = new List<BuildErrorInfo>();
        if (_dte is not { } dte)
            return errors;

        try
        {
            // 'ToolWindows' lives on the DTE2 interface; some shells' DTE objects don't resolve it
            // by name (observed on TcXaeShell.DTE.17.0). The Windows collection is on the base DTE
            // interface, so go through it with the error list's well-known window kind GUID
            // (EnvDTE80.WindowKinds.vsWindowKindErrorList). In a headless/automation-controlled
            // shell that window may not exist yet — force-create it via the IDE command first.
            const string vsWindowKindErrorList = "{D78612C7-9962-4B83-95D9-268046DAD23A}";
            dynamic errorList;
            try
            {
                errorList = dte.Windows.Item(vsWindowKindErrorList).Object;
            }
            catch
            {
                try
                {
                    dte.ExecuteCommand("View.ErrorList");
                    errorList = dte.Windows.Item(vsWindowKindErrorList).Object;
                }
                catch
                {
                    errorList = dte.ToolWindows.ErrorList;
                }
            }

            dynamic items = errorList.ErrorItems;
            int count = items.Count;

            for (var i = 1; i <= count; i++)
            {
                dynamic item = items.Item(i);
                errors.Add(new BuildErrorInfo(
                    Severity: ErrorLevelToSeverity((int)item.ErrorLevel),
                    Description: (string)item.Description,
                    Project: TryGetString(() => (string)item.Project),
                    FileName: TryGetString(() => (string)item.FileName),
                    Line: TryGetInt(() => (int)item.Line)));
            }
        }
catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the error list from the XAE Shell.");
            }

            return errors;
        }

    /// <summary>
    /// Reads the post-activation build state, letting the shell's error list settle first: although
    /// <c>ActivateConfiguration</c> is documented synchronous, the IDE reflects the build it ran into
    /// the error list asynchronously — reading too early could mistake an error-laden path for a clean
    /// one. Polls until two consecutive reads agree (or a bounded number of attempts elapse).
    /// </summary>
    private BuildState ReadSettledBuildState(dynamic solutionBuild, CancellationToken ct, int attempts = 6, int delayMs = 2000)
    {
        var current = ReadBuildState(solutionBuild);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(delayMs);
            var next = ReadBuildState(solutionBuild);
            if (next.ErrorCount == current.ErrorCount
                && next.WarningCount == current.WarningCount
                && next.FailedProjects == current.FailedProjects)
                return next;
            current = next;
        }

        return current;
    }

    private static string FormatBuildErrors(BuildState state)
    {
        var errors = state.Errors
            .Where(e => string.Equals(e.Severity, "Error", StringComparison.OrdinalIgnoreCase))
            .Take(5)
            .Select(e => string.IsNullOrEmpty(e.Project) ? e.Description : $"{e.Description} ({e.Project})")
            .ToList();

        var detail = errors.Count > 0
            ? string.Join(" | ", errors)
            : $"the error list was unreadable, but LastBuildInfo reported {state.FailedProjects} failed project(s)";

        return $"{state.ErrorCount} error(s), {state.FailedProjects} failed project(s) — {detail}";
    }

    /// <summary>
    /// Best-effort probe of whether the target needs a trial-license renewal, read from the XAE project
    /// tree's license node (mirroring <see cref="ListIoDevicesAsync"/>'s defensive shape). Tried at both
    /// the documented 'TISY' shortcut and the literal 'SYSTEM' path, with both 'License'/'Licenses'
    /// spellings. Returns <c>null</c> when the state cannot be determined — a license state we cannot read
    /// is only used to explain a failure, never to fabricate one.
    /// </summary>
    private LicenseState? ReadLicenseState(object sysManager)
    {
        try
        {
            var anyNodeFound = false;
            var trialCandidates = new List<string>();

            foreach (var licensePath in new[] { "TISY^License", "TISY^Licenses", "SYSTEM^License", "SYSTEM^Licenses" })
            {
                if (TryLookupTreeItem(sysManager, licensePath) is not { } licenseNode)
                    continue;

                anyNodeFound = true;
                var count = TryGetInt(() => Convert.ToInt32(ComGet(licenseNode, "ChildCount")));
                for (var i = 1; i <= count; i++)
                {
                    if (TryGetComChild(licenseNode, i) is not { } child)
                        continue;

                    var name = TryGetString(() => (string)ComGet(child, "Name")!) ?? "";
                    var comment = TryGetString(() => (string)ComGet(child, "Comment")!);
                    var text = $"{name} {comment}".Trim();
                    if (TrialLicenseNameMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
                        trialCandidates.Add(text);
                }
            }

            if (trialCandidates.Count > 0)
            {
                foreach (var candidate in trialCandidates)
                {
                    if (TrialRenewalRequiredMarkers.Any(m => candidate.Contains(m, StringComparison.OrdinalIgnoreCase)))
                        return new LicenseState(true,
                            $"The 7-day trial license on the target needs renewal ('{candidate.Trim()}') — Beckhoff requires a manual license update (captcha) in the XAE Shell.");
                }

                return new LicenseState(false, "Trial license present with no renewal markers detected.");
            }

            return anyNodeFound
                ? new LicenseState(false, "No trial-license node found under the license tree; assuming a valid license is installed.")
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read license state from the XAE project tree.");
            return null;
        }
    }

    private static object? TryGetComChild(object parent, int index)
    {
        try { return ComGetIndexed(parent, "Child", index); }
        catch { return null; }
    }

    private static string ErrorLevelToSeverity(int errorLevel) => errorLevel switch
    {
        4 => "Error",   // vsBuildErrorLevelHigh
        3 => "Warning", // vsBuildErrorLevelMedium
        _ => "Message", // vsBuildErrorLevelLow
    };

    private dynamic GetOrCreateDte()
    {
        if (_dte is not null)
        {
            RefreshAttachedProject();
            return _dte;
        }

        // Guarded at the RunAsync entry point by EnsureSupportedPlatform — every path that reaches here has
        // already confirmed OperatingSystem.IsWindows(), so the platform-compatibility warnings below are
        // false positives (covers DiscoverDteProgId's registry access and Type.GetTypeFromProgID).
#pragma warning disable CA1416
        var configured = string.IsNullOrWhiteSpace(_options.DteProgId) ? null : _options.DteProgId.Trim();
        if (configured is not null && !configured.StartsWith("TcXaeShell.DTE.", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Automation:DteProgId '{configured}' is not an XAE Shell ProgID (TcXaeShell.DTE.<version>).");
        var progId = configured ?? DiscoverDteProgId()
            ?? throw new InvalidOperationException(
                "No 'TcXaeShell.DTE.<version>' COM ProgID is registered on this machine — " +
                "is the TwinCAT XAE Shell installed here? (Automation requires a local install; " +
                "see HKEY_CLASSES_ROOT for 'TcXaeShell.DTE.*' entries to confirm.)");

        _logger.LogInformation("Creating XAE Shell DTE instance via {Source} ProgID '{ProgId}'.", configured is null ? "auto-detected" : "configured", progId);
        // The process this server launches is the only one it may ever terminate (TerminateOwnedXaeAsync).
        var existing = System.Diagnostics.Process.GetProcessesByName("TcXaeShell").Select(p => p.Id).ToHashSet();
        var type = Type.GetTypeFromProgID(progId)
            ?? throw new InvalidOperationException($"COM ProgID '{progId}' is not registered on this machine.");
        dynamic dte = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException($"Activator.CreateInstance returned null for ProgID '{progId}'.");
#pragma warning restore CA1416

        // A freshly-launched Visual-Studio-based shell rejects its first several incoming calls with
        // RPC_E_CALL_REJECTED while it finishes its own startup and starts pumping messages — a long
        // -documented DTE automation quirk. Absorb that here with a cheap read-only property access so
        // every caller of GetOrCreateDte() gets back a DTE that's actually ready to be driven.
        _logger.LogInformation("Waiting for the XAE Shell to finish starting up...");
        RetryIfComBusy(() => { _ = (string)dte.Name; });
        var launched = System.Diagnostics.Process.GetProcessesByName("TcXaeShell").Select(p => p.Id).Where(id => !existing.Contains(id)).ToList();
        _ownedProcessId = launched.Count == 1 ? launched[0] : null;

        // A DTE created via Activator.CreateInstance starts in "automation controlled" mode: it stays
        // invisible regardless of MainWindow.Visible and quits as soon as this process disconnects.
        // Setting UserControl = true makes the shell behave like a normal interactively-launched
        // instance — required for ShowIde to actually display the window.
        if (_options.ShowIde)
            dte.UserControl = true;

        // A modal dialog (license reminder, project-upgrade prompt, ...) would block the STA thread
        // forever when nobody is watching the IDE — tell the shell to fail the operation instead.
        try { dte.SuppressUI = !_options.ShowIde; } catch { /* not all shell versions expose it */ }

        _dte = dte;
        _ownsDte = true;
        return _dte;
    }

    /// <summary>
    /// Scans HKEY_CLASSES_ROOT for whatever 'TcXaeShell.DTE.&lt;version&gt;' COM ProgID is actually
    /// registered on this machine. Beckhoff registers one such ProgID per installed XAE Shell
    /// generation (e.g. "TcXaeShell.DTE.15.0" for VS2017-based shells) and the exact string varies
    /// across TwinCAT versions — discovering it directly means a deployment never has to find and
    /// configure it by hand. If more than one generation is installed side by side, the highest
    /// version number is preferred as the most likely active one. Returns null if none is found.
    ///
    /// Only ever called from <see cref="GetOrCreateDte"/>, which every caller reaches through
    /// <c>RunAsync</c> → <c>EnsureSupportedPlatform</c> — so the registry/COM access here is always
    /// on Windows, making the platform-compatibility warnings below false positives.
    /// </summary>
    private static string? DiscoverDteProgId()
    {
#pragma warning disable CA1416
        return Registry.ClassesRoot.GetSubKeyNames()
            .Where(name => name.StartsWith("TcXaeShell.DTE.", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(name => Version.TryParse(name["TcXaeShell.DTE.".Length..], out var version) ? version : new Version(0, 0))
            .FirstOrDefault(name => Type.GetTypeFromProgID(name) is not null);
#pragma warning restore CA1416
    }

    private const int RpcECallRejected = unchecked((int)0x80010001);
    private const int RpcEServerCallRetryLater = unchecked((int)0x8001010A);

    /// <summary>
    /// Retries <paramref name="action"/> while it fails with RPC_E_CALL_REJECTED (0x80010001) or
    /// RPC_E_SERVERCALL_RETRYLATER (0x8001010A) — the HRESULTs a busy or still-starting COM server (like
    /// a freshly-launched DTE) returns to reject an incoming call outright. The documented alternative is
    /// registering an <c>IOleMessageFilter</c>, which needs a COM interop type unavailable at compile time
    /// here (see the class doc comment on why this project can't reference TwinCAT's interop assemblies).
    /// A simple sleep-and-retry loop is the standard pragmatic workaround and is generous enough
    /// (<paramref name="maxAttempts"/> × <paramref name="delayMs"/> ≈ 30s by default) to cover a slow
    /// IDE startup.
    /// </summary>
    // 120 × 500ms ≈ 60s: enough to ride out not just IDE startup but also the post-restart window —
    // after StartRestartTwinCAT the shell can keep rejecting calls for well over 30 seconds while it
    // reconnects to the runtime.
    private static void RetryIfComBusy(Action action, int maxAttempts = 120, int delayMs = 500) =>
        RetryIfComBusy<object?>(() => { action(); return null; }, maxAttempts, delayMs);

    private static T RetryIfComBusy<T>(Func<T> func, int maxAttempts = 120, int delayMs = 500)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return func();
            }
            catch (COMException ex) when ((ex.HResult == RpcECallRejected || ex.HResult == RpcEServerCallRetryLater) && attempt < maxAttempts)
            {
                Thread.Sleep(delayMs);
            }
            catch (MissingMemberException ex) when (attempt < maxAttempts &&
                (ex.Message.Contains("0x80010001", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("0x8001010A", StringComparison.OrdinalIgnoreCase)))
            {
                // The dynamic binder reports a call rejected during name lookup as "Could not get dispatch ID for
                // <member> (error: 0x80010001)": the same busy shell, in a different exception.
                Thread.Sleep(delayMs);
            }
        }
    }

    private object GetOrCreateSysManager()
    {
        RefreshAttachedProject();
        if (_sysManager is not null)
            return _sysManager;

        if (_openProjectPath is null)
            throw new InvalidOperationException("No XAE project is open — call OpenProject first.");

        var dte = GetOrCreateDte();

        // The whole resolution retries on COM-busy: right after Solution.Open the shell may still be
        // loading the tsproj in the background and rejects calls — without the retry, a busy
        // rejection inside the probe would be misread as "this project has no sys manager".
        _sysManager = RetryIfComBusy(() => ResolveSysManager(dte, _selectedTwinCatProject));
        return _sysManager;
    }

    /// <summary>
    /// Every project in the solution with its name and file path, including projects inside solution folders.
    /// Projects that refuse a property are skipped instead of failing the caller: a TwinCAT connectivity
    /// project (OPC UA Server, .tcconnproj) throws NotImplementedException for FullName, which used to break
    /// list_twincat_projects for a whole solution.
    /// </summary>
    internal static IEnumerable<(string Name, string Path, object Project)> EnumerateSolutionProjects(object dteObject)
    {
        const string SolutionFolderKind = "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}";
        var pending = new Stack<object>();
        dynamic dte = dteObject;
        dynamic projects = dte.Solution.Projects;
        var count = TryGetInt(() => (int)projects.Count);
        for (var i = count; i >= 1; i--)
        {
            var index = i;
            if (TryGet(() => (object)projects.Item(index)) is { } project)
                pending.Push(project);
        }

        while (pending.Count > 0)
        {
            dynamic project = pending.Pop();
            if (string.Equals(TryGetString(() => (string)project.Kind), SolutionFolderKind, StringComparison.OrdinalIgnoreCase))
            {
                var items = TryGet(() => (object)project.ProjectItems);
                var itemCount = items is null ? 0 : TryGetInt(() => (int)((dynamic)items).Count);
                for (var i = itemCount; i >= 1; i--)
                {
                    var index = i;
                    if (TryGet(() => (object)((dynamic)items!).Item(index).SubProject) is { } sub)
                        pending.Push(sub);
                }
                continue;
            }

            var name = TryGetString(() => (string)project.Name);
            var path = TryGetString(() => (string)project.FullName);
            if (name is not null && path is not null)
                yield return (name, path, project);
        }
    }

    private static T? TryGet<T>(Func<T> read) where T : class
    {
        try { return read(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    internal static IEnumerable<(string Name, string Path, object Project)> EnumerateTwinCatProjects(object dte)
    {
        foreach (var project in EnumerateSolutionProjects(dte))
        {
            if (project.Path.EndsWith(".tsproj", StringComparison.OrdinalIgnoreCase))
                yield return project;
        }
    }

    /// <summary>How long a selected TwinCAT project may be missing from the solution while XAE reloads it.</summary>
    internal static TimeSpan ProjectReloadWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Calls <paramref name="find"/> until it returns a value or <paramref name="bound"/> has passed. A project that
    /// XAE reloads (a project pinned to a TwinCAT version is reloaded after it is opened) is missing from the
    /// solution for a few seconds; that is not the same as a project that was removed.
    /// </summary>
    internal static T? WaitFor<T>(Func<T?> find, TimeSpan bound, TimeSpan step, Action<TimeSpan>? sleep = null) where T : class
    {
        sleep ??= Thread.Sleep;
        var waited = TimeSpan.Zero;
        while (true)
        {
            if (find() is { } found)
                return found;
            if (waited >= bound)
                return null;
            sleep(step);
            waited += step;
        }
    }

    private static object ResolveSysManager(dynamic dte, string? projectName = null)
    {
        // Prefer the project whose file is the TwinCAT system project (.tsproj) — Projects.Item(1)
        // alone would break the day the solution also contains a non-TwinCAT project.
        object? FindProject()
        {
            foreach (var candidate in EnumerateTwinCatProjects((object)dte))
            {
                if (projectName is null || string.Equals(candidate.Name, projectName, StringComparison.OrdinalIgnoreCase))
                    return candidate.Project;
            }
            return null;
        }
        dynamic? tcProject = projectName is null ? FindProject() : WaitFor(FindProject, ProjectReloadWait, TimeSpan.FromMilliseconds(500));
        if (tcProject is null && projectName is not null)
            throw new InvalidOperationException($"TwinCAT project '{projectName}' is no longer available (waited {ProjectReloadWait.TotalSeconds:0} s for a reload). Select a project again.");
        tcProject ??= dte.Solution.Projects.Item(1);

        // Beckhoff's documented Automation Interface pattern: the ITcSysManager IS the tsproj
        // project's automation object — `sysMan = (ITcSysManager)project.Object` (InfoSys
        // tc3_automationinterface, "Opening and activating existing configurations"). The legacy
        // ProjectItems.Item("SYSTEM").Object route is undocumented but kept as a fallback; the
        // LooksLikeSysManager probe lets whichever route yields a real sys manager self-select.
        object? sysManager = null;
        try { sysManager = (object)tcProject!.Object; } catch (Exception ex) when (!IsComBusy(ex)) { /* probe + fallback below */ }
        if (sysManager is null || !LooksLikeSysManager(sysManager))
            sysManager = TryGetSystemItemObject(tcProject!);

        if (sysManager is null || !LooksLikeSysManager(sysManager))
            throw new InvalidOperationException(
                "Could not obtain ITcSysManager from the open project — neither project.Object nor the " +
                "legacy SYSTEM project-item exposed an object with a 'LookupTreeItem' member. Is the open " +
                "solution a TwinCAT XAE project?");

        return sysManager;
    }

    private static bool IsComBusy(Exception ex) =>
        ex.HResult is RpcECallRejected or RpcEServerCallRetryLater;

    private static object? TryGetSystemItemObject(dynamic project)
    {
        try { return (object)project.ProjectItems.Item("SYSTEM").Object; }
        catch (Exception ex) when (!IsComBusy(ex)) { return null; }
    }

    /// <summary>
    /// Cheap sanity probe: resolves the DISPID of a known <c>ITcSysManager</c> member from the
    /// candidate's own type info without invoking anything — distinguishes the real sys manager from
    /// some other automation object (e.g. a plain tree item or VS project wrapper).
    /// </summary>
    private static bool LooksLikeSysManager(object candidate)
    {
        try
        {
            var dispatch = (IDispatch)candidate;
            dispatch.GetTypeInfo(0, 0, out var typeInfo);
            return TryFindDispId(ResolveDispatchTypeInfo(typeInfo), "LookupTreeItem", depth: 0, [], out _);
        }
        catch (Exception ex) when (!IsComBusy(ex))
        {
            // "Busy" must propagate to the caller's retry loop — swallowing it here would misread a
            // still-loading shell as "this object is not the sys manager".
            return false;
        }
    }

    /// <summary>
    /// Standard COM <c>IDispatch</c> (IID 00020400-0000-0000-C000-000000000046) — a fixed, universal COM
    /// interface ID (not Beckhoff-specific), so it can be declared here without a TwinCAT interop
    /// reference. Used to call <c>GetTypeInfo</c> (to resolve a member's DISPID from the object's own
    /// type library, since <c>GetIDsOfNames</c> is unreliable here — see <see cref="ComMember"/>) and
    /// <c>Invoke</c> (to actually call/get it).
    /// </summary>
    [ComImport]
    [Guid("00020400-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDispatch
    {
        void GetTypeInfoCount(out int count);

        void GetTypeInfo(int index, int lcid, out ITypeInfo typeInfo);

        // Not called directly — declared only to occupy IDispatch vtable slot 5 so Invoke lands on slot 6.
        void GetIDsOfNames(ref Guid riid, [In, MarshalAs(UnmanagedType.LPArray)] string[] names, int count, int lcid, [Out, MarshalAs(UnmanagedType.LPArray)] int[] dispIds);

        // PreserveSig so a failing call still marshals the out EXCEPINFO back — with implicit HRESULT
        // translation the CLR throws before excepInfo is readable, dropping the COM server's actual
        // error text (bstrDescription). ComMember turns the raw HRESULT into a descriptive exception.
        [PreserveSig]
        int Invoke(int dispIdMember, ref Guid riid, int lcid, ushort flags, ref DISPPARAMS dispParams, out object? result, out EXCEPINFO excepInfo, out uint argErr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPPARAMS
    {
        public IntPtr rgvarg;
        public IntPtr rgdispidNamedArgs;
        public int cArgs;
        public int cNamedArgs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXCEPINFO
    {
        public ushort wCode;
        public ushort wReserved;
        [MarshalAs(UnmanagedType.BStr)] public string? bstrSource;
        [MarshalAs(UnmanagedType.BStr)] public string? bstrDescription;
        [MarshalAs(UnmanagedType.BStr)] public string? bstrHelpFile;
        public uint dwHelpContext;
        public IntPtr pvReserved;
        public IntPtr pfnDeferredFillIn;
        public int scode;
    }

    /// <summary>
    /// <c>ITcPlcDeclaration</c> — the declaration-text aspect of a PLC tree item (POU/GVL/DUT, or a
    /// method/property/action child item). Unlike <c>ITcSmTreeItem</c> (which is dual), this is a raw
    /// IUnknown-derived oleautomation interface (verified against TCatSysManager.tlb 2.1), so the
    /// <see cref="IDispatch"/>/<see cref="ComMember"/> plumbing cannot reach it — instead, casting the
    /// tree-item RCW to this declaration performs a QueryInterface for the hardcoded IID and calls
    /// straight through the vtable, exactly what Beckhoff's official TcatSysManagerLib interop does.
    /// Member order MUST match the typelib's vtable order — a wrong order would silently call the
    /// wrong slot (e.g. put where get sits).
    /// </summary>
    [ComImport]
    [Guid("E937E819-2185-420D-91C0-3D8136FCC517")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITcPlcDeclaration
    {
        string DeclarationText
        {
            [return: MarshalAs(UnmanagedType.BStr)] get;
            [param: MarshalAs(UnmanagedType.BStr)] set;
        }
    }

    /// <summary>
    /// <c>ITcPlcImplementation</c> — the implementation-text aspect of a PLC tree item. Same raw
    /// IUnknown/QI-by-cast contract as <see cref="ITcPlcDeclaration"/>; GVLs/DUTs/folders fail the QI
    /// (they have no executable body). <c>ImplementationXml</c> and <c>Language</c> are never called —
    /// they are declared only to keep <c>ImplementationText</c>'s accessors on the correct vtable slots.
    /// </summary>
    [ComImport]
    [Guid("1E70BCEE-A064-4A22-A408-9EA73954AF16")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITcPlcImplementation
    {
        string ImplementationText
        {
            [return: MarshalAs(UnmanagedType.BStr)] get;
            [param: MarshalAs(UnmanagedType.BStr)] set;
        }

        string ImplementationXml
        {
            [return: MarshalAs(UnmanagedType.BStr)] get;
            [param: MarshalAs(UnmanagedType.BStr)] set;
        }

        int Language { get; set; }
    }

    [DllImport("oleaut32.dll")]
    private static extern void VariantClear(IntPtr pvarg);

    private const ushort DispatchMethod = 0x1;
    private const ushort DispatchPropertyGet = 0x2;

    // sizeof(VARIANT): 16 on 32-bit but 24 on 64-bit (8-byte vt/reserved header plus a union whose
    // largest member, BRECORD, is two pointers). Marshal.GetNativeVariantForObject writes — and the
    // callee reads rgvarg as an array with — full native VARIANTs, so the stride must match the
    // process bitness; a 16-byte stride on x64 makes every call with 2+ arguments hand the COM server
    // overlapping garbage variants (observed as "Specified OLE variant is invalid" / DISP_E errors).
    private static readonly int VariantSize = IntPtr.Size == 8 ? 24 : 16;

    private const int DispEException = unchecked((int)0x80020009);
    private const int DispETypeMismatch = unchecked((int)0x80020005);
    private const int DispEParamNotFound = unchecked((int)0x80020004);

    /// <summary>Invokes a method on an <c>ITcSysManager</c>/<c>ITcSmTreeItem</c> COM object by name.</summary>
    private static object? ComInvoke(object comObject, string methodName, params object?[] args) =>
        ComMember(comObject, methodName, DispatchMethod, args);

    /// <summary>
    /// Reads a property on an <c>ITcSysManager</c>/<c>ITcSmTreeItem</c> COM object by name. Passes
    /// METHOD|PROPERTYGET together — the standard OLE Automation read idiom (what VB and the C#
    /// dynamic binder send), since accessors are declared as INVOKE_FUNC in some typelib versions.
    /// </summary>
    private static object? ComGet(object comObject, string propertyName) =>
        ComMember(comObject, propertyName, DispatchMethod | DispatchPropertyGet, []);

    /// <summary>Reads an indexed property (e.g. <c>ITcSmTreeItem.Child[i]</c>) by name.</summary>
    private static object? ComGetIndexed(object comObject, string propertyName, int index) =>
        ComMember(comObject, propertyName, DispatchMethod | DispatchPropertyGet, [index]);

    /// <summary>
    /// Invokes (or reads) a member on an <c>ITcSysManager</c>/<c>ITcSmTreeItem</c> COM object by DISPID,
    /// resolving that DISPID from the object's own type-library info instead of <c>dynamic</c>'s runtime
    /// <c>IDispatch::GetIDsOfNames</c> lookup.
    ///
    /// TwinCAT's <c>IDispatch::GetIDsOfNames</c> implementation does not resolve members of
    /// <c>ITcSysManager</c>/<c>ITcSmTreeItem</c> by name — including <c>ActivateConfiguration</c>,
    /// <c>StartRestartTwinCAT</c>, and <c>CreateChild</c> — so calling them via <c>dynamic</c> throws
    /// <c>RuntimeBinderException: 'System.__ComObject' does not contain a definition for '...'</c> even
    /// though the member exists. The DISPID looked up here from <see cref="ITypeInfo.GetFuncDesc"/> /
    /// <see cref="ITypeInfo.GetDocumentation"/> is the same DISPID the object's own
    /// <c>IDispatch::Invoke</c> recognizes, so calling <c>Invoke</c> directly with it works regardless of
    /// the broken name lookup. Use this (and <see cref="ComInvoke"/>/<see cref="ComGet"/>/
    /// <see cref="ComGetIndexed"/>) for all <c>ITcSysManager</c>/<c>ITcSmTreeItem</c> member access —
    /// including any future IO-mapping tools — so a plain <c>dynamic</c> call doesn't reintroduce this
    /// failure mode.
    /// </summary>
#pragma warning disable CA1416 // only ever reached via RunAsync -> EnsureSupportedPlatform on Windows
    private static object? ComMember(object comObject, string memberName, ushort invokeFlags, object?[] args) =>
        // The shell rejects incoming COM calls with RPC_E_CALL_REJECTED whenever it is busy — most
        // notably while it is still loading a freshly-opened project in the background. A rejected
        // call never started executing, so retrying is safe even for mutating members.
        RetryIfComBusy(() => ComMemberCore(comObject, memberName, invokeFlags, args));

    // Dispatch property setters use invokeFlags = 0x4 (DISPATCH_PROPERTYPUT) and the named
    // DISPID_PROPERTYPUT (-3) argument below. Do NOT use this for ITcPlcDeclaration/
    // ITcPlcImplementation members: those interfaces are raw IUnknown (no dispinterface), and DISPIDs
    // are interface-scoped — invoking a foreign DISPID against the default dispatch interface can
    // silently hit an unrelated member. Use the [ComImport] cast route instead (see those interfaces).
    private static object? ComMemberCore(object comObject, string memberName, ushort invokeFlags, object?[] args)
    {
        var dispatch = (IDispatch)comObject;
        dispatch.GetTypeInfo(0, 0, out var typeInfo);
        var dispId = FindDispId(ResolveDispatchTypeInfo(typeInfo), memberName);

        var argCount = args.Length;
        var variants = argCount > 0 ? Marshal.AllocHGlobal(VariantSize * argCount) : IntPtr.Zero;
        var namedArgument = IntPtr.Zero;
        try
        {
            // Zero the whole buffer first so that if packing throws partway through, the finally
            // block's VariantClear sees VT_EMPTY instead of uninitialized heap garbage.
            for (var offset = 0; offset < VariantSize * argCount; offset += 8)
                Marshal.WriteInt64(variants, offset, 0);

            // DISPPARAMS arguments are passed in reverse order.
            for (var i = 0; i < argCount; i++)
                Marshal.GetNativeVariantForObject(args[argCount - 1 - i], variants + i * VariantSize);

            if ((invokeFlags & 0x4) != 0)
            {
                namedArgument = Marshal.AllocHGlobal(sizeof(int));
                Marshal.WriteInt32(namedArgument, -3); // DISPID_PROPERTYPUT
            }
            var dispParams = new DISPPARAMS { rgvarg = variants, rgdispidNamedArgs = namedArgument, cArgs = argCount, cNamedArgs = namedArgument == IntPtr.Zero ? 0 : 1 };
            var iidNull = Guid.Empty;
            var hr = dispatch.Invoke(dispId, ref iidNull, 0, invokeFlags, ref dispParams, out var result, out var excepInfo, out var argErr);

            if (hr == DispEException)
            {
                // The COM server filled EXCEPINFO with its own error report — surface it verbatim,
                // since "Exception occurred (0x80020009)" alone is useless for diagnosing tool failures.
                var code = excepInfo.scode != 0 ? excepInfo.scode : excepInfo.wCode;
                throw new COMException(
                    $"COM member '{memberName}' raised an error: {excepInfo.bstrDescription ?? "(no description provided)"} " +
                    $"(source: {excepInfo.bstrSource ?? "unknown"}, code: 0x{code:X8})",
                    code != 0 ? code : hr);
            }

            if (hr < 0)
            {
                var argHint = hr is DispETypeMismatch or DispEParamNotFound
                    ? $" (argErr index {argErr}, counting from the last argument — rgvarg is reversed)"
                    : ".";
                throw new COMException($"COM member '{memberName}' failed with HRESULT 0x{hr:X8}{argHint}", hr);
            }

            return result;
        }
        finally
        {
            if (namedArgument != IntPtr.Zero)
                Marshal.FreeHGlobal(namedArgument);
            for (var i = 0; i < argCount; i++)
                VariantClear(variants + i * VariantSize);
            if (variants != IntPtr.Zero)
                Marshal.FreeHGlobal(variants);
        }
    }

    /// <summary>
    /// Some COM objects' <c>IDispatch::GetTypeInfo(0, ...)</c> hands back the type info for their
    /// <em>coclass</em> (e.g. <c>TcSysManager</c>) rather than the dispatch interface they actually expose
    /// (<c>ITcSysManager3</c>) — a coclass's <c>TYPEATTR.cFuncs</c> is always 0 (it lists implemented
    /// interfaces, not methods), which is why <see cref="FindDispId"/> would otherwise fail with "does not
    /// declare a member" for every member. When that happens, walk the coclass's implemented interfaces
    /// and use the default (non-source) one instead.
    /// </summary>
    private static ITypeInfo ResolveDispatchTypeInfo(ITypeInfo typeInfo)
    {
        typeInfo.GetTypeAttr(out var typeAttrPtr);
        TYPEATTR typeAttr;
        try
        {
            typeAttr = Marshal.PtrToStructure<TYPEATTR>(typeAttrPtr);
        }
        finally
        {
            typeInfo.ReleaseTypeAttr(typeAttrPtr);
        }

        if (typeAttr.typekind != TYPEKIND.TKIND_COCLASS)
            return typeInfo;

        for (var i = 0; i < typeAttr.cImplTypes; i++)
        {
            typeInfo.GetImplTypeFlags(i, out var flags);
            if ((flags & IMPLTYPEFLAGS.IMPLTYPEFLAG_FDEFAULT) == 0 || (flags & IMPLTYPEFLAGS.IMPLTYPEFLAG_FSOURCE) != 0)
                continue;

            typeInfo.GetRefTypeOfImplType(i, out var href);
            typeInfo.GetRefTypeInfo(href, out var implTypeInfo);
            return implTypeInfo;
        }

        throw new InvalidOperationException("The COM object's coclass type info has no default incoming interface.");
    }

    private static int FindDispId(ITypeInfo typeInfo, string memberName)
    {
        var seen = new List<string>();
        if (TryFindDispId(typeInfo, memberName, depth: 0, seen, out var dispId))
            return dispId;

        throw new InvalidOperationException(
            $"The COM object's interface (and its base interfaces) do not declare a member named '{memberName}'. " +
            $"Members found: {string.Join(", ", seen.Distinct())}.");
    }

    /// <summary>
    /// TwinCAT's type library only declares each member on the interface generation that introduced
    /// it: <c>CreateChild</c>/<c>DeleteChild</c>/... live on base <c>ITcSmTreeItem</c> and
    /// <c>ActivateConfiguration</c>/<c>LookupTreeItem</c>/<c>StartRestartTwinCAT</c> on base
    /// <c>ITcSysManager</c>, while the live objects describe themselves with the latest generation
    /// (e.g. <c>ITcSmTreeItem10</c>, whose own TKIND_INTERFACE type info declares just
    /// <c>PvSimulation</c>). TKIND_DISPATCH type infos flatten inherited members into cFuncs;
    /// TKIND_INTERFACE ones do not — those expose their base via GetRefTypeOfImplType. So a member
    /// missing at the current level must be looked up recursively through the base-interface chain.
    /// </summary>
    private static bool TryFindDispId(ITypeInfo typeInfo, string memberName, int depth, List<string> seen, out int dispId)
    {
        dispId = 0;
        if (depth > 32) // defensive cap; real chains are ITcSysManager18 -> ... -> ITcSysManager -> IDispatch
            return false;

        typeInfo.GetTypeAttr(out var typeAttrPtr);
        int functionCount, implTypeCount;
        try
        {
            var typeAttr = Marshal.PtrToStructure<TYPEATTR>(typeAttrPtr);
            functionCount = typeAttr.cFuncs;
            implTypeCount = typeAttr.cImplTypes;
        }
        finally
        {
            typeInfo.ReleaseTypeAttr(typeAttrPtr);
        }

        for (var i = 0; i < functionCount; i++)
        {
            typeInfo.GetFuncDesc(i, out var funcDescPtr);
            try
            {
                var funcDesc = Marshal.PtrToStructure<FUNCDESC>(funcDescPtr);
                typeInfo.GetDocumentation(funcDesc.memid, out var name, out _, out _, out _);
                // Case-insensitive: COM name lookup (GetIDsOfNames) is case-insensitive, and Beckhoff's
                // own casing varies (e.g. "StartRestartTwinCAT") — don't make casing a failure mode.
                if (string.Equals(name, memberName, StringComparison.OrdinalIgnoreCase))
                {
                    dispId = funcDesc.memid;
                    return true;
                }
                seen.Add(name);
            }
            finally
            {
                typeInfo.ReleaseFuncDesc(funcDescPtr);
            }
        }

        for (var i = 0; i < implTypeCount; i++)
        {
            typeInfo.GetRefTypeOfImplType(i, out var href);
            typeInfo.GetRefTypeInfo(href, out var baseTypeInfo);
            if (TryFindDispId(baseTypeInfo, memberName, depth + 1, seen, out dispId))
                return true;
        }

        return false;
    }
#pragma warning restore CA1416

    private static string? TryGetString(Func<string> accessor)
    {
        try { return accessor(); }
        catch { return null; }
    }

    private static int TryGetInt(Func<int> accessor)
    {
        try { return accessor(); }
        catch { return 0; }
    }

    private Task<T> RunAsync<T>(Func<T> work)
    {
        EnsureSupportedPlatform();
        return _dispatcher.RunAsync(work);
    }

    private static void EnsureSupportedPlatform()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "The TwinCAT XAE Shell Automation Interface is COM-based and only works on Windows, " +
                "with a local TwinCAT XAE Shell install. This server must run on the engineering " +
                "workstation for Automation tools to function — Source and Runtime tools remain available everywhere.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_dte is null)
            return;

        await _dispatcher.RunAsync(() =>
        {
            try
            {
                DisconnectCore();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ignoring error while shutting down the XAE Shell session.");
            }
        });
    }

    private void DisconnectCore()
    {
        try
        {
            ReleaseComObject(ref _sysManager);
            if (_ownsDte && _dte is { } dte)
                dte.Quit();
        }
        finally
        {
            ReleaseComObject(ref _dte);
            _ownsDte = false;
            _ownedProcessId = null;
            _attachedInstance = null;
            // The HMI watchdog must watch the next connection's process, never this one's.
            _hmiProcessId = 0;
            if (_hmiPending is { IsCompleted: true })
                _hmiPending = null;
            _selectedTwinCatProject = null;
            _openProjectPath = null;
            _written.Clear();
            _unsavedTreeChanges.Clear();
        }
    }

    private static void ReleaseComObject(ref object? comObject)
    {
        if (comObject is null)
            return;

        if (OperatingSystem.IsWindows() && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);

        comObject = null;
    }
}
