namespace TwinCatMcp.Source;

/// <summary>One object or member of a PLC project tree, as the IDE showed it at one moment.</summary>
/// <param name="TreePath">Full tree path.</param>
/// <param name="RelativePath">Path below the PLC project node ("POUs^FB_Motor", "POUs^FB_Motor^ActReset").</param>
/// <param name="Kind">Tree kind: FunctionBlock, Program, Folder, Action, Method, PropertyGet, Gvl, LibraryReference ...</param>
/// <param name="Guid">The object's GUID from its file; null when not read or the file does not hold it yet.</param>
/// <param name="Language">Body language (ST, FBD, LD, CFC, SFC) when the texts were read.</param>
/// <param name="DeclarationHash">Hash of the declaration as reads return it, when the texts were read.</param>
/// <param name="ImplementationHash">Hash of the implementation as reads return it, when the texts were read.</param>
/// <param name="Fingerprint">Semantic fingerprint of a graphical body (layout and Ids left out), or the hash of an ST body.</param>
public sealed record PlcTreeEntry(string TreePath, string RelativePath, string Name, string Kind,
    string? Guid = null, string? Language = null, string? DeclarationHash = null, string? ImplementationHash = null, string? Fingerprint = null)
{
    /// <summary>Actions, methods, properties, accessors and transitions: parts stored inside their owner's file.</summary>
    public bool IsMember => PlcTreeSnapshot.MemberKinds.Contains(Kind);

    /// <summary>The parent's relative path ("" for the project root).</summary>
    public string ParentPath => RelativePath.LastIndexOf('^') is var at and >= 0 ? RelativePath[..at] : "";
}

/// <summary>
/// The objects of a PLC project tree, or of one subtree, at one moment (hardening plan section 3). Compared before and
/// after an import or a delete to say what was created, removed, replaced or given a new GUID.
/// </summary>
public sealed record PlcTreeSnapshot(string ProjectPath, IReadOnlyList<PlcTreeEntry> Entries, bool Truncated = false)
{
    public static readonly IReadOnlySet<string> MemberKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "Action", "Method", "Property", "PropertyGet", "PropertySet", "Transition", "InterfaceMethod", "InterfaceProperty",
        "InterfacePropertyGet", "InterfacePropertySet",
    };

    private Dictionary<string, PlcTreeEntry>? _byPath;

    private Dictionary<string, PlcTreeEntry> ByPath => _byPath ??= Entries
        .GroupBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The entry at a relative path, or null.</summary>
    public PlcTreeEntry? Find(string relativePath) => ByPath.GetValueOrDefault(relativePath.Trim('^'));

    /// <summary>Entries that are objects (not members, not folders).</summary>
    public IEnumerable<PlcTreeEntry> Objects => Entries.Where(e => !e.IsMember && e.Kind != "Folder");

    /// <summary>Objects with this name anywhere in the snapshot.</summary>
    public IEnumerable<PlcTreeEntry> ObjectsNamed(string name) => Objects.Where(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The direct children of an entry ("" for the root), in tree order.</summary>
    public IReadOnlyList<PlcTreeEntry> ChildrenOf(string relativePath)
    {
        var parent = relativePath.Trim('^');
        return Entries.Where(e => string.Equals(e.ParentPath, parent, StringComparison.OrdinalIgnoreCase) && e.RelativePath.Length > 0).ToList();
    }

    /// <summary>The entry and every entry below it.</summary>
    public IReadOnlyList<PlcTreeEntry> Subtree(string relativePath)
    {
        var root = relativePath.Trim('^');
        return Entries.Where(e => string.Equals(e.RelativePath, root, StringComparison.OrdinalIgnoreCase) ||
                                  e.RelativePath.StartsWith(root + "^", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Members below an object, as "Kind Name" with accessors as "PropertyGet Prop^Get" (paths relative to the object).</summary>
    public IReadOnlyList<string> MembersOf(string relativePath)
    {
        var root = relativePath.Trim('^');
        return Subtree(root).Where(e => e.IsMember).Select(e => $"{e.Kind} {e.RelativePath[(root.Length + 1)..]}").ToList();
    }

    /// <summary>The relative path of a full tree path, given the PLC project node.</summary>
    public static string Relative(string projectPath, string treePath)
        => treePath.Length > projectPath.Length && treePath.StartsWith(projectPath + "^", StringComparison.OrdinalIgnoreCase)
            ? treePath[(projectPath.Length + 1)..]
            : string.Equals(treePath, projectPath, StringComparison.OrdinalIgnoreCase) ? "" : treePath;
}

/// <summary>What changed between two snapshots of the same tree.</summary>
/// <param name="Created">Relative paths present after and not before.</param>
/// <param name="Removed">Relative paths present before and not after.</param>
/// <param name="GuidChanged">"path: before -> after" for entries whose GUID is known on both sides and differs.</param>
/// <param name="BodyChanged">Paths whose fingerprint or declaration hash differs (both sides read).</param>
public sealed record PlcTreeChanges(IReadOnlyList<string> Created, IReadOnlyList<string> Removed, IReadOnlyList<string> GuidChanged, IReadOnlyList<string> BodyChanged)
{
    public static PlcTreeChanges Compare(PlcTreeSnapshot before, PlcTreeSnapshot after)
    {
        var created = after.Entries.Where(e => e.RelativePath.Length > 0 && before.Find(e.RelativePath) is null).Select(e => e.RelativePath).ToList();
        var removed = before.Entries.Where(e => e.RelativePath.Length > 0 && after.Find(e.RelativePath) is null).Select(e => e.RelativePath).ToList();
        var guid = new List<string>();
        var body = new List<string>();
        foreach (var old in before.Entries)
        {
            if (after.Find(old.RelativePath) is not { } now)
                continue;
            if (old.Guid is not null && now.Guid is not null && !SameGuid(old.Guid, now.Guid))
                guid.Add($"{old.RelativePath}: {old.Guid} -> {now.Guid}");
            if ((old.Fingerprint is not null && now.Fingerprint is not null && old.Fingerprint != now.Fingerprint) ||
                (old.DeclarationHash is not null && now.DeclarationHash is not null && !string.Equals(old.DeclarationHash, now.DeclarationHash, StringComparison.OrdinalIgnoreCase)))
                body.Add(old.RelativePath);
        }
        return new PlcTreeChanges(created, removed, guid, body);
    }

    public static bool SameGuid(string? a, string? b)
        => a is not null && b is not null && string.Equals(a.Trim().Trim('{', '}'), b.Trim().Trim('{', '}'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Fingerprints of PLC bodies for before/after comparisons.</summary>
public static class PlcBodyFingerprint
{
    /// <summary>
    /// A graphical body's semantic fingerprint (layout left out, Ids numbered by first appearance), so a body XAE
    /// only renumbered compares equal; ST and anything unreadable: the hash reads return. Null for no body.
    /// </summary>
    public static string? Of(string? implementation)
    {
        if (implementation is null)
            return null;
        if (GraphicalCodeRenderer.RootTag(implementation) is not null && GraphicalBody.TryParse(implementation, out _) is { } body)
            return body.SemanticFingerprint();
        return PlcCodeComparison.Fingerprint(implementation);
    }
}
