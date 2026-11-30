using System.Runtime.InteropServices;
using TwinCatMcp.Automation.Hmi.Interop;

namespace TwinCatMcp.Automation;

/// <summary>What <see cref="XaeShellSession.DeleteHmiItemAsync"/> did in the IDE.</summary>
/// <param name="Deleted">DeleteChild reported success and the item is gone from the project tree.</param>
/// <param name="StillInTree">Includes the project tree still has afterwards.</param>
/// <param name="StartupView">The startup view the registry resync was forced with (ChangeStartupView of the current one), or null when it could not run.</param>
public sealed record HmiIdeDeleteOutcome(bool Deleted, IReadOnlyList<string> StillInTree, string? StartupView, string? LastError);

/// <summary>What a rename or move did in the IDE.</summary>
public sealed record HmiIdeMoveOutcome(bool InTreeAtNewPath, bool OldStillInTree, IReadOnlyList<string> FoldersAdded, string? StartupView, string? LastError);

/// <summary>A NuGet source the TE2000 project knows (ITcHmiProject.GetNuGetSources).</summary>
public sealed record HmiIdeNuGetSource(string Name, string Source);

/// <summary>A symbol mapped in the HMI server, as the IDE reports it.</summary>
public sealed record HmiIdeMappedSymbol(string MappedName, string? Domain, string? Type, bool ReadOnly);

public sealed partial class XaeShellSession
{
    /// <summary>
    /// Removes a project item through TE2000 (<c>ITcHmiItem.DeleteChild</c> on the project root), which deletes the
    /// file from storage permanently; then removes dependents still in the tree and forces the registry resync with
    /// <c>ChangeStartupView(&lt;current startup view&gt;)</c>, which makes the IDE drop the stale tchmiconfig entry
    /// (DeleteChild alone leaves it). The caller backs the files up first and saves the project afterwards.
    /// </summary>
    /// <param name="include">"Pages\Motors.content" (backslashes).</param>
    public Task<HmiIdeDeleteOutcome> DeleteHmiItemAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var root = (ITcHmiItem)project;
            if (Lookup(root, include) is null)
                throw new InvalidOperationException($"The XAE project tree has no '{include}'; nothing was deleted.");
            var deleted = RetryIfComBusy(() => root.DeleteChild(include));
            var error = LastError(project);
            foreach (var dependent in dependentIncludes)
                if (Lookup(root, dependent) is not null)
                    RetryIfComBusy(() => root.DeleteChild(dependent));
            var startup = Resync(project);
            var still = new[] { include }.Concat(dependentIncludes).Where(i => Lookup(root, i) is not null).ToList();
            return new HmiIdeDeleteOutcome(deleted && still.Count == 0, still, startup, string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>
    /// Renames a project item in its folder by setting <c>ITcHmiItem.Name</c> (TE2000 renames the file and, for a
    /// user control, its .usercontrol.json), then points the startup view or login page at the new name
    /// (<paramref name="config"/>) and forces the registry resync. The caller has checked that the new name is free on
    /// disk; this checks the project tree once more and refuses instead of renaming.
    /// </summary>
    public Task<HmiIdeMoveOutcome> RenameHmiItemAsync(string projectDirectory, string include, string newInclude, HmiConfigChange? config, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var root = (ITcHmiItem)project;
            var item = Lookup(root, include) ?? throw new InvalidOperationException($"The XAE project tree has no '{include}'; nothing was renamed.");
            if (Lookup(root, newInclude) is not null)
                throw new InvalidOperationException($"The XAE project tree already has '{newInclude}'; nothing was renamed.");
            var newName = newInclude[(newInclude.LastIndexOf('\\') + 1)..];
            RetryIfComBusy(() => { item.name = newName; });
            var error = LastError(project);
            if (config is not null && ApplyConfig(project, config) is { } configError)
                error = string.Join(" ", new[] { error, configError }.Where(e => !string.IsNullOrWhiteSpace(e)));
            var startup = Resync(project);
            return new HmiIdeMoveOutcome(Lookup(root, newInclude) is not null, Lookup(root, include) is not null, [], startup,
                string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>
    /// Moves a project item to another folder (or renames a function, whose staged copies carry the new name): adds
    /// the staged copies with <c>AddExistingItem_2</c> into the target folder (missing folders are added first), points
    /// the startup view or login page at the new item (<paramref name="config"/>) while the original still exists, then
    /// removes the original with <c>DeleteChild</c> and forces the registry resync. Never adds over an existing item,
    /// and never removes the original when the startup view or login page could not be moved to the copy.
    /// The caller backed the original up and staged the copies.
    /// </summary>
    public Task<HmiIdeMoveOutcome> MoveHmiItemAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, string newInclude,
        string stagedFile, IReadOnlyList<string> stagedDependents, HmiConfigChange? config, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var root = (ITcHmiItem)project;
            if (Lookup(root, include) is null)
                throw new InvalidOperationException($"The XAE project tree has no '{include}'; nothing was moved.");
            if (Lookup(root, newInclude) is not null)
                throw new InvalidOperationException($"The XAE project tree already has '{newInclude}'; nothing was moved.");

            var segments = newInclude.Split('\\');
            var folders = new List<string>();
            var parent = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var folderPath = string.Join('\\', segments.Take(i + 1));
                var existing = Lookup(root, folderPath);
                if (existing is null)
                {
                    var segment = segments[i];
                    var current = parent;
                    existing = RetryIfComBusy(() => current.AddFolder(segment))
                        ?? throw new InvalidOperationException($"Could not add folder '{folderPath}': {LastError(project)}");
                    folders.Add(folderPath.Replace('\\', '/'));
                }
                parent = existing;
            }
            var name = segments[^1];
            var target = parent;
            // The copies AddExistingItem_2 writes; removed again when it does not register the item (it copies the
            // file without registering it at the project root, verified live).
            var folder = Path.GetDirectoryName(Path.Combine(projectDirectory, newInclude))!;
            var copies = new[] { stagedFile }.Concat(stagedDependents).Select(f => Path.Combine(folder, Path.GetFileName(f)))
                .Where(f => !File.Exists(f)).ToList();
            var added = RetryIfComBusy(() => target.AddExistingItem_2(name, stagedFile, [.. stagedDependents]));
            var error = LastError(project);
            if (added is null || Lookup(root, newInclude) is null)
            {
                var stray = new List<string>();
                foreach (var copy in copies.Where(File.Exists))
                {
                    try { File.Delete(copy); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stray.Add(copy); }
                }
                throw new InvalidOperationException($"TE2000 did not add '{newInclude}'{(error is { Length: > 0 } ? ": " + error : ".")} The original is unchanged" +
                    (stray.Count > 0 ? $"; remove the unregistered copies {string.Join(", ", stray)} by hand." : "."));
            }
            Marshal.ReleaseComObject(added);

            // The startup view or login page goes to the copy before the original is removed, so the project never
            // names a view that does not exist (a resync with a deleted startup view is unverified IDE behaviour).
            if (config is not null && ApplyConfig(project, config) is { } configError)
                throw new InvalidOperationException($"'{newInclude}' was added, but the IDE did not take it as the new " +
                    $"{(config.StartupView is not null ? "startup view" : "login page")} ({configError}). The original '{include}' was NOT removed; " +
                    $"the project now has both. Delete the copy '{newInclude.Replace('\\', '/')}' (delete_hmi_item) or set the setting by hand.");

            RetryIfComBusy(() => root.DeleteChild(include));
            foreach (var dependent in dependentIncludes)
                if (Lookup(root, dependent) is not null)
                    RetryIfComBusy(() => root.DeleteChild(dependent));
            var startup = Resync(project);
            return new HmiIdeMoveOutcome(Lookup(root, newInclude) is not null, Lookup(root, include) is not null, folders, startup,
                string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>
    /// Sets the startup view and/or login page of <paramref name="change"/> and checks that the IDE reports them;
    /// returns why not, or null.
    /// </summary>
    private static string? ApplyConfig(ITcHmiProject project, HmiConfigChange change)
    {
        try
        {
            if (change.StartupView is { } view)
                RetryIfComBusy(() => project.ChangeStartupView(view));
            if (change.LoginPage is { } login)
                RetryIfComBusy(() => project.ChangeLoginPage(login));
        }
        catch (COMException ex)
        {
            return ex.Message;
        }
        var values = ReadConfigValues(project);
        static bool Same(string? a, string b) => a is not null && a.Trim().TrimStart('/').Equals(b.Trim().TrimStart('/'), StringComparison.OrdinalIgnoreCase);
        if (change.StartupView is { } v && !Same(values.StartupView, v))
            return $"the startup view reads '{values.StartupView}' after ChangeStartupView('{v}')";
        if (change.LoginPage is { } l && !Same(values.LoginPage, l))
            return $"the login page reads '{values.LoginPage}' after ChangeLoginPage('{l}')";
        return null;
    }

    /// <summary>Forces the IDE to rebuild tchmiconfig's registries (ChangeStartupView of the current startup view).</summary>
    public Task<string?> ResyncHmiRegistryAsync(string projectDirectory, CancellationToken ct) =>
        WithHmiAsync(automation => Resync(FindHmiProject(automation, projectDirectory)), ct);

    private static string? Resync(ITcHmiProject project)
    {
        try
        {
            if (RetryIfComBusy(() => project.GetConfigValue(ConfigFields.StartupView)) is not string { Length: > 0 } current)
                return null;
            RetryIfComBusy(() => project.ChangeStartupView(current));
            return current;
        }
        catch (COMException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the HMI project through TE2000 (<c>ITcHmiProject.Build(configuration, updateUi: false)</c>); when that
    /// call is not available, through DTE (<c>SolutionBuild.BuildProject</c> of the project, waiting for the end).
    /// Returns the result the build call reported and how it was built.
    /// </summary>
    public Task<(bool Succeeded, string Mechanism, string? LastError)> BuildHmiProjectAsync(string projectDirectory, string hmiprojPath, string? configuration, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            try
            {
                var ok = RetryIfComBusy(() => project.build(configuration is { Length: > 0 } c ? c : Type.Missing, false));
                var error = LastError(project);
                return (ok, "ITcHmiProject.Build", string.IsNullOrWhiteSpace(error) ? null : error);
            }
            catch (COMException ex) when (_dte is not null)
            {
                var full = Path.GetFullPath(hmiprojPath);
                foreach (var (_, path, dteProject) in EnumerateSolutionProjects((object)_dte))
                {
                    if (string.IsNullOrEmpty(path) || !SameDocument(path, full))
                        continue;
                    dynamic solutionBuild = _dte.Solution.SolutionBuild;
                    var unique = TryGetString(() => (string)((dynamic)dteProject).UniqueName) ?? path;
                    var config = configuration is { Length: > 0 } c ? c : TryGetString(() => (string)solutionBuild.ActiveConfiguration.Name) ?? "Release";
                    RetryIfComBusy(() => { solutionBuild.BuildProject(config, unique, true); });
                    var failed = TryGetInt(() => Convert.ToInt32(solutionBuild.LastBuildInfo));
                    return (failed == 0, $"DTE SolutionBuild.BuildProject (TE2000 Build failed: {ex.Message})", (string?)null);
                }
                throw;
            }
        }, ct);

    /// <summary>The NuGet sources TE2000 offers the project (ITcHmiProject.GetNuGetSources).</summary>
    public Task<IReadOnlyList<HmiIdeNuGetSource>> GetHmiNuGetSourcesAsync(string projectDirectory, CancellationToken ct) =>
        WithHmiAsync<IReadOnlyList<HmiIdeNuGetSource>>(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var sources = RetryIfComBusy(() => project.GetNuGetSources()) ?? [];
            var list = new List<HmiIdeNuGetSource>();
            foreach (var source in sources.OfType<ITcHmiNuGetSource>())
            {
                try { list.Add(new HmiIdeNuGetSource(RetryIfComBusy(() => source.name), RetryIfComBusy(() => source.source))); }
                catch (COMException) { }
                finally { Marshal.ReleaseComObject(source); }
            }
            return list;
        }, ct);

    /// <summary>
    /// Installs or updates a package through TE2000 (<c>ITcHmiProject.AddNuGetPackage(source, id, version)</c>). A
    /// licence prompt is a modal dialog: the watchdog reports it and nothing answers it.
    /// </summary>
    public Task<(bool Ok, string? LastError)> AddHmiNuGetPackageAsync(string projectDirectory, string source, string id, string version, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var ok = RetryIfComBusy(() => project.AddNuGetPackage(source, id, version));
            var error = LastError(project);
            return (ok, string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>Uninstalls a package through TE2000 (<c>ITcHmiProject.RemoveNuGetPackage(id)</c>).</summary>
    public Task<(bool Ok, string? LastError)> RemoveHmiNuGetPackageAsync(string projectDirectory, string id, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var ok = RetryIfComBusy(() => project.RemoveNuGetPackage(id));
            var error = LastError(project);
            return (ok, string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>
    /// Maps a symbol into the HMI server through TE2000 (<c>ITcHmiServer.MapSymbol(mapName, internalName, domain)</c>)
    /// and reads the server's mapped symbols back (<c>GetMappedSymbols(refresh: true)</c>). Only a mapping; no symbol
    /// is written.
    /// </summary>
    public Task<(bool Ok, string? LastError, IReadOnlyList<HmiIdeMappedSymbol> Mapped)> MapHmiSymbolAsync(string projectDirectory, string mapName, string internalName, string domain, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var server = RetryIfComBusy(() => project.GetServerInterface())
                ?? throw new InvalidOperationException("TE2000 returned no server interface for the project (is its engineering server running?).");
            try
            {
                var ok = RetryIfComBusy(() => server.MapSymbol(mapName, internalName, domain));
                var error = ServerError(server) ?? LastError(project);
                return (ok, string.IsNullOrWhiteSpace(error) ? null : error, ReadMapped(server, refresh: true));
            }
            finally
            {
                Marshal.ReleaseComObject(server);
            }
        }, ct);

    /// <summary>The symbols mapped in the HMI server as TE2000 reports them.</summary>
    public Task<IReadOnlyList<HmiIdeMappedSymbol>> GetHmiMappedSymbolsAsync(string projectDirectory, bool refresh, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var server = RetryIfComBusy(() => project.GetServerInterface())
                ?? throw new InvalidOperationException("TE2000 returned no server interface for the project (is its engineering server running?).");
            try { return ReadMapped(server, refresh); }
            finally { Marshal.ReleaseComObject(server); }
        }, ct);

    /// <summary>The server interface's own LastError, when it has one (ITcHmiError on the server object).</summary>
    private static string? ServerError(ITcHmiServer server)
    {
        try { return RetryIfComBusy(() => ((ITcHmiError)server).LastError) is { Length: > 0 } e ? e : null; }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return null; }
    }

    private static IReadOnlyList<HmiIdeMappedSymbol> ReadMapped(ITcHmiServer server, bool refresh)
    {
        var list = new List<HmiIdeMappedSymbol>();
        var symbols = RetryIfComBusy(() => server.GetMappedSymbols(refresh)) ?? [];
        foreach (var symbol in symbols.OfType<ITcHmiMappedSymbol>())
        {
            try
            {
                var name = RetryIfComBusy(() => symbol.MappedName);
                string? domain = null, type = null;
                var readOnly = false;
                try { domain = symbol.Domain; } catch (COMException) { }
                try { type = symbol.type; } catch (COMException) { }
                try { readOnly = symbol.ReadOnly; } catch (COMException) { }
                list.Add(new HmiIdeMappedSymbol(name, domain, type, readOnly));
            }
            catch (COMException) { }
            finally { Marshal.ReleaseComObject(symbol); }
        }
        return list;
    }
}
