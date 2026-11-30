using System.Runtime.InteropServices;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Hmi.Interop;
using TwinCatMcp.Automation.Models;

namespace TwinCatMcp.Automation;

/// <summary>What the IDE showed in the Error List and the "TwinCAT HMI" output pane at one moment.</summary>
public sealed record HmiIdeMessages(IReadOnlyList<BuildErrorInfo> ErrorList, string? OutputPane, IReadOnlyList<string> Problems);

/// <summary>A page TE2000 created through AddView, AddContent or AddUserControl.</summary>
/// <param name="FoldersAdded">Project folders that had to be added first.</param>
public sealed record HmiCreatedItem(string Include, string? ItemPath, IReadOnlyList<string> FoldersAdded, string? LastError);

/// <summary>Project settings as the IDE reports them (ITcHmiProject.GetConfigValue).</summary>
public sealed record HmiConfigValues(string? StartupView, string? ActiveTheme, string? Locale, string? LoginPage);

/// <summary>Changes for <see cref="XaeShellSession.SetHmiConfigAsync"/>; null fields are left alone.</summary>
public sealed record HmiConfigChange(string? StartupView, string? Theme, string? Locale, string? LoginPage);

public sealed partial class XaeShellSession
{
    /// <summary>The kinds <see cref="CreateHmiItemAsync"/> can create.</summary>
    public enum HmiNewItemKind { View, Content, UserControl }

    /// <summary>
    /// The process of the XAE this session is connected to now: the attached instance, the launched (owned) one, or
    /// the one the HMI automation object reported for this connection. 0 when unknown. Always derived from the
    /// current connection; <see cref="_hmiProcessId"/> is reset on disconnect.
    /// </summary>
    private int XaeProcessId => _attachedInstance?.ProcessId ?? _ownedProcessId ?? _hmiProcessId;

    /// <summary>
    /// The process id of the connected XAE, asking the HMI automation object when the connection does not know it
    /// (an owned XAE whose launch could not be told apart from another one). Null when no XAE is connected or the
    /// id cannot be found.
    /// </summary>
    public async Task<int?> GetXaeProcessIdAsync(CancellationToken ct)
    {
        if (_dte is null || !OperatingSystem.IsWindows())
            return null;
        if (XaeProcessId is > 0 and var known)
            return known;
        if (_hmiPending is { IsCompleted: false })
            return _hmiPendingProcessId > 0 ? _hmiPendingProcessId : null;
        var pid = await RunAsync(() =>
        {
            if (_dte is not { } dte)
                return 0;
            try
            {
                if (RetryIfComBusy(() => (object?)dte.GetObject(HmiAutomationName)) is not ITcHmiAutomation automation)
                    return 0;
                try { return RetryIfComBusy(() => automation.GetProcessId()); }
                finally { Marshal.ReleaseComObject(automation); }
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException || ex.GetType().Name == "RuntimeBinderException")
            {
                return 0;
            }
        });
        ct.ThrowIfCancellationRequested();
        if (pid > 0)
            _hmiProcessId = pid;
        return pid > 0 ? pid : null;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the STA thread like <see cref="WithHmiAsync{T}"/>, without the HMI automation
    /// object: for DTE calls that can raise a modal prompt (closing a dirty designer tab saves it, opening a file).
    /// A dialog is reported as <see cref="HmiIdeBlockedException"/> and never answered. Refuses to run when the XAE
    /// process is unknown, because then a dialog could not be seen.
    /// </summary>
    internal async Task<T> WithIdeWatchAsync<T>(Func<dynamic, T> work, CancellationToken ct)
    {
        if (_hmiPending is { IsCompleted: false })
            throw new HmiIdeBlockedException(_hmiPendingProcessId, HmiIdeGuard.FindModalDialogs(_hmiPendingProcessId) is { Count: > 0 } open
                ? open
                : [new HmiIdeDialog("(busy)", "An earlier TwinCAT HMI call is still running in XAE.", [])]);
        if (await GetXaeProcessIdAsync(ct) is not > 0)
            throw new InvalidOperationException(
                "The process id of the connected XAE is unknown, so a dialog it raises could not be detected; the IDE call was not made. " +
                "Attach to the XAE with attach_xae_shell (list_xae_shell_instances shows its instanceId) and retry.");
        var call = RunAsync(() =>
        {
            var dte = _dte ?? throw new InvalidOperationException(
                "No XAE Shell is attached. Attach to the XAE that has the TwinCAT HMI project open (attach_xae_shell) or open the solution (open_xae_project).");
            return work(dte);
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

    /// <summary>
    /// True when the IDE's spelling of a document (<paramref name="documentPath"/>) names <paramref name="fullPath"/>:
    /// equal full paths, or the same file reached through a junction, subst drive, UNC share or short name.
    /// </summary>
    internal static bool SameDocument(string documentPath, string fullPath)
    {
        try
        {
            if (string.Equals(Path.GetFullPath(documentPath), fullPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        // The file name is the same in every spelling except an 8.3 one; HmiPathIdentity resolves all of them.
        return TwinCatMcp.Hmi.Project.HmiPathIdentity.Same(documentPath, fullPath);
    }

    /// <summary>
    /// Saves (when dirty) and closes the editor tab of <paramref name="path"/>. Null when it is not open or no XAE is
    /// attached. Returns whether the tab had unsaved changes.
    /// </summary>
    public Task<(bool WasDirty, string Message)?> CloseHmiDocumentAsync(string path, CancellationToken ct)
    {
        if (_dte is null || !OperatingSystem.IsWindows())
            return Task.FromResult<(bool, string)?>(null);
        var full = Path.GetFullPath(path);
        return WithIdeWatchAsync<(bool, string)?>(dte =>
        {
            var documents = RetryIfComBusy(() => dte.Documents);
            var count = (int)RetryIfComBusy(() => (int)documents.Count);
            for (var i = count; i >= 1; i--)
            {
                var index = i;
                var document = RetryIfComBusy(() => documents.Item(index));
                var name = TryGetString(() => (string)document.FullName);
                if (string.IsNullOrEmpty(name) || !SameDocument(name, full))
                    continue;
                var saved = RetryIfComBusy(() => (bool)document.Saved);
                // vsSaveChanges: 1 = Yes, 2 = No. Unsaved designer edits are saved, then re-checked by the caller.
                RetryIfComBusy(() => { document.Close(saved ? 2 : 1); });
                return (!saved, saved
                    ? $"Closed '{Path.GetFileName(full)}' in the XAE designer before writing it."
                    : $"Saved and closed '{Path.GetFileName(full)}' in the XAE designer before writing it (its unsaved changes were saved).");
            }
            return null;
        }, ct);
    }

    /// <summary>Opens a file in its default editor (the HMI designer for pages) with DTE ItemOperations.OpenFile.</summary>
    public Task OpenDocumentAsync(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        return WithIdeWatchAsync<object?>(dte =>
        {
            RetryIfComBusy(() => { dte.ItemOperations.OpenFile(full); });
            return null;
        }, ct);
    }

    /// <summary>
    /// Saves one project of the solution (the HMI project after an add: the IDE writes the new items into the
    /// .hmiproj on save). Only that project is saved, never other open documents.
    /// </summary>
    public Task<bool> SaveDteProjectAsync(string projectFile, CancellationToken ct)
    {
        var full = Path.GetFullPath(projectFile);
        return WithIdeWatchAsync(dte =>
        {
            foreach (var (_, path, project) in EnumerateSolutionProjects((object)dte))
            {
                if (string.IsNullOrEmpty(path) || !SameDocument(path, full))
                    continue;
                // Project.Save(FileName = "") has an optional parameter that late binding cannot leave out (neither
                // Type.Missing nor no argument works); its own full name saves it in place.
                var file = TryGetString(() => (string)((dynamic)project).FullName) ?? path;
                RetryIfComBusy(() => { ((dynamic)project).Save(file); });
                return true;
            }
            return false;
        }, ct);
    }

    /// <summary>
    /// The Error List and the "TwinCAT HMI" output pane, best effort: a part that cannot be read is listed in
    /// <see cref="HmiIdeMessages.Problems"/> instead of failing. Never waits out the COM busy retry.
    /// </summary>
    public Task<HmiIdeMessages> ReadIdeMessagesAsync(CancellationToken ct)
    {
        if (_dte is null || !OperatingSystem.IsWindows())
            return Task.FromResult(new HmiIdeMessages([], null, ["No XAE is attached."]));
        if (_hmiPending is { IsCompleted: false })
            return Task.FromResult(new HmiIdeMessages([], null, ["XAE is blocked by a dialog."]));
        return RunAsync(() =>
        {
            var problems = new List<string>();
            IReadOnlyList<BuildErrorInfo> errors = [];
            string? pane = null;
            try { errors = ReadErrorList(); }
            catch (Exception ex) { problems.Add("Error List: " + ex.Message); }
            try { pane = ReadOutputPane("TwinCAT HMI"); }
            catch (Exception ex) { problems.Add("Output pane: " + ex.Message); }
            return new HmiIdeMessages(errors, pane, problems);
        });
    }

    private string? ReadOutputPane(string paneName)
    {
        if (_dte is not { } dte)
            return null;
        const string vsWindowKindOutput = "{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}";
        dynamic output = dte.Windows.Item(vsWindowKindOutput).Object;
        dynamic panes = output.OutputWindowPanes;
        int count = panes.Count;
        for (var i = 1; i <= count; i++)
        {
            dynamic pane = panes.Item(i);
            if (!string.Equals((string)pane.Name, paneName, StringComparison.OrdinalIgnoreCase))
                continue;
            dynamic document = pane.TextDocument;
            return (string)document.StartPoint.CreateEditPoint().GetText(document.EndPoint);
        }
        return null;
    }

    /// <summary>
    /// Which of <paramref name="includes"/> (project-relative, with extension) the IDE's project tree already has.
    /// </summary>
    public Task<IReadOnlyList<string>> FindHmiItemsAsync(string projectDirectory, IReadOnlyList<string> includes, CancellationToken ct) =>
        WithHmiAsync<IReadOnlyList<string>>(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var root = (ITcHmiItem)project;
            return includes.Where(i => Lookup(root, i) is not null).ToList();
        }, ct);

    /// <summary>
    /// Creates a view, content or user control with TE2000's own item template (AddView, AddContent,
    /// AddUserControl), which also registers it in tchmiconfig. The caller has checked that neither the file nor its
    /// dependents exist (adding over an existing file raises a modal overwrite prompt); this checks the project tree
    /// once more and refuses instead of adding. Missing folders are added first.
    /// </summary>
    /// <param name="includeWithoutExtension">"Pages\Motors": backslashes, no extension.</param>
    public Task<HmiCreatedItem> CreateHmiItemAsync(string projectDirectory, HmiNewItemKind kind, string includeWithoutExtension, string extension, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var root = (ITcHmiItem)project;
            var include = includeWithoutExtension + extension;
            if (Lookup(root, include) is not null)
                throw new InvalidOperationException($"The project tree already has '{include}'; nothing was added (adding over it would raise the overwrite prompt).");

            var folders = new List<string>();
            var segments = includeWithoutExtension.Split('\\');
            var parent = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var folderPath = string.Join('\\', segments.Take(i + 1));
                var existing = Lookup(root, folderPath);
                if (existing is null)
                {
                    var segment = segments[i];
                    existing = RetryIfComBusy(() => parent.AddFolder(segment))
                        ?? throw new InvalidOperationException($"Could not add folder '{folderPath}': {LastError(project)}");
                    folders.Add(folderPath.Replace('\\', '/'));
                }
                parent = existing;
            }

            ITcHmiFile? file = kind switch
            {
                HmiNewItemKind.View => RetryIfComBusy(() => project.AddView(includeWithoutExtension)),
                HmiNewItemKind.Content => RetryIfComBusy(() => project.AddContent(includeWithoutExtension)),
                _ => RetryIfComBusy(() => project.AddUserControl(includeWithoutExtension)),
            };
            var error = LastError(project);
            if (file is null)
                throw new InvalidOperationException($"TE2000 did not create '{include}'{(error is { Length: > 0 } ? ": " + error : ".")}");
            string? itemPath = null;
            try { itemPath = (Lookup(root, include) is { } item) ? RetryIfComBusy(() => item.PathName) : null; }
            catch (COMException) { }
            finally { Marshal.ReleaseComObject(file); }
            return new HmiCreatedItem(include, itemPath, folders, string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>The startup view, theme, locale and login page as the IDE has them.</summary>
    public Task<HmiConfigValues> GetHmiConfigValuesAsync(string projectDirectory, CancellationToken ct) =>
        WithHmiAsync(automation => ReadConfigValues(FindHmiProject(automation, projectDirectory)), ct);

    /// <summary>Changes project settings through the IDE (ChangeStartupView, ChangeTheme, ChangeLocale, ChangeLoginPage).</summary>
    public Task<HmiConfigValues> SetHmiConfigAsync(string projectDirectory, HmiConfigChange change, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            if (change.StartupView is { } view)
                RetryIfComBusy(() => project.ChangeStartupView(view));
            if (change.Theme is { } theme)
                RetryIfComBusy(() => project.ChangeTheme(theme));
            if (change.Locale is { } locale)
                RetryIfComBusy(() => project.ChangeLocale(locale));
            if (change.LoginPage is { } login)
                RetryIfComBusy(() => project.ChangeLoginPage(login));
            return ReadConfigValues(project);
        }, ct);

    private static HmiConfigValues ReadConfigValues(ITcHmiProject project)
    {
        string? Get(ConfigFields field)
        {
            try { return RetryIfComBusy(() => project.GetConfigValue(field))?.ToString(); }
            catch (COMException) { return null; }
        }
        return new HmiConfigValues(Get(ConfigFields.StartupView), Get(ConfigFields.ActiveTheme), Get(ConfigFields.Locale), Get(ConfigFields.LoginPage));
    }

    /// <summary>LookupChild, with "not there" for a null result or a COM error.</summary>
    private static ITcHmiItem? Lookup(ITcHmiItem root, string relativePath)
    {
        try { return RetryIfComBusy(() => root.LookupChild(relativePath)); }
        catch (COMException) { return null; }
    }

    private static string? LastError(ITcHmiProject project)
    {
        try { return RetryIfComBusy(() => ((ITcHmiError)project).LastError); }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return null; }
    }
}
