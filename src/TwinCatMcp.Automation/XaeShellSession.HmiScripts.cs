using System.Runtime.InteropServices;
using TwinCatMcp.Automation.Hmi.Interop;

namespace TwinCatMcp.Automation;

/// <summary>A document open in an XAE editor tab.</summary>
/// <param name="Saved">False when the tab has unsaved changes.</param>
public sealed record HmiOpenDocument(string FullPath, bool Saved);

public sealed partial class XaeShellSession
{
    /// <summary>
    /// Adds a staged file (and its dependents) to the HMI project with <c>ITcHmiItem.AddExistingItem_2</c> on the
    /// target folder: TE2000 copies the files into place, makes the dependents DependentUpon the file, and registers a
    /// script with a .function.json in tchmiconfig (userFunctions, dependencyFiles) and the tsconfig files list. This
    /// bypasses the item wizard, which would force IncludeAs=JavascriptModule and edit the user's NuGet.Config.
    /// The caller has checked that neither the target nor its dependents exist on disk; this checks the project tree
    /// once more and refuses instead of adding (AddExistingItem_2 over an existing file throws or prompts). Missing
    /// folders are added first. Runs under the dialog watchdog.
    /// </summary>
    /// <param name="targetInclude">Project-relative target with backslashes, e.g. "Functions\FormatSpeed.ts".</param>
    public Task<HmiCreatedItem> AddExistingHmiItemAsync(string projectDirectory, string targetInclude, string stagedPath,
        IReadOnlyList<string> stagedDependents, IReadOnlyList<string> dependentIncludes, CancellationToken ct) =>
        WithHmiAsync(automation =>
        {
            var project = FindHmiProject(automation, projectDirectory);
            var root = (ITcHmiItem)project;
            foreach (var include in dependentIncludes.Prepend(targetInclude))
                if (Lookup(root, include) is not null)
                    throw new InvalidOperationException($"The project tree already has '{include}'; nothing was added (adding over it would raise the overwrite prompt).");

            var segments = targetInclude.Split('\\');
            var folders = new List<string>();
            var parent = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var folderPath = string.Join('\\', segments.Take(i + 1));
                var existing = Lookup(root, folderPath);
                if (existing is null)
                {
                    var segment = segments[i];
                    var owner = parent;
                    existing = RetryIfComBusy(() => owner.AddFolder(segment))
                        ?? throw new InvalidOperationException($"Could not add folder '{folderPath}': {LastError(project)}");
                    folders.Add(folderPath.Replace('\\', '/'));
                }
                parent = existing;
            }

            var name = segments[^1];
            var folder = parent;
            var dependents = stagedDependents.ToArray();
            var item = RetryIfComBusy(() => folder.AddExistingItem_2(name, stagedPath, dependents));
            var error = LastError(project);
            if (item is null)
                throw new InvalidOperationException($"TE2000 did not add '{targetInclude}'{(error is { Length: > 0 } ? ": " + error : ".")}");
            string? itemPath = null;
            try { itemPath = RetryIfComBusy(() => item.PathName); }
            catch (COMException) { }
            finally { Marshal.ReleaseComObject(item); }
            return new HmiCreatedItem(targetInclude, itemPath, folders, string.IsNullOrWhiteSpace(error) ? null : error);
        }, ct);

    /// <summary>
    /// Sets a property of an HMI project item through DTE (<c>ProjectItem.Properties.Item(name).Value</c>), e.g.
    /// IncludeAs = JavascriptModule, which makes TE2000 register the script's .js as dependency type EsModule (its item
    /// wizard sets it; AddExistingItem_2 does not). The item is found by name, folder by folder. Returns null on
    /// success, else why not (with the item's property names when the property does not exist).
    /// </summary>
    /// <param name="itemInclude">Project-relative path with backslashes, e.g. "Functions\FormatSpeed.ts".</param>
    /// <param name="value">For an enum property its integer value: IncludeAs is TcHmiCore.Html.Generator.ModuleFileType (Javascript 0, JavascriptModule 1, DoNotInclude 2); a string is not converted.</param>
    public Task<string?> SetHmiItemPropertyAsync(string projectFile, string itemInclude, string property, object value, CancellationToken ct)
    {
        var projectFull = Path.GetFullPath(projectFile);
        return WithIdeWatchAsync<string?>(dte =>
        {
            try
            {
                foreach (var (_, path, project) in EnumerateSolutionProjects((object)dte))
                {
                    if (string.IsNullOrEmpty(path) || !SameDocument(path, projectFull))
                        continue;
                    object? current = project;
                    foreach (var segment in itemInclude.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var items = TryGet(() => (object)((dynamic)current!).ProjectItems);
                        var count = items is null ? 0 : TryGetInt(() => (int)((dynamic)items).Count);
                        object? next = null;
                        for (var i = 1; i <= count && next is null; i++)
                        {
                            var index = i;
                            var candidate = TryGet(() => (object)((dynamic)items!).Item(index));
                            if (candidate is not null && string.Equals(TryGetString(() => (string)((dynamic)candidate).Name), segment, StringComparison.OrdinalIgnoreCase))
                                next = candidate;
                        }
                        current = next ?? throw new InvalidOperationException($"'{segment}' of '{itemInclude}' was not found among the HMI project's items.");
                    }
                    var properties = TryGet(() => (object)((dynamic)current!).Properties)
                                     ?? throw new InvalidOperationException($"'{itemInclude}' exposes no properties.");
                    var names = new List<string>();
                    var total = TryGetInt(() => (int)((dynamic)properties).Count);
                    for (var i = 1; i <= total; i++)
                    {
                        var index = i;
                        if (TryGetString(() => (string)((dynamic)properties).Item(index).Name) is { } name)
                            names.Add(name);
                    }
                    var match = names.FirstOrDefault(n => string.Equals(n, property, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                        return $"The item has no property '{property}' (properties: {string.Join(", ", names)}).";
                    RetryIfComBusy(() => { ((dynamic)properties).Item(match).Value = value; });
                    return null;
                }
                return "The HMI project was not found among the solution's projects.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"{ex.GetType().Name}: {ex.Message}";
            }
        }, ct);
    }
    /// <summary>The documents open in XAE editor tabs, with their saved state (no tab is touched).</summary>
    public Task<IReadOnlyList<HmiOpenDocument>> ListOpenDocumentsAsync(CancellationToken ct)
    {
        if (_dte is null || !OperatingSystem.IsWindows())
            return Task.FromResult<IReadOnlyList<HmiOpenDocument>>([]);
        return WithIdeWatchAsync<IReadOnlyList<HmiOpenDocument>>(dte =>
        {
            var result = new List<HmiOpenDocument>();
            var documents = RetryIfComBusy(() => dte.Documents);
            var count = (int)RetryIfComBusy(() => (int)documents.Count);
            for (var i = 1; i <= count; i++)
            {
                var index = i;
                var document = RetryIfComBusy(() => documents.Item(index));
                var name = TryGetString(() => (string)document.FullName);
                if (string.IsNullOrEmpty(name))
                    continue;
                bool saved;
                try { saved = RetryIfComBusy(() => (bool)document.Saved); }
                catch (COMException) { saved = false; }
                result.Add(new HmiOpenDocument(name, saved));
            }
            return result;
        }, ct);
    }
}
