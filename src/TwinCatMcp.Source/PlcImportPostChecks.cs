using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>One object a PLCopen export is expected to hold, from the tree walk.</summary>
/// <param name="Kind">Tree kind (FunctionBlock, Gvl, Struct ...).</param>
/// <param name="Members">Direct members as "Kind Name" (Action, Method, Property, Transition).</param>
public sealed record PlcExportExpectation(string RelativePath, string Name, string Kind, IReadOnlyList<string> Members);

/// <summary>A PLCopen export compared with what the tree says it should hold (plan section 3, export step 4).</summary>
/// <param name="MissingObjects">Objects of the selection that are not in the file.</param>
/// <param name="MissingChildren">"Object.Child" for actions, methods, properties and transitions that are not in the file.</param>
/// <param name="WithoutPlainText">Objects and children whose declaration the file does not hold as text.</param>
/// <param name="NotChecked">Objects of the selection whose kind the PLCopen reader does not know (interfaces, visualisations ...).</param>
public sealed record PlcExportCheck(IReadOnlyList<string> MissingObjects, IReadOnlyList<string> MissingChildren, IReadOnlyList<string> WithoutPlainText,
    IReadOnlyList<string> NotChecked)
{
    public bool Complete => MissingObjects.Count == 0 && MissingChildren.Count == 0;

    /// <summary>Tree kinds a PLCopen file holds as an element the manifest reads.</summary>
    public static readonly IReadOnlySet<string> ExportedKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "Program", "Function", "FunctionBlock", "Struct", "Enum", "Union", "Alias", "Gvl",
    };

    private static readonly IReadOnlySet<string> MemberKinds = new HashSet<string>(StringComparer.Ordinal) { "Action", "Method", "Property", "Transition" };

    /// <summary>The objects a selection of a snapshot should export: the object, or every object below a folder (or the project).</summary>
    public static IReadOnlyList<PlcExportExpectation> Expect(PlcTreeSnapshot snapshot, string relativePath)
    {
        var result = new List<PlcExportExpectation>();
        foreach (var entry in snapshot.Subtree(relativePath).Where(e => !e.IsMember && e.Kind != "Folder"))
        {
            // Objects inside a library manager or a task are not PLC source objects.
            if (entry.RelativePath.Length == 0)
                continue;
            var members = snapshot.ChildrenOf(entry.RelativePath).Where(c => MemberKinds.Contains(c.Kind)).Select(c => $"{c.Kind} {c.Name}").ToList();
            result.Add(new PlcExportExpectation(entry.RelativePath, entry.Name, entry.Kind, members));
        }
        return result;
    }

    public static PlcExportCheck Compare(PlcOpenManifest manifest, IReadOnlyList<PlcExportExpectation> expected)
    {
        var missingObjects = new List<string>();
        var missingChildren = new List<string>();
        var notChecked = new List<string>();
        foreach (var want in expected)
        {
            if (!ExportedKinds.Contains(want.Kind))
            {
                // Library references, tasks and other infrastructure are not PLC objects; only name the ones that are.
                if (want.Kind is "Interface" or "Visualization" or "ParameterList" or "GlobalTextList" or "ImagePool" or "UmlClassDiagram")
                    notChecked.Add($"{want.RelativePath} ({want.Kind})");
                continue;
            }
            var found = manifest.Objects.FirstOrDefault(o => string.Equals(o.Name, want.Name, StringComparison.OrdinalIgnoreCase) && o.Kind != "other");
            if (found is null)
            {
                missingObjects.Add($"{want.RelativePath} ({want.Kind})");
                continue;
            }
            var have = found.Children.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var member in want.Members)
                if (!have.Contains(member))
                    missingChildren.Add($"{want.Name}.{PlcOpenImportPlanner.ChildName(member)} ({PlcOpenImportPlanner.ChildKind(member)})");
        }
        var withoutText = manifest.Objects.SelectMany(o => o.WithoutPlainText()).ToList();
        return new PlcExportCheck(missingObjects, missingChildren, withoutText, notChecked);
    }
}

/// <summary>One part (the object, or an action, method, property, accessor or transition) of a native PLC object file.</summary>
/// <param name="Path">Names from the object down, joined with '^' ("FB_A", "FB_A^Value^Get").</param>
/// <param name="Kind">The tree kind it becomes (Method, Action, Property, PropertyGet, PropertySet, Transition), or the object element.</param>
public sealed record NativeFilePart(string Path, string Kind, string? Id, string? Declaration, string? Implementation);

/// <summary>What the post-check found for one file of a native import.</summary>
/// <param name="State">"Created", "NotCreated" or "Existed" (an object of that name was there before the call).</param>
/// <param name="TreePath">Relative path of the created object.</param>
/// <param name="MissingParts">Parts of the file that are not in the tree.</param>
/// <param name="DifferentParts">Parts whose declaration or body differs from the file (bodies compared by fingerprint).</param>
public sealed record NativeImportFileState(string File, string? Name, string State, string? TreePath, string? Kind, string? FileGuid, string? Guid,
    IReadOnlyList<string> Children, IReadOnlyList<string>? MissingParts, IReadOnlyList<string>? DifferentParts, IReadOnlyList<string> Problems);

/// <summary>The post-check of a native import (plan section 3, native import step 2).</summary>
public sealed record NativeImportCheckResult(bool Succeeded, IReadOnlyList<NativeImportFileState> Files, IReadOnlyList<string> UnexpectedObjects)
{
    /// <summary>Relative paths of objects this call created (files that produced an object, and unexpected new objects).</summary>
    public IReadOnlyList<string> CreatedPaths => Files.Where(f => f.State == "Created" && f.TreePath is not null).Select(f => f.TreePath!)
        .Concat(UnexpectedObjects.Select(u => u.Split(" (")[0])).ToList();

    /// <summary>
    /// Compares the parent's subtree after a native import with the one before, file by file: the object exists under
    /// the parent with the file's Name, has every member of the file, its GUID is the file's, and each declaration and
    /// body equals the file's (graphical bodies by semantic fingerprint).
    /// </summary>
    /// <param name="parent">Relative path of the import's parent ("" for the PLC project root).</param>
    public static NativeImportCheckResult Evaluate(IReadOnlyList<string> files, PlcTreeSnapshot before, PlcTreeSnapshot after, string parent)
    {
        var results = new List<NativeImportFileState>();
        var accounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            IReadOnlyList<NativeFilePart> parts;
            try
            {
                parts = NativeFileParts.Read(file);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                results.Add(new NativeImportFileState(file, null, "NotCreated", null, null, null, null, [], null, null, [$"the file cannot be read: {ex.Message}"]));
                continue;
            }
            var root = parts[0];
            var path = parent.Length == 0 ? root.Path : $"{parent}^{root.Path}";
            accounted.Add(path);
            var entry = after.Find(path);
            var existed = before.Find(path) is not null;
            var problems = new List<string>();
            if (entry is null)
            {
                results.Add(new NativeImportFileState(file, root.Path, "NotCreated", null, null, root.Id, null, [], null, null, ["no object of this name appeared under the parent"]));
                continue;
            }
            if (existed)
                problems.Add("an object of this name was there before the import; it is not known whether the file replaced it");

            var missing = new List<string>();
            var different = new List<string>();
            foreach (var part in parts)
            {
                var partPath = parent.Length == 0 ? part.Path : $"{parent}^{part.Path}";
                var now = after.Find(partPath);
                if (now is null)
                {
                    missing.Add($"{part.Path} ({part.Kind})");
                    continue;
                }
                if (part.Declaration is not null && now.DeclarationHash is not null &&
                    !string.Equals(PlcCodeComparison.Fingerprint(part.Declaration), now.DeclarationHash, StringComparison.OrdinalIgnoreCase))
                    different.Add($"{part.Path} declaration");
                if (part.Implementation is not null && now.Fingerprint is not null &&
                    !string.Equals(PlcBodyFingerprint.Of(part.Implementation), now.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    different.Add($"{part.Path} implementation");
            }
            if (missing.Count > 0)
                problems.Add($"parts of the file missing in the tree: {string.Join(", ", missing)}");
            if (different.Count > 0)
                problems.Add($"parts that differ from the file: {string.Join(", ", different)}");
            if (root.Id is not null && entry.Guid is not null && !PlcTreeChanges.SameGuid(root.Id, entry.Guid))
                problems.Add($"XAE gave it the GUID {entry.Guid}; the file has {root.Id}");
            var children = after.Subtree(path).Where(e => e.IsMember).Select(e => $"{e.Kind} {e.RelativePath[(path.Length + 1)..]}").ToList();
            results.Add(new NativeImportFileState(file, root.Path, existed ? "Existed" : "Created", path, entry.Kind, root.Id, entry.Guid, children,
                missing.Count > 0 ? missing : null, different.Count > 0 ? different : null, problems));
        }

        var unexpected = after.ChildrenOf(parent)
            .Where(e => before.Find(e.RelativePath) is null && !accounted.Contains(e.RelativePath))
            .Select(e => $"{e.RelativePath} ({e.Kind})").ToList();
        return new NativeImportCheckResult(results.All(r => r.State == "Created" && r.Problems.Count == 0) && unexpected.Count == 0, results, unexpected);
    }
}

/// <summary>Reads the parts of a native PLC object file (.TcPOU, .TcGVL, .TcDUT, .TcIO).</summary>
public static class NativeFileParts
{
    private static readonly Dictionary<string, string> MemberKinds = new(StringComparer.Ordinal)
    {
        ["Method"] = "Method", ["Action"] = "Action", ["Property"] = "Property", ["Get"] = "PropertyGet", ["Set"] = "PropertySet", ["Transition"] = "Transition",
    };

    /// <summary>The object first, then its members (declaration and body texts as all their text nodes joined).</summary>
    public static IReadOnlyList<NativeFilePart> Read(string path)
    {
        var document = PlcFileText.ParseStrict(File.ReadAllBytes(path), path, utf8Only: true);
        var element = document.Root?.Elements().FirstOrDefault() ?? throw new ArgumentException($"'{path}' has no object element.");
        var name = (string?)element.Attribute("Name") ?? throw new ArgumentException($"'{path}': the object element has no Name.");
        var parts = new List<NativeFilePart> { Part(name, element.Name.LocalName, element) };
        Walk(element, name);
        return parts;

        void Walk(XElement owner, string ownerPath)
        {
            foreach (var member in owner.Elements().Where(e => MemberKinds.ContainsKey(e.Name.LocalName)))
            {
                var memberName = (string?)member.Attribute("Name") ?? member.Name.LocalName;
                var memberPath = $"{ownerPath}^{memberName}";
                parts.Add(Part(memberPath, MemberKinds[member.Name.LocalName], member));
                Walk(member, memberPath);
            }
        }
    }

    private static NativeFilePart Part(string path, string kind, XElement element)
    {
        var body = element.Element("Implementation")?.Elements().FirstOrDefault();
        string? implementation = body is null ? null
            : body.Name.LocalName.Equals("ST", StringComparison.OrdinalIgnoreCase) ? body.Value
            : body.ToString(SaveOptions.DisableFormatting);
        return new NativeFilePart(path, kind, (string?)element.Attribute("Id"), element.Element("Declaration")?.Value, implementation);
    }
}
