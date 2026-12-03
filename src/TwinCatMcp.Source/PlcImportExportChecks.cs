using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>
/// File checks for the PLC import and export tools (plan section 3) that need no IDE: the PLCopen selection of a
/// tree path, the export target, what a PLCopen file holds, and the pre-check of native PLC object files.
/// </summary>
public static class PlcOpenSelection
{
    /// <summary>
    /// The PLCopen selection for a tree path relative to the PLC project node ("POUs^Drives^FB_Motor" becomes
    /// "POUs.Drives.FB_Motor"). The selection separates levels with '.' and several selections with ';', so a segment
    /// that holds either character would select something else; such a path is refused. An empty path is the whole project.
    /// </summary>
    public static string FromRelativePath(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return "";
        var segments = relativePath.Split('^');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
                throw new ArgumentException($"The tree path '{relativePath}' has an empty segment.");
            if (segment.Contains('.') || segment.Contains(';'))
                throw new ArgumentException($"The tree path segment '{segment}' contains '{(segment.Contains('.') ? '.' : ';')}'. " +
                                            "PLCopen export selects objects by a dot-separated path (';' separates several), so this segment would select a different object. " +
                                            "Export its parent folder instead, or rename the object.");
        }
        return string.Join('.', segments);
    }
}

/// <summary>Rules for the file a PLCopen export writes.</summary>
public static class PlcExportTarget
{
    /// <summary>Extensions of TwinCAT source and project files: an export never writes such a file.</summary>
    public static readonly IReadOnlyList<string> TwinCatExtensions =
    [
        ".TcPOU", ".TcGVL", ".TcDUT", ".TcIO", ".TcVIS", ".TcVMO", ".TcIPO", ".TcGTLO", ".TcTLO", ".TcTTO", ".TcRM",
        ".plcproj", ".tsproj", ".tspproj", ".tsp", ".xti", ".tmc", ".tpy", ".sln", ".tcmproj", ".tnzip", ".tpzip", ".library", ".compiled-library",
    ];

    /// <summary>
    /// Checks an export target and returns its full path. Refused: a relative, network or device path; a system
    /// folder; a TwinCAT source or project extension; a path inside one of <paramref name="plcProjectDirectories"/>;
    /// an existing directory; an existing file unless <paramref name="overwrite"/>.
    /// </summary>
    /// <returns>The full path and whether a file is there already (to be replaced, as <paramref name="overwrite"/> allows).</returns>
    public static (string FullPath, bool Exists) Check(string exportFilePath, IReadOnlyList<string> plcProjectDirectories, bool overwrite)
    {
        var full = ToolFilePaths.RequireAbsolute(exportFilePath, "exportFilePath");
        if (ToolFilePaths.IsInSystemFolder(full))
            throw new ArgumentException($"exportFilePath: '{full}' is inside a TwinCAT or Windows system folder; nothing is written there.");
        var extension = Path.GetExtension(full);
        if (TwinCatExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"exportFilePath: '{full}' has the TwinCAT file extension {extension}. A PLCopen export is an .xml file; it never replaces a project or source file.");
        foreach (var directory in plcProjectDirectories)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"exportFilePath: '{full}' is inside the PLC project folder '{root}'. Export to a folder outside the project, " +
                                            "so the export cannot replace or be mistaken for a project file.");
        }
        if (Directory.Exists(full))
            throw new ArgumentException($"exportFilePath: '{full}' is a directory. Give the path of the .xml file to write.");
        var exists = File.Exists(full);
        if (exists && !overwrite)
            throw new ArgumentException($"exportFilePath: '{full}' exists already. Pass overwrite=true to replace it, or choose a new file name.");
        return (full, exists);
    }
}

/// <summary>One object in a PLCopen file.</summary>
/// <param name="Kind">The POU type (program, functionBlock, function), dataType, or globalVars.</param>
/// <param name="Language">The body language of a POU (ST, FBD, LD, SFC, CFC, IL), when the file has a body.</param>
/// <param name="Folder">The folder the object lands in (caret path from the project structure); null when the file records none.</param>
/// <param name="Children">Actions, methods, properties and transitions as "Kind Name".</param>
/// <param name="DeclarationAsPlainText">Whether the file holds the declaration as text; without it comments and pragmas of the declaration are not in the file.</param>
public sealed record PlcOpenObject(string Kind, string Name, string? Language, string? Folder, IReadOnlyList<string> Children, bool DeclarationAsPlainText)
{
    /// <summary>The path relative to the PLC project node where the object is expected to land.</summary>
    public string LandingPath => Folder is { Length: > 0 } f ? f + "^" + Name : Name;
}

/// <summary>What a PLCopen XML file holds, read without the IDE.</summary>
public sealed record PlcOpenManifest(string Path, long Bytes, string Sha256, IReadOnlyList<PlcOpenObject> Objects, IReadOnlyList<string> Warnings)
{
    private static readonly string[] Namespaces = ["http://www.plcopen.org/xml/tc6_0200", "http://www.plcopen.org/xml/tc6_0201"];

    /// <summary>
    /// Reads a PLCopen file: an absolute local path, strict UTF-8 (or UTF-16 with a byte order mark), well-formed XML
    /// without a DTD, root element project in the PLCopen TC6 namespace. Throws <see cref="ArgumentException"/> or
    /// <see cref="FileNotFoundException"/> when the file is not one.
    /// </summary>
    public static PlcOpenManifest Read(string path)
    {
        var full = ToolFilePaths.RequireAbsolute(path, "exportFilePath");
        if (!File.Exists(full))
            throw new FileNotFoundException("exportFilePath: the PLCopen file was not found.", full);
        var bytes = File.ReadAllBytes(full);
        var root = PlcFileText.ParseStrict(bytes, full).Root
                   ?? throw new ArgumentException($"'{full}' has no root element.");
        if (root.Name.LocalName != "project" || !Namespaces.Contains(root.Name.NamespaceName))
            throw new ArgumentException($"'{full}' is not a PLCopen XML file: its root is <{root.Name.LocalName}> in namespace '{root.Name.NamespaceName}', " +
                                        "expected <project> in the PLCopen TC6 namespace.");
        XNamespace ns = root.Name.NamespaceName;

        // ObjectId -> folder path, from the project structure TwinCAT writes.
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var structure in root.Descendants().Where(e => e.Name.LocalName == "ProjectStructure"))
            Walk(structure, []);

        void Walk(XElement element, List<string> path)
        {
            foreach (var child in element.Elements())
            {
                if (child.Name.LocalName == "Folder")
                    Walk(child, [.. path, (string?)child.Attribute("Name") ?? ""]);
                else if (child.Name.LocalName == "Object")
                {
                    if ((string?)child.Attribute("ObjectId") is { } id)
                        folders.TryAdd(id, string.Join('^', path));
                    Walk(child, path);
                }
            }
        }

        var objects = new List<PlcOpenObject>();
        var warnings = new List<string>();
        void Add(string kind, XElement element)
        {
            var name = (string?)element.Attribute("name") ?? "";
            var data = element.Element(ns + "addData")?.Elements(ns + "data").ToList() ?? [];
            var objectId = data.FirstOrDefault(d => ((string?)d.Attribute("name"))?.EndsWith("/objectid", StringComparison.Ordinal) == true)?.Value.Trim();
            var children = new List<string>();
            children.AddRange(element.Elements(ns + "actions").Elements(ns + "action").Select(a => $"Action {(string?)a.Attribute("name")}"));
            children.AddRange(element.Elements(ns + "transitions").Elements(ns + "transition").Select(t => $"Transition {(string?)t.Attribute("name")}"));
            foreach (var d in data)
                children.AddRange(d.Elements().Where(c => c.Name.LocalName is "Method" or "Property").Select(c => $"{c.Name.LocalName} {(string?)c.Attribute("name")}"));
            var plain = data.Any(d => ((string?)d.Attribute("name"))?.EndsWith("/interfaceasplaintext", StringComparison.Ordinal) == true);
            var folder = objectId is not null && folders.TryGetValue(objectId, out var f) ? f : null;
            objects.Add(new PlcOpenObject(kind, name, LanguageOf(element.Element(ns + "body")), folder, children, plain));
            if (folder is null && folders.Count > 0)
                warnings.Add($"{kind} '{name}': the file records no folder for it; it lands in the PLC project root.");
            if (!plain && kind != "globalVars")
                warnings.Add($"{kind} '{name}': the declaration is only stored as PLCopen variables; its comments, pragmas and layout are not in the file.");
        }

        foreach (var pou in root.Descendants(ns + "pou"))
            Add((string?)pou.Attribute("pouType") ?? "pou", pou);
        foreach (var dataType in root.Descendants(ns + "dataType"))
            Add("dataType", dataType);
        foreach (var globals in root.Descendants().Where(e => e.Name.LocalName == "globalVars" && e.Attribute("name") is not null &&
                                                              e.Ancestors(ns + "addData").Any()))
            Add("globalVars", globals);
        if (objects.Count == 0)
            warnings.Add("The file holds no POU, data type or global variable list.");

        return new PlcOpenManifest(full, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)), objects, warnings);
    }

    private static string? LanguageOf(XElement? body)
    {
        var first = body?.Elements().FirstOrDefault();
        if (first is null)
            return null;
        // TwinCAT keeps CFC in an addData element of an empty body.
        if (first.Name.LocalName == "addData")
            return first.Descendants().FirstOrDefault(e => e.Name.LocalName is "CFC" or "SFC")?.Name.LocalName ?? "addData";
        return first.Name.LocalName;
    }
}

/// <summary>An object that already exists where native files would be imported.</summary>
/// <param name="Name">The object's name.</param>
/// <param name="Id">The object's GUID, when known.</param>
/// <param name="Where">Where it was found, for the message.</param>
/// <param name="SameFolder">True when the object is in the target folder itself: a name match is then certain to conflict.</param>
public sealed record KnownPlcObject(string Name, string? Id, string Where, bool SameFolder);

/// <summary>The pre-check of one native PLC object file.</summary>
/// <param name="Element">The object element (POU, GVL, DUT, Itf, Visu, ...).</param>
/// <param name="Members">Members with their own Id (methods, actions, properties, accessors, transitions) as "Kind Name".</param>
/// <param name="Problems">What stops the import.</param>
/// <param name="Warnings">What the caller should know.</param>
public sealed record NativeImportFile(string Path, string? Element, string? Name, string? Id, IReadOnlyList<string> Members,
    IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

/// <summary>The pre-check of a native import batch.</summary>
public sealed record NativeImportReport(IReadOnlyList<NativeImportFile> Files)
{
    public bool Passed => Files.All(f => f.Problems.Count == 0);

    /// <summary>All problems, one line per file; null when the batch passed.</summary>
    public string? Error => Passed ? null
        : string.Join(" | ", Files.Where(f => f.Problems.Count > 0).Select(f => $"{System.IO.Path.GetFileName(f.Path)}: {string.Join("; ", f.Problems)}"));
}

/// <summary>
/// Checks native PLC object files (.TcPOU, .TcGVL, ...) before CreateChild(58) imports them: strict UTF-8, well-formed
/// XML with a TcPlcObject root, the object element that fits the extension, a Name equal to the file name, an Id,
/// no Name or Id twice in the batch or among the objects already known, and FBD/LD and CFC bodies that pass the
/// format rules.
/// </summary>
public static class NativeImportCheck
{
    /// <summary>The object element each native extension holds.</summary>
    public static readonly IReadOnlyDictionary<string, string> ElementByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".TcPOU"] = "POU", [".TcGVL"] = "GVL", [".TcDUT"] = "DUT", [".TcIO"] = "Itf", [".TcVIS"] = "Visu",
        [".TcVMO"] = "VisuManager", [".TcIPO"] = "ImagePool", [".TcGTLO"] = "GlobalTextList", [".TcTLO"] = "TextList",
    };

    private static readonly string[] MemberElements = ["Method", "Action", "Property", "Get", "Set", "Transition"];

    /// <param name="paths">The files to import.</param>
    /// <param name="existing">Objects known to exist already (the target folder, the file index of the solution).</param>
    /// <param name="allowGraphicalRuleViolations">Report broken FBD/LD/CFC rules as warnings instead of problems.</param>
    public static NativeImportReport Check(IReadOnlyList<string> paths, IReadOnlyCollection<KnownPlcObject> existing, bool allowGraphicalRuleViolations = false)
    {
        if (paths.Count == 0)
            throw new ArgumentException("Specify at least one PLC source file.");
        var files = paths.Select(p => CheckFile(p, allowGraphicalRuleViolations)).ToList();

        // Duplicates inside the batch: object names, and every Id (objects and members share one GUID space).
        var names = files.Where(f => f.Name is not null).GroupBy(f => f.Name!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .ToDictionary(g => g.Key, g => g.Select(f => System.IO.Path.GetFileName(f.Path)).ToList(), StringComparer.OrdinalIgnoreCase);
        var ids = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            foreach (var (id, owner) in AllIds(file))
            {
                if (!ids.TryGetValue(id, out var owners))
                    ids[id] = owners = [];
                owners.Add($"{System.IO.Path.GetFileName(file.Path)} ({owner})");
            }
        }

        var result = new List<NativeImportFile>();
        foreach (var file in files)
        {
            var problems = file.Problems.ToList();
            var warnings = file.Warnings.ToList();
            if (file.Name is not null && names.TryGetValue(file.Name, out var sameName))
                problems.Add($"the name '{file.Name}' is used by {sameName.Count} files in this batch ({string.Join(", ", sameName)})");
            foreach (var (id, owner) in AllIds(file))
            {
                var self = $"{System.IO.Path.GetFileName(file.Path)} ({owner})";
                var others = ids[id].ToList();
                others.Remove(self);
                if (others.Count > 0)
                    problems.Add($"the Id {id} of {owner} is also used by {string.Join(", ", others)} in this batch");
                foreach (var known in existing.Where(k => k.Id is not null && Normalize(k.Id) == id))
                    problems.Add($"the Id {id} of {owner} is already used by '{known.Name}' ({known.Where})");
            }
            if (file.Name is not null)
            {
                foreach (var known in existing.Where(k => string.Equals(k.Name, file.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (known.SameFolder)
                        problems.Add($"an object named '{known.Name}' exists already in the target folder ({known.Where})");
                    else if (known.Id is null || Normalize(known.Id) != (file.Id is null ? null : Normalize(file.Id)))
                        warnings.Add($"an object named '{known.Name}' exists already at {known.Where}; TwinCAT may refuse or rename the import if it is in the same PLC project");
                }
            }
            result.Add(file with { Problems = problems.Distinct().ToList(), Warnings = warnings });
        }
        return new NativeImportReport(result);
    }

    private static IEnumerable<(string Id, string Owner)> AllIds(NativeImportFile file)
    {
        if (file.Id is not null)
            yield return (Normalize(file.Id), $"{file.Element} {file.Name}");
        foreach (var member in file.Members)
        {
            var at = member.LastIndexOf(" Id=", StringComparison.Ordinal);
            if (at > 0)
                yield return (Normalize(member[(at + 4)..]), member[..at]);
        }
    }

    private static string Normalize(string id) => id.Trim().Trim('{', '}').ToLowerInvariant();

    private static NativeImportFile CheckFile(string path, bool allowGraphicalRuleViolations)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        string full;
        try
        {
            full = ToolFilePaths.RequireAbsolute(path, "filePaths");
        }
        catch (ArgumentException ex)
        {
            return new NativeImportFile(path, null, null, null, [], [ex.Message], []);
        }
        NativeImportFile Fail(string problem) => new(full, null, null, null, [], [problem], []);

        var extension = System.IO.Path.GetExtension(full);
        if (!ElementByExtension.TryGetValue(extension, out var expectedElement))
            return Fail($"'{extension}' is not a TwinCAT PLC object file; import takes {string.Join(", ", ElementByExtension.Keys)}");
        if (!File.Exists(full))
            return Fail("the file was not found");
        if (new FileInfo(full).Length > ToolFilePaths.MaxInputBytes)
            return Fail($"the file is larger than {ToolFilePaths.MaxInputBytes} bytes");

        XDocument document;
        try
        {
            document = PlcFileText.ParseStrict(File.ReadAllBytes(full), full, utf8Only: true);
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }

        if (document.Root?.Name.LocalName != "TcPlcObject")
            return Fail($"the root element is <{document.Root?.Name.LocalName}>, not <TcPlcObject>");
        var element = document.Root.Elements().FirstOrDefault();
        if (element is null)
            return Fail("the file has no object element under <TcPlcObject>");
        if (element.Name.LocalName != expectedElement)
            problems.Add($"the object element is <{element.Name.LocalName}>, but a {extension} file holds <{expectedElement}>");

        var name = (string?)element.Attribute("Name");
        var fileName = System.IO.Path.GetFileNameWithoutExtension(full);
        if (string.IsNullOrEmpty(name))
            problems.Add("the object element has no Name");
        else if (!string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            problems.Add($"the object Name '{name}' differs from the file name '{fileName}'");
        else if (!string.Equals(name, fileName, StringComparison.Ordinal))
            warnings.Add($"the object Name '{name}' differs from the file name '{fileName}' in letter case");

        var id = (string?)element.Attribute("Id");
        if (string.IsNullOrWhiteSpace(id))
            problems.Add("the object element has no Id");
        else if (!Guid.TryParse(id.Trim().Trim('{', '}'), out _))
            problems.Add($"the object Id '{id}' is not a GUID");

        var members = new List<string>();
        foreach (var member in element.Descendants().Where(e => MemberElements.Contains(e.Name.LocalName)))
        {
            var label = $"{member.Name.LocalName} {(string?)member.Attribute("Name") ?? (string?)member.Parent?.Attribute("Name")}";
            if ((string?)member.Attribute("Id") is { Length: > 0 } memberId)
                members.Add($"{label} Id={memberId}");
        }

        // Graphical bodies: the format rules the write tools enforce; a body that breaks one is refused here as well.
        foreach (var body in element.Descendants("Implementation").SelectMany(i => i.Elements()).Where(e => e.Name.LocalName is "NWL" or "CFC" or "SFC"))
        {
            var owner = body.Parent?.Parent is { } o && o != element ? $"{o.Name.LocalName} {(string?)o.Attribute("Name")}" : $"{element.Name.LocalName} {name}";
            if (body.Name.LocalName == "SFC")
            {
                warnings.Add($"{owner}: the SFC body is imported as it is; no rules exist for SFC yet");
                continue;
            }
            IReadOnlyList<GraphicalViolation> violations;
            try
            {
                var text = GraphicalXml.Serialize(body);
                violations = body.Name.LocalName == "NWL" ? NwlValidator.Validate(text) : CfcValidator.Validate(text);
            }
            catch (Exception ex) when (ex is XmlException or FormatException or InvalidOperationException)
            {
                problems.Add($"{owner}: the {body.Name.LocalName} body cannot be read ({ex.Message})");
                continue;
            }
            var enforced = violations.Where(v => v.Action == GraphicalRuleAction.Enforce).ToList();
            if (enforced.Count == 0)
                continue;
            var text1 = $"{owner}: the {body.Name.LocalName} body breaks {enforced.Count} rule(s): {string.Join(" | ", enforced.Take(5).Select(v => v.Text))}" +
                        (enforced.Count > 5 ? $" (+{enforced.Count - 5} more)" : "");
            if (allowGraphicalRuleViolations)
                warnings.Add("Accepted as requested (allowGraphicalRuleViolations): " + text1);
            else
                problems.Add(text1);
        }

        return new NativeImportFile(full, element.Name.LocalName, name, id, members, problems, warnings);
    }
}

/// <summary>Decoding of PLC files from bytes, strictly: a wrong encoding is an error, not replacement characters.</summary>
internal static class PlcFileText
{
    /// <param name="utf8Only">Refuse UTF-16 as well (native PLC object files are always UTF-8).</param>
    public static XDocument ParseStrict(byte[] bytes, string path, bool utf8Only = false)
    {
        string text;
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            if (utf8Only)
                throw new ArgumentException($"'{path}' is UTF-16; TwinCAT PLC object files are UTF-8");
            text = (bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            try
            {
                text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, start, bytes.Length - start);
            }
            catch (DecoderFallbackException)
            {
                throw new ArgumentException($"'{path}' is not valid UTF-8 (it looks like an ANSI/Windows-1252 file); non-ASCII characters would be damaged");
            }
        }
        if (text.Contains('\0'))
            throw new ArgumentException($"'{path}' contains NUL characters (UTF-16 without a byte order mark?)");

        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), settings);
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            throw new ArgumentException($"'{path}' is not well-formed XML ({ex.Message})");
        }
    }
}
