using System.Globalization;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Source;

/// <summary>
/// What the server does when an object of a PLCopen file exists already (hardening plan section 3, step 2), and the
/// PLCIMPORTOPTIONS value XAE gets for it. Only behaviour the probes measured is used (docs/GRAPHICAL_PROBES.md,
/// section 7.2): NONE (0) throws "Import conflict!" and changes nothing; REPLACE (1) replaces in place on 3.1.4026,
/// keeps the GUIDs and deletes children the file does not hold, but on 3.1.4024 gives the POU a new GUID and keeps an
/// existing action's old body; RENAME (2) adds "Name_1" with new GUIDs; SKIP (3) changes nothing. No option raised a
/// dialog. The probe object was a function block, so the other modes are offered for function blocks only.
/// </summary>
public static class PlcOpenConflictModes
{
    public const string Fail = "fail", Replace = "replace", Skip = "skip", Rename = "rename";
    public const int OptionNone = 0, OptionReplace = 1, OptionRename = 2, OptionSkip = 3;

    public static readonly IReadOnlyList<string> All = [Fail, Replace, Skip, Rename];

    /// <summary>The mode in canonical spelling; throws for an unknown one.</summary>
    public static string Normalize(string? onConflict)
    {
        var mode = string.IsNullOrWhiteSpace(onConflict) ? Fail : onConflict.Trim().ToLowerInvariant();
        return All.Contains(mode) ? mode
            : throw new ArgumentException($"onConflict: '{onConflict}' is not one of {string.Join(", ", All)}.");
    }

    /// <summary>The PLCIMPORTOPTIONS value for a mode, or why the mode is refused on this build.</summary>
    /// <param name="xaeVersion">The TwinCAT build XAE uses ("3.1.4026.27"), or null when it could not be read.</param>
    public static (int? Option, string? Refusal) Option(string mode, string? xaeVersion) => Normalize(mode) switch
    {
        Fail => (OptionNone, null),
        Skip => (OptionSkip, null),
        Rename => (OptionRename, null),
        _ => ParseBuild(xaeVersion) switch
        {
            null => (null, "onConflict=replace was measured as an exact replace on TwinCAT 3.1.4026 only, and the build XAE uses could not be read."),
            < 4026 => (null, $"onConflict=replace is refused on TwinCAT {xaeVersion}: on 3.1.4024 a PLCopen replace gives the POU a new GUID and keeps the old body " +
                             "of an existing action (measured). Delete the object (a backup is taken) and import the file, or use rename."),
            _ => (OptionReplace, null),
        },
    };

    /// <summary>The build number of a TwinCAT version (4026 of "3.1.4026.27"), or null.</summary>
    public static int? ParseBuild(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var parts = version.Trim().Split('.');
        return parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var build) ? build : null;
    }
}

/// <summary>One object of a PLCopen file and what the import does with it.</summary>
/// <param name="Action">"create", "replace", "skip", "rename" or "refused".</param>
/// <param name="ExistingPath">The relative path of the object that is in the way, if any.</param>
/// <param name="Conflict">What is in the way, in words.</param>
/// <param name="ChildrenRemoved">For replace: children of the existing object the file does not hold; the replace deletes them (measured).</param>
public sealed record PlcImportItem(string Kind, string Name, string LandingPath, string? Language, IReadOnlyList<string> Children, string Action,
    string? ExistingPath = null, string? ExistingKind = null, string? Conflict = null, IReadOnlyList<string>? ChildrenRemoved = null, string? ObjectId = null,
    IReadOnlyDictionary<string, string>? StBodies = null);

/// <summary>The dry-run answer of a PLCopen import: landing paths, conflicts, folders to create, and refusals.</summary>
/// <param name="Option">The PLCIMPORTOPTIONS value XAE gets; null when refused.</param>
public sealed record PlcImportPlan(string OnConflict, int? Option, IReadOnlyList<PlcImportItem> Objects, IReadOnlyList<string> FoldersToCreate,
    IReadOnlyList<string> Libraries, IReadOnlyList<string> Refusals, IReadOnlyList<string> Warnings)
{
    public bool Refused => Refusals.Count > 0;
    public IEnumerable<PlcImportItem> Replaced => Objects.Where(o => o.Action == PlcOpenConflictModes.Replace);
}

/// <summary>
/// Plans a PLCopen import against the current tree of the PLC project (plan section 3, steps 1 and 2). Every object of
/// the file is compared with the tree, also global variable lists, data types, objects the file only lists in its
/// project structure, and library references. With onConflict=fail any conflict refuses the import before XAE is
/// called; the other modes are used only where the probes measured them.
/// </summary>
public static class PlcOpenImportPlanner
{
    /// <param name="project">The PLC project's tree. Entries of objects in the way should carry their language.</param>
    /// <param name="allowChildRemoval">Accept that replace deletes children the file does not hold.</param>
    /// <param name="ruleBuild">The build the FBD/LD rules go by (the remote manager's version or a pinned project, see
    /// <see cref="TwinCatBuilds"/>); null when it is not known, and the rules then take the safe side.</param>
    public static PlcImportPlan Plan(PlcOpenManifest manifest, PlcTreeSnapshot project, string onConflict, string? xaeVersion, bool allowChildRemoval = false,
        int? ruleBuild = null)
    {
        var mode = PlcOpenConflictModes.Normalize(onConflict);
        var refusals = new List<string>();
        var warnings = new List<string>();
        var items = new List<PlcImportItem>();
        var folders = new List<string>();

        if (manifest.Objects.Count == 0)
            refusals.Add("The file holds no object to import.");
        foreach (var duplicate in manifest.Objects.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            refusals.Add($"The file holds {duplicate.Count()} objects named '{duplicate.Key}'.");

        foreach (var o in manifest.Objects)
        {
            var landing = o.LandingPath;
            // Folders the import would create, and a landing folder that is not a folder.
            var segments = landing.Split('^');
            for (var i = 1; i < segments.Length; i++)
            {
                var prefix = string.Join('^', segments[..i]);
                if (project.Find(prefix) is { } existingFolder)
                {
                    if (existingFolder.Kind != "Folder")
                        refusals.Add($"{o.Kind} '{o.Name}' would land in '{prefix}', which is a {existingFolder.Kind}, not a folder.");
                }
                else if (!folders.Contains(prefix, StringComparer.OrdinalIgnoreCase))
                    folders.Add(prefix);
            }

            var atPath = project.Find(landing);
            var elsewhere = atPath is null ? project.ObjectsNamed(o.Name).FirstOrDefault() : null;
            if (atPath is null && elsewhere is null)
            {
                items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, "create", ObjectId: o.ObjectId, StBodies: o.StBodies));
                continue;
            }

            if (atPath is null)
            {
                var text = $"an object named '{o.Name}' exists at '{elsewhere!.RelativePath}' ({elsewhere.Kind})";
                items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, "refused", elsewhere.RelativePath, elsewhere.Kind, text, ObjectId: o.ObjectId));
                refusals.Add($"{o.Kind} '{o.Name}': {text}, and the file puts it at '{landing}'. Names are unique in a PLC project, and what the import does " +
                             "with a name used in another folder was not measured. Rename or move one of them first.");
                continue;
            }

            var conflict = $"'{landing}' exists already ({atPath.Kind})";
            if (mode == PlcOpenConflictModes.Fail)
            {
                items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, "refused", atPath.RelativePath, atPath.Kind, conflict, ObjectId: o.ObjectId));
                refusals.Add($"{o.Kind} '{o.Name}': {conflict}. onConflict=fail refuses the import; pass replace, skip or rename to resolve it.");
                continue;
            }
            if (o.Kind != "functionBlock" || atPath.Kind != "FunctionBlock")
            {
                items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, "refused", atPath.RelativePath, atPath.Kind, conflict, ObjectId: o.ObjectId));
                refusals.Add($"{o.Kind} '{o.Name}': {conflict}. onConflict={mode} was measured for a function block over a function block only; " +
                             "for this kind it is refused. Delete or rename the existing object first.");
                continue;
            }

            if (mode == PlcOpenConflictModes.Replace)
            {
                if (atPath.Language is { } now && o.Language is { } file && KnownLanguage(file) && StorageOf(now) != StorageOf(file))
                {
                    items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, "refused", atPath.RelativePath, atPath.Kind, conflict, ObjectId: o.ObjectId));
                    refusals.Add($"{o.Kind} '{o.Name}': the object is {now} and the file holds {file}. A replace never changes the body language; delete the object first.");
                    continue;
                }
                var wanted = o.Children.Select(ChildName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var removed = project.ChildrenOf(atPath.RelativePath).Where(c => c.IsMember && !wanted.Contains(c.Name))
                    .Select(c => $"{c.Kind} {c.Name}").ToList();
                if (removed.Count > 0 && !allowChildRemoval)
                    refusals.Add($"{o.Kind} '{o.Name}': the replace deletes children the file does not hold: {string.Join(", ", removed)} (measured on 3.1.4026). " +
                                 "Pass allowChildRemoval=true to accept that; the backup keeps them.");
                items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, "replace", atPath.RelativePath, atPath.Kind, conflict,
                    removed.Count > 0 ? removed : null, o.ObjectId, o.StBodies));
                continue;
            }
            items.Add(new PlcImportItem(o.Kind, o.Name, landing, o.Language, o.Children, mode, atPath.RelativePath, atPath.Kind, conflict, ObjectId: o.ObjectId, StBodies: o.StBodies));
        }

        // A negation on a box input that another box feeds, in LD: the 3.1.4024 LD import stores the POU without it, and the
        // POU then builds as different logic (docs/GRAPHICAL_PROBES.md, section 14.1).
        if (!TwinCatBuilds.Is4026OrLater(ruleBuild))
        {
            foreach (var o in manifest.Objects.Where(o => o.LdBoxFedNegations is { Count: > 0 }))
            {
                if (items.FirstOrDefault(i => string.Equals(i.Name, o.Name, StringComparison.OrdinalIgnoreCase)) is not { Action: "create" or "replace" or "rename" })
                    continue;
                refusals.Add($"{o.Kind} '{o.Name}': its LD body negates a box input fed by another box or a parallel branch, or a box output " +
                             $"({string.Join(", ", o.LdBoxFedNegations!.Take(10))}{(o.LdBoxFedNegations!.Count > 10 ? " ..." : "")}). TwinCAT 3.1.4024 imports a " +
                             "negated input fed by a box as NWL without the negation (measured; the other shapes were not measured), so the POU could build as " +
                             $"different logic. The build is {TwinCatBuilds.Describe(ruleBuild)}. Import a file without these negations and set them " +
                             "afterwards with edit_plc_network_elements (set_pin_modifier), or move the object with its native file (import_plc_source_files).");
            }
        }

        // Library references: a reference that exists already is a conflict no probe covered.
        var libraries = manifest.Libraries ?? [];
        foreach (var library in libraries)
        {
            var existing = project.Entries.FirstOrDefault(e => e.Kind is "LibraryReference" or "PlaceholderReference" && SameLibrary(e.Name, library));
            if (existing is not null)
                refusals.Add($"The file carries the library reference '{library}', and the project has '{existing.Name}' already. What the import does with it was not measured; " +
                             "export without the library references, or remove the reference first.");
            else
                warnings.Add($"The file carries the library reference '{library}'; the import may add it to the project.");
        }

        int? option = null;
        if (items.Any(i => i.Action is PlcOpenConflictModes.Replace or PlcOpenConflictModes.Skip or PlcOpenConflictModes.Rename))
        {
            var (mapped, refusal) = PlcOpenConflictModes.Option(mode, xaeVersion);
            if (refusal is not null)
                refusals.Add(refusal);
            option = mapped;
        }
        else
            option = PlcOpenConflictModes.OptionNone;
        if (refusals.Count > 0)
            option = null;
        if (folders.Count > 0)
            warnings.Add($"The import creates the folder(s) {string.Join(", ", folders)}.");
        return new PlcImportPlan(mode, option, items, folders, libraries, refusals, warnings);
    }

    /// <summary>"Action ActReset" -> "ActReset".</summary>
    internal static string ChildName(string child) => child[(child.IndexOf(' ') + 1)..];

    internal static string ChildKind(string child) => child[..Math.Max(0, child.IndexOf(' '))];

    private static bool SameLibrary(string treeName, string library)
    {
        static string Core(string s) => s.Split(',')[0].Trim().TrimStart('#');
        return string.Equals(Core(treeName), Core(library), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool KnownLanguage(string language) => language is "ST" or "FBD" or "LD" or "CFC" or "SFC" or "IL";

    internal static string StorageOf(string language) => language is "FBD" or "LD" ? "NWL" : language;
}

/// <summary>What the post-check found for one object of the file.</summary>
/// <param name="State">"Created", "Replaced", "Skipped", "Renamed", "Missing" or "Wrong".</param>
/// <param name="TreePath">Where it is now (relative path); for rename the new object.</param>
/// <param name="FingerprintChanges">For a replace: each part and whether its body or declaration changed.</param>
public sealed record PlcImportObjectState(string Name, string Kind, string LandingPath, string Planned, string State, string? TreePath,
    string? ExpectedLanguage, string? Language, IReadOnlyList<string>? MissingChildren, IReadOnlyList<string>? RemovedChildren,
    string? GuidBefore, string? GuidAfter, IReadOnlyList<string>? FingerprintChanges, IReadOnlyList<string> Problems);

/// <summary>The post-check of a PLCopen import (plan section 3, step 5).</summary>
/// <param name="UnexpectedObjects">Objects that appeared and no object of the file accounts for (a "Name_1" the import made on its own).</param>
/// <param name="GuidChanges">Objects and children whose GUID changed.</param>
/// <param name="RemovedChildren">Children present before and absent after.</param>
/// <param name="Problems">Everything that makes the import fail the check.</param>
public sealed record PlcImportCheck(bool Succeeded, IReadOnlyList<PlcImportObjectState> Objects, IReadOnlyList<string> UnexpectedObjects,
    IReadOnlyList<string> GuidChanges, IReadOnlyList<string> RemovedChildren, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes)
{
    /// <summary>
    /// Compares the tree after the import with the tree before and the plan. Succeeded only when every object of the
    /// file is where the plan said, with its children and language; no object appeared that the file does not account
    /// for; nothing was removed that the plan did not name; a skipped object is unchanged; and no GUID changed.
    /// </summary>
    public static PlcImportCheck Evaluate(PlcImportPlan plan, PlcTreeSnapshot before, PlcTreeSnapshot after)
    {
        var states = new List<PlcImportObjectState>();
        var problems = new List<string>();
        var notes = new List<string>();
        var accounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectedRemovals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = PlcTreeChanges.Compare(before, after);

        foreach (var item in plan.Objects)
        {
            var own = new List<string>();
            string? treePath = item.LandingPath;
            string state;
            if (item.Action == "rename")
            {
                treePath = FindRenamed(item, before, after);
                if (treePath is null)
                    own.Add($"no new object '{item.Name}_<n>' appeared next to '{item.LandingPath}'");
                if (Changed(before, after, item.LandingPath) is { Count: > 0 } touched)
                    own.Add($"the existing object changed although the import renames: {string.Join(", ", touched)}");
                accounted.Add(item.LandingPath);
            }
            accounted.Add(treePath ?? item.LandingPath);
            var entry = treePath is null ? null : after.Find(treePath);
            var old = before.Find(item.LandingPath);

            if (item.Action == "skip")
            {
                state = entry is null ? "Missing" : "Skipped";
                if (entry is null)
                    own.Add("the existing object is gone");
                else if (Changed(before, after, item.LandingPath) is { Count: > 0 } touched)
                    own.Add($"the object changed although the import skips it: {string.Join(", ", touched)}");
                states.Add(new PlcImportObjectState(item.Name, item.Kind, item.LandingPath, item.Action, own.Count > 0 ? "Wrong" : state, item.LandingPath,
                    item.Language, entry?.Language, null, null, old?.Guid, entry?.Guid, null, own));
                problems.AddRange(own.Select(p => $"{item.Name}: {p}"));
                continue;
            }

            if (entry is null)
            {
                if (item.Action != "rename")
                    own.Add($"'{item.LandingPath}' does not exist after the import");
                states.Add(new PlcImportObjectState(item.Name, item.Kind, item.LandingPath, item.Action, "Missing", null, item.Language, null, null, null,
                    old?.Guid, null, null, own));
                problems.AddRange(own.Select(p => $"{item.Name}: {p}"));
                continue;
            }

            if (ExpectedTreeKinds(item.Kind) is { } kinds && !kinds.Contains(entry.Kind))
                own.Add($"it is a {entry.Kind}, the file holds a {item.Kind}");
            if (item.Language is { } fileLanguage && PlcOpenImportPlanner.KnownLanguage(fileLanguage) && entry.Language is { } language &&
                PlcOpenImportPlanner.StorageOf(language) != PlcOpenImportPlanner.StorageOf(fileLanguage))
                own.Add($"its body is {language}, the file holds {fileLanguage}");

            var missing = new List<string>();
            foreach (var child in item.Children)
            {
                var name = PlcOpenImportPlanner.ChildName(child);
                var kind = PlcOpenImportPlanner.ChildKind(child);
                var found = after.Find($"{treePath}^{name}");
                if (found is null || (kind != "Object" && found.Kind != kind))
                    missing.Add(child);
            }
            if (missing.Count > 0)
                own.Add($"children missing: {string.Join(", ", missing)}");
            foreach (var (part, text) in item.StBodies ?? new Dictionary<string, string>())
            {
                var partEntry = after.Find(part.Length == 0 ? treePath! : $"{treePath}^{part}");
                if (partEntry?.Fingerprint is { } fingerprint && !string.Equals(fingerprint, PlcCodeComparison.Fingerprint(text), StringComparison.OrdinalIgnoreCase))
                    own.Add($"the ST body of {(part.Length == 0 ? item.Name : part)} is not the one in the file");
            }

            List<string>? removed = null;
            List<string>? fingerprints = null;
            if (item.Action == "replace" && old is not null)
            {
                removed = before.Subtree(item.LandingPath).Where(e => e.IsMember && after.Find(e.RelativePath) is null)
                    .Select(e => $"{e.Kind} {e.RelativePath[(item.LandingPath.Length + 1)..]}").ToList();
                var announced = (item.ChildrenRemoved ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var gone in removed)
                {
                    expectedRemovals.Add(item.LandingPath + "^" + PlcOpenImportPlanner.ChildName(gone));
                    // Accessors go with their property.
                    var top = PlcOpenImportPlanner.ChildName(gone).Split('^')[0];
                    if (!announced.Any(a => string.Equals(PlcOpenImportPlanner.ChildName(a), top, StringComparison.OrdinalIgnoreCase)))
                        own.Add($"the replace removed {gone}, which the plan did not name");
                }
                fingerprints = before.Subtree(item.LandingPath)
                    .Select(e => (Before: e, After: after.Find(e.RelativePath)))
                    .Where(p => p.After is not null)
                    .Select(p => $"{(p.Before.RelativePath.Length > item.LandingPath.Length ? p.Before.RelativePath[(item.LandingPath.Length + 1)..] : p.Before.Name)}: " +
                                 Describe(p.Before, p.After!))
                    .ToList();
                if (removed.Count == 0)
                    removed = null;
            }

            if (old?.Guid is not null && entry.Guid is not null && !PlcTreeChanges.SameGuid(old.Guid, entry.Guid) && item.Action == "replace")
                own.Add($"the GUID changed from {old.Guid} to {entry.Guid}");
            if (item.Action == "create" && item.ObjectId is not null && entry.Guid is not null && !PlcTreeChanges.SameGuid(item.ObjectId, entry.Guid))
                notes.Add($"{item.Name}: XAE gave it the GUID {entry.Guid}, the file records {item.ObjectId}.");

            state = own.Count > 0 ? "Wrong" : item.Action switch { "replace" => "Replaced", "rename" => "Renamed", _ => "Created" };
            states.Add(new PlcImportObjectState(item.Name, item.Kind, item.LandingPath, item.Action, state, treePath, item.Language, entry.Language,
                missing.Count > 0 ? missing : null, removed, old?.Guid, entry.Guid, fingerprints, own));
            problems.AddRange(own.Select(p => $"{item.Name}: {p}"));
        }

        // Objects that appeared and that no object of the file accounts for.
        var unexpected = new List<string>();
        foreach (var created in changes.Created)
        {
            var entry = after.Find(created)!;
            if (entry.IsMember || entry.Kind == "Folder")
                continue;
            if (accounted.Contains(created))
                continue;
            unexpected.Add($"{created} ({entry.Kind})");
        }
        foreach (var u in unexpected)
            problems.Add($"the import created {u}, which no object of the file accounts for" +
                         (Regex.IsMatch(u, @"_\d+ \(") ? " (a renamed copy)" : ""));

        var removedChildren = new List<string>();
        foreach (var gone in changes.Removed)
        {
            var entry = before.Find(gone)!;
            if (entry.IsMember)
                removedChildren.Add($"{gone} ({entry.Kind})");
            if (expectedRemovals.Contains(gone) || expectedRemovals.Any(r => gone.StartsWith(r + "^", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (plan.Objects.Any(o => o.Action == "replace" && gone.StartsWith(o.LandingPath + "^", StringComparison.OrdinalIgnoreCase)))
                continue; // reported per object above
            problems.Add($"the import removed {gone} ({entry.Kind})");
        }

        var extraFolders = changes.Created.Where(c => after.Find(c)!.Kind == "Folder" && !plan.FoldersToCreate.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        if (extraFolders.Count > 0)
            notes.Add($"Folders created that the plan did not list: {string.Join(", ", extraFolders)}.");
        var unknownGuids = states.Where(s => s.State is "Created" or "Replaced" or "Renamed" && s.GuidAfter is null).Select(s => s.Name).ToList();
        if (unknownGuids.Count > 0)
            notes.Add($"The GUID of {string.Join(", ", unknownGuids)} is not in a file yet; save_project writes it.");

        return new PlcImportCheck(problems.Count == 0, states, unexpected, changes.GuidChanged, removedChildren, problems, notes);
    }

    private static string Describe(PlcTreeEntry before, PlcTreeEntry after)
    {
        var body = before.Fingerprint is null && after.Fingerprint is null ? null
            : before.Fingerprint == after.Fingerprint ? "body same" : "body changed";
        var declaration = before.DeclarationHash is null && after.DeclarationHash is null ? null
            : string.Equals(before.DeclarationHash, after.DeclarationHash, StringComparison.OrdinalIgnoreCase) ? "declaration same" : "declaration changed";
        var parts = new[] { body, declaration }.OfType<string>().ToList();
        return parts.Count == 0 ? "no text" : string.Join(", ", parts);
    }

    /// <summary>
    /// Whether the texts of a tree entry changed: the declaration hash, the body's semantic fingerprint, or the exact
    /// body hash. The fingerprint leaves out the CFC layout (Bounds, PageArea, routing) and renumbers Ids, so a body
    /// that only moved or got other Ids is caught by the exact hash. Both hashes come from the same read path.
    /// </summary>
    public static bool TextChanged(PlcTreeEntry before, PlcTreeEntry after)
        => before.Fingerprint != after.Fingerprint
           || !string.Equals(before.DeclarationHash, after.DeclarationHash, StringComparison.OrdinalIgnoreCase)
           || before.ImplementationHash is not null && after.ImplementationHash is not null &&
              !string.Equals(before.ImplementationHash, after.ImplementationHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>Parts of an existing object whose text or GUID changed, or that appeared or went.</summary>
    private static List<string> Changed(PlcTreeSnapshot before, PlcTreeSnapshot after, string path)
    {
        var result = new List<string>();
        foreach (var e in before.Subtree(path))
        {
            var now = after.Find(e.RelativePath);
            if (now is null)
                result.Add($"{e.RelativePath} removed");
            else if (e.Fingerprint != now.Fingerprint || !string.Equals(e.DeclarationHash, now.DeclarationHash, StringComparison.OrdinalIgnoreCase))
                result.Add($"{e.RelativePath} changed");
            else if (TextChanged(e, now))
                result.Add($"{e.RelativePath} changed in layout or element Ids only");
            else if (e.Guid is not null && now.Guid is not null && !PlcTreeChanges.SameGuid(e.Guid, now.Guid))
                result.Add($"{e.RelativePath} has a new GUID");
        }
        result.AddRange(after.Subtree(path).Where(e => before.Find(e.RelativePath) is null).Select(e => $"{e.RelativePath} added"));
        return result;
    }

    private static string? FindRenamed(PlcImportItem item, PlcTreeSnapshot before, PlcTreeSnapshot after)
    {
        var folder = item.LandingPath.Contains('^') ? item.LandingPath[..item.LandingPath.LastIndexOf('^')] : "";
        var pattern = new Regex("^" + Regex.Escape(item.Name) + @"_\d+$", RegexOptions.IgnoreCase);
        return after.ChildrenOf(folder).Where(e => pattern.IsMatch(e.Name) && before.Find(e.RelativePath) is null)
            .Select(e => e.RelativePath).FirstOrDefault();
    }

    /// <summary>The tree kinds an object kind of a PLCopen file becomes; null when any kind is accepted.</summary>
    public static IReadOnlyList<string>? ExpectedTreeKinds(string kind) => kind switch
    {
        "functionBlock" => ["FunctionBlock"],
        "program" => ["Program"],
        "function" => ["Function"],
        "dataType" => ["Struct", "Enum", "Union", "Alias"],
        "globalVars" => ["Gvl"],
        _ => null,
    };
}
