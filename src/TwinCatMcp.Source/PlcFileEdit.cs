using TwinCatMcp.Source.Models;

namespace TwinCatMcp.Source;

/// <summary>An object or member addressed by the file tools: "FB_Sample", "FB_Sample.M_Calc", "FB_Sample.P_Value.Get".</summary>
/// <param name="Object">The index entry of the file's object.</param>
/// <param name="MemberPath">The member names below the object, spelled as stored; empty for the object itself.</param>
/// <param name="Address">The object name and member names joined with dots.</param>
/// <param name="Member">The member, or null for the object itself.</param>
public sealed record PlcTarget(PlcObjectSummary Object, IReadOnlyList<string> MemberPath, string Address, PlcMemberInfo? Member)
{
    public bool IsMember => MemberPath.Count > 0;

    /// <summary>
    /// Finds the object or member a tool argument names. A dotted name is an object name and member names (object
    /// names cannot contain a dot). Otherwise an exact object name or GUID, then a member GUID, then a part of an
    /// object name (as before). Throws <see cref="InvalidOperationException"/> when nothing or more than one matches.
    /// </summary>
    public static PlcTarget Resolve(PlcProjectIndex index, string nameOrGuid, PlcObjectKind? kind)
    {
        if (string.IsNullOrWhiteSpace(nameOrGuid))
            throw new InvalidOperationException("nameOrGuid must not be empty.");
        var text = nameOrGuid.Trim();

        if (text.Contains('.'))
        {
            var parts = text.Split('.');
            if (parts.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException($"'{text}' is not a valid address: use Object.Member, for example FB_Sample.M_Calc or FB_Sample.P_Value.Get.");
            var owners = index.FindExact(parts[0], kind);
            var owner = Single(owners, parts[0], kind);
            return ForMember(index, owner, parts[1..]);
        }

        var exact = index.FindExact(text, kind);
        if (exact.Count > 0)
            return ForObject(Single(exact, text, kind));

        if (kind is null or PlcObjectKind.Pou && index.FindMemberByGuid(text) is { Count: > 0 } byGuid)
        {
            if (byGuid.Count > 1)
                throw new InvalidOperationException($"'{text}' is the Id of {byGuid.Count} members ({string.Join(", ", byGuid.Select(m => $"{m.Object.Name}.{m.Member.Name} at {m.Object.RelativePath}"))}).");
            var (obj, member) = byGuid[0];
            return new PlcTarget(obj, member.Name.Split('.'), $"{obj.Name}.{member.Name}", member);
        }

        return ForObject(Single(index.Find(text, kind), text, kind));
    }

    private static PlcTarget ForObject(PlcObjectSummary summary) => new(summary, [], summary.Name, null);

    private static PlcTarget ForMember(PlcProjectIndex index, PlcObjectSummary owner, IReadOnlyList<string> names)
    {
        var document = TcPlcObjectDocument.Load(index.ResolvePath(owner));
        PlcMemberInfo member;
        try
        {
            member = document.DescribeMember(names);
        }
        catch (InvalidDataException ex)
        {
            var known = document.Members();
            throw new InvalidOperationException(
                $"'{owner.Name}.{string.Join('.', names)}' does not exist: {ex.Message}" +
                (known.Count > 0 ? $" Members of {owner.Name}: {string.Join(", ", known.Select(m => m.Name))}." : $" {owner.Name} has no members."));
        }
        return new PlcTarget(owner, member.Name.Split('.'), $"{document.Name}.{member.Name}", member);
    }

    private static PlcObjectSummary Single(IReadOnlyList<PlcObjectSummary> matches, string nameOrGuid, PlcObjectKind? kind) => matches.Count switch
    {
        0 => throw new InvalidOperationException($"No PLC object found matching '{nameOrGuid}'" + (kind is { } k ? $" of kind {k}" : "") + "."),
        1 => matches[0],
        _ => throw new InvalidOperationException(
            $"'{nameOrGuid}' matches {matches.Count} objects ({string.Join(", ", matches.Select(m => $"{m.Name} [{m.Kind}] at {m.RelativePath}"))}). " +
            "Narrow the search with an exact name, a GUID, or a 'kind' hint."),
    };
}

/// <summary>What a file write would do, worked out before anything is touched.</summary>
/// <param name="Refusal">Why the write must not happen; null when it may.</param>
/// <param name="Unchanged">The new text equals the stored one.</param>
/// <param name="Apply">Makes the change in the loaded document (not on disk).</param>
/// <param name="Written">The text the element holds after the write (a graphical body with the server's repairs).</param>
/// <param name="Graphical">The element is a graphical body (FBD/LD, CFC or SFC).</param>
public sealed record PlcFileEditPlan(string? Refusal, bool Unchanged, string? Diff, IReadOnlyList<string> Warnings,
    Action<TcPlcObjectDocument>? Apply, string Written, bool Graphical,
    IReadOnlyList<string>? Repairs = null, IReadOnlyList<string>? Removals = null, int? RemovalCount = null);

/// <summary>
/// Plans a write of a declaration or a body of an object or member in its file. ST text replaces the element's text.
/// A graphical body (FBD/LD, CFC, SFC) can only be replaced by XML with the same root, and goes through
/// <see cref="GraphicalWriteGuard"/>: the format rules (only what the edit introduces is refused), the server's
/// repairs and the removal guard (allowRemoval); an SFC body is checked by <see cref="SfcValidator"/>. The new body is
/// then put into the file in place of the old one; the rest of the file keeps its bytes.
/// </summary>
public static class PlcFileEdit
{
    /// <param name="build">The TwinCAT build the project is pinned to (<see cref="TwinCatBuilds.PinnedBuildFor"/>); null when unknown.</param>
    public static PlcFileEditPlan Plan(TcPlcObjectDocument document, PlcTarget target, DeclarationEditor.Region region, string newText, int? allowRemoval, int? build = null)
    {
        var member = target.MemberPath;
        var warnings = new List<string>();

        if (region == DeclarationEditor.Region.Declaration)
        {
            var current = document.TryGetDeclarationText(member)
                ?? throw new InvalidOperationException($"'{target.Address}' has no declaration to replace (actions and transitions have none; they use the declaration of {target.Object.Name}).");
            return TextPlan(current, d => d.SetDeclarationText(newText, member));
        }

        var language = document.GetImplementationLanguage(member)
            ?? throw new InvalidOperationException($"'{target.Address}' has no <Implementation> body to edit (GVLs, DUTs and properties have none; write a property's Get or Set).");
        var stored = document.GetGraphicalImplementationXml(member);
        if (stored is null)
        {
            var current = document.GetImplementationText(member)
                ?? throw new InvalidOperationException($"'{target.Address}' is implemented in {TcPlcObjectDocument.DescribeLanguage(language)} and has no body that can be edited as text or XML.");
            if (GraphicalBody.RootTagOf(newText) is { } root && GraphicalBody.StorageFormats.Contains(root, StringComparer.OrdinalIgnoreCase))
                return Refuse($"'{target.Address}' is implemented in ST; it cannot be given a {root} body. Nothing was written.");
            return TextPlan(current, d => d.SetImplementationText(newText, member));
        }

        var storedRoot = GraphicalBody.RootTagOf(stored)!;
        var storedLanguage = GraphicalCodeRenderer.LanguageOf(stored) ?? storedRoot;
        if (!GraphicalBody.LooksLikeXml(newText))
            return Refuse($"'{target.Address}' is implemented in {storedLanguage}; its body can only be replaced with {storedRoot} XML as read_pou_source returns it " +
                          "with includeGraphicalXml=true (edit that XML). ST text never replaces a diagram. Nothing was written.");
        try
        {
            GraphicalBody.Parse(newText, expectedRoot: storedRoot);
        }
        catch (GraphicalBodyException ex) when (ex.Error == GraphicalBodyError.NotXml)
        {
            return Refuse($"The new {storedRoot} body for '{target.Address}' is not well-formed XML ({ex.InnerException?.Message ?? ex.Message}). Nothing was written.");
        }
        catch (GraphicalBodyException ex)
        {
            return Refuse($"The new body for '{target.Address}' has the wrong root element. {ex.Message} Nothing was written.");
        }

        if (string.Equals(stored, newText, StringComparison.Ordinal))
            return new PlcFileEditPlan(null, true, null, warnings, null, stored, true);

        // CFC checks instance names against the declaration: a member sees the POU's variables and its own.
        string? declaration = null;
        if (storedRoot == "CFC")
            declaration = string.Join("\n", new[] { document.TryGetDeclarationText(), target.IsMember ? document.TryGetDeclarationText(member) : null }.OfType<string>());

        var guard = GraphicalWriteGuard.Check(stored, newText, scope: null, allowRemoval, allowInputFlagMismatch: false, declaration, build);
        warnings.AddRange(guard.Warnings);
        var repairs = guard.Repairs.Count > 0 ? guard.Repairs : null;
        var removals = guard.Removals.Count > 0 ? guard.Removals : null;
        int? removalCount = guard.RemovalCount > 0 ? guard.RemovalCount : null;
        if (guard.Refusal is not null)
            return new PlcFileEditPlan(guard.Refusal + " Nothing was written.", false, null, warnings, null, stored, true, repairs, removals, removalCount);

        var body = guard.Body.Trim();
        // A body that lost its carriage returns on the way (a CRLF file, no CR left in the text) gets the file's
        // line end back. Raw line ends inside values read the same either way: an XML reader folds CRLF to LF.
        if (document.LineEnding == "\r\n" && !body.Contains('\r') && body.Contains('\n'))
            body = body.Replace("\n", "\r\n", StringComparison.Ordinal);
        // The IDE write gives every element without line breaks some (GraphicalXml.PrepareForWrite), because XAE
        // re-indents such parts of a set body and alters empty values. Bodies XAE wrote itself have a few such
        // elements (<NWL><XmlArchive><Data>), so doing it always would change bytes the edit did not touch. It is done
        // only when the new body has more of them than the stored one: a minified body or network was put in.
        if (UnbrokenParents(body) > UnbrokenParents(stored))
            body = GraphicalXml.PrepareForWrite(body);
        if (string.Equals(stored, body, StringComparison.Ordinal))
            return new PlcFileEditPlan(null, true, null, warnings, null, stored, true, repairs, removals, removalCount);

        var viewBefore = GraphicalCodeRenderer.Render(stored) ?? "";
        var viewAfter = GraphicalCodeRenderer.Render(body) ?? "";
        string? diff;
        if (viewBefore == viewAfter)
        {
            diff = null;
            warnings.Add(GraphicalXml.SameModel(stored, body)
                ? "The new body is the same model as the stored one (only layout whitespace or spelling differs); it is written as given."
                : "XmlChangedOutsideView: the XML changes, but the rendered view does not. Check the change in the XML (Body.BodyHash differs).");
        }
        else
        {
            diff = DeclarationEditor.BuildLineDiffPreview(viewBefore, viewAfter);
        }

        return new PlcFileEditPlan(null, false, diff, warnings, d => d.SetGraphicalImplementationXml(body, member), body, true, repairs, removals, removalCount);

        PlcFileEditPlan TextPlan(string current, Action<TcPlcObjectDocument> apply)
        {
            if (string.Equals(current, newText, StringComparison.Ordinal))
                return new PlcFileEditPlan(null, true, null, warnings, null, current, false);
            if (string.IsNullOrWhiteSpace(newText))
                warnings.Add("New text is empty or whitespace-only — double-check this is intentional.");
            return new PlcFileEditPlan(null, false, DeclarationEditor.BuildLineDiffPreview(current, newText), warnings, apply, newText, false);
        }

        PlcFileEditPlan Refuse(string reason) => new(reason, false, null, warnings, null, stored ?? "", stored is not null);
    }

    /// <summary>Elements that have child elements and no text at all (no line break between their children).</summary>
    private static int UnbrokenParents(string xml)
        => GraphicalXml.Parse(xml).DescendantsAndSelf().Count(e => e.HasElements && !e.Nodes().OfType<System.Xml.Linq.XText>().Any());
}
