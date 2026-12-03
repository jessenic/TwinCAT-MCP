namespace TwinCatMcp.Source.Models;

/// <summary>A lightweight index entry for a discovered POU/GVL/DUT file — enough to locate and identify it without parsing.</summary>
/// <param name="Members">The POU's actions, methods, properties (with Get and Set) and transitions; null when it has none.</param>
public sealed record PlcObjectSummary(
    string Name,
    PlcObjectKind Kind,
    string RelativePath,
    string Guid,
    DateTimeOffset LastModifiedUtc,
    IReadOnlyList<PlcMemberInfo>? Members = null);

/// <summary>A member stored in a POU file below the object.</summary>
/// <param name="Name">The path below the object: "ActStart", "M_Calc", "P_Value.Get". The tools address it as "FB_Sample.P_Value.Get".</param>
/// <param name="Kind">The element: Action, Method, Property, Get, Set or Transition.</param>
/// <param name="Guid">The member's Id, or null when it has none.</param>
/// <param name="ImplementationLanguage">ST, FBD, LD, CFC, SFC, ...; null when the member has no body (a property).</param>
public sealed record PlcMemberInfo(string Name, string Kind, string? Guid, string? ImplementationLanguage);

/// <summary>The full text content of a POU/GVL/DUT, as stored in its &lt;Declaration&gt; / &lt;Implementation&gt; CDATA blocks.</summary>
/// <param name="Member">For a member read: its path below the object ("M_Calc"); null for the object itself.</param>
/// <param name="MemberKind">For a member read: Action, Method, Property, Get, Set or Transition.</param>
/// <param name="Members">For an object read: its members (address them as Name.Member).</param>
/// <param name="FileSha256">SHA-256 of the file as read; pass it as expectedFileSha256 to a write.</param>
public sealed record PlcObjectSource(
    string Name,
    PlcObjectKind Kind,
    string RelativePath,
    string Guid,
    string? Declaration,
    string? Implementation,
    string? ImplementationLanguage,
    string? ImplementationView = null,
    IReadOnlyList<NwlNetworkInfo>? Networks = null,
    int? Network = null,
    CodeFileInfo? ImplementationFile = null,
    CodeFileInfo? DeclarationFile = null,
    int? ImplementationLength = null,
    int? NotRenderedCount = null,
    GraphicalBodyInfo? Body = null,
    string? Notice = null,
    string? Member = null,
    string? MemberKind = null,
    IReadOnlyList<PlcMemberInfo>? Members = null,
    string? FileSha256 = null);

/// <param name="Name">The address of what matched: the object ("FB_Sample") or a member ("FB_Sample.M_Calc").</param>
/// <param name="MemberKind">Action, Method, Property, Get, Set or Transition for a member; null for the object.</param>
public sealed record SearchHit(
    string Name,
    PlcObjectKind Kind,
    string RelativePath,
    string Region,
    int LineNumber,
    string Snippet,
    string? MemberKind = null);

/// <summary>Result of a (possibly dry-run) edit to a PLC object's declaration or implementation text.</summary>
/// <param name="Verified">After a write: the file was read again and holds the new text. False with <paramref name="Error"/> when it does not.</param>
/// <param name="Error">Why nothing was written (a refusal or a conflict), or what the file holds after a write that did not verify.</param>
/// <param name="Target">The object or member written ("FB_Sample.M_Calc").</param>
/// <param name="FileSha256Before">SHA-256 of the file before the write.</param>
/// <param name="FileSha256After">SHA-256 of the file after the write (for a dry run: what it would be).</param>
/// <param name="Conflict">True when the file changed since it was read; nothing was written.</param>
/// <param name="CurrentFileSha256">With <paramref name="Conflict"/>: the file's SHA-256 now.</param>
/// <param name="Repairs">Graphical bodies: what the server changed in the inserted or changed parts.</param>
/// <param name="Removals">Graphical bodies: what the edit removes.</param>
/// <param name="RemovalCount">Graphical bodies: the number to pass as allowRemoval when the removals are intended.</param>
public sealed record EditResult(
    bool Changed,
    bool Applied,
    string RelativePath,
    string? DiffPreview,
    IReadOnlyList<string> Warnings,
    bool? Verified = null,
    string? Error = null,
    string? Target = null,
    string? FileSha256Before = null,
    string? FileSha256After = null,
    bool? Conflict = null,
    string? CurrentFileSha256 = null,
    IReadOnlyList<string>? Repairs = null,
    IReadOnlyList<string>? Removals = null,
    int? RemovalCount = null);
