using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>One object in a PLCopen file.</summary>
/// <param name="Kind">The POU type (program, functionBlock, function), dataType, globalVars, or "other" for an object
/// the project structure lists without a PLCopen element the server knows (an interface, a visualisation ...).</param>
/// <param name="Language">The body language of a POU (ST, FBD, LD, SFC, CFC, IL), when the file has a body.</param>
/// <param name="Folder">The folder the object lands in (caret path from the project structure); null when the file records none.</param>
/// <param name="Children">Actions, methods, properties and transitions as "Kind Name".</param>
/// <param name="DeclarationAsPlainText">Whether the file holds the declaration as text; without it comments and pragmas of the declaration are not in the file.</param>
/// <param name="ObjectId">The GUID the file records for the object (TwinCAT's objectid data), when it has one.</param>
/// <param name="Sha256">Hash of the object's element as written in the file.</param>
/// <param name="ChildrenWithoutPlainText">Methods and properties whose declaration is not in the file as text.</param>
/// <param name="StBodies">The ST bodies the file holds, by part path below the object ("" for the object, "ActA", "Value^Get").
/// An import must give back exactly these texts; graphical bodies are converted by the import and cannot be compared.</param>
/// <param name="LdBoxFedNegations">Negations on a box input fed by another box or a parallel branch, and on box
/// outputs, in the LD bodies of the object ("AND In1"). TwinCAT 3.1.4024 imports a box-fed one as NWL without the
/// negation (docs/GRAPHICAL_PROBES.md, section 14.1). See <see cref="TwinCatMcp.Source.LdBoxFedNegations.InPlcOpenLd"/>.</param>
public sealed record PlcOpenObject(string Kind, string Name, string? Language, string? Folder, IReadOnlyList<string> Children, bool DeclarationAsPlainText,
    string? ObjectId = null, string? Sha256 = null, IReadOnlyList<string>? ChildrenWithoutPlainText = null,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? StBodies = null, IReadOnlyList<string>? LdBoxFedNegations = null)
{
    /// <summary>The path relative to the PLC project node where the object is expected to land.</summary>
    public string LandingPath => Folder is { Length: > 0 } f ? f + "^" + Name : Name;

    /// <summary>A POU (program, function block, function): the only kind with children and a body.</summary>
    public bool IsPou => Kind is "program" or "functionBlock" or "function";

    /// <summary>The object and its children whose declaration the file holds only as PLCopen variables.</summary>
    public IEnumerable<string> WithoutPlainText()
    {
        if (!DeclarationAsPlainText && Kind is not "globalVars" and not "other")
            yield return Name;
        foreach (var child in ChildrenWithoutPlainText ?? [])
            yield return $"{Name}.{child}";
    }
}

/// <summary>What a PLCopen XML file holds, read without the IDE.</summary>
/// <param name="Folders">Every folder of the project structure, as caret paths.</param>
/// <param name="Libraries">Library references the file carries (a whole-project export holds them).</param>
public sealed record PlcOpenManifest(string Path, long Bytes, string Sha256, IReadOnlyList<PlcOpenObject> Objects, IReadOnlyList<string> Warnings,
    IReadOnlyList<string>? Folders = null, IReadOnlyList<string>? Libraries = null)
{
    private static readonly string[] Namespaces = ["http://www.plcopen.org/xml/tc6_0200", "http://www.plcopen.org/xml/tc6_0201"];

    /// <summary>Whether a file records where its objects go (TwinCAT's project structure data).</summary>
    public bool HasProjectStructure => Folders is not null;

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
        return Read(PlcFileText.ParseStrict(bytes, full), full, bytes);
    }

    private static PlcOpenManifest Read(XDocument document, string full, byte[] bytes)
    {
        var root = document.Root ?? throw new ArgumentException($"'{full}' has no root element.");
        if (root.Name.LocalName != "project" || !Namespaces.Contains(root.Name.NamespaceName))
            throw new ArgumentException($"'{full}' is not a PLCopen XML file: its root is <{root.Name.LocalName}> in namespace '{root.Name.NamespaceName}', " +
                                        "expected <project> in the PLCopen TC6 namespace.");
        XNamespace ns = root.Name.NamespaceName;

        // ObjectId -> folder path, from the project structure TwinCAT writes. Objects directly in a folder (or at the
        // top) are the file's objects; Objects nested in an Object are its children.
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var folderPaths = new List<string>();
        var structureObjects = new List<(string Name, string? Id, string Folder, List<string> Children)>();
        var structures = root.Descendants().Where(e => e.Name.LocalName == "ProjectStructure").ToList();
        foreach (var structure in structures)
            Walk(structure, []);

        void Walk(XElement element, List<string> path)
        {
            foreach (var child in element.Elements())
            {
                if (child.Name.LocalName == "Folder")
                {
                    List<string> inner = [.. path, (string?)child.Attribute("Name") ?? ""];
                    folderPaths.Add(string.Join('^', inner));
                    Walk(child, inner);
                }
                else if (child.Name.LocalName == "Object")
                {
                    var id = (string?)child.Attribute("ObjectId");
                    if (id is not null)
                        folders.TryAdd(id, string.Join('^', path));
                    var nested = child.Elements().Where(e => e.Name.LocalName == "Object").Select(e => (string?)e.Attribute("Name") ?? "").ToList();
                    structureObjects.Add(((string?)child.Attribute("Name") ?? "", id, string.Join('^', path), nested));
                    WalkChildren(child);
                }
            }
        }

        void WalkChildren(XElement owner)
        {
            // Children of an object carry ObjectIds too; they land with their owner.
            foreach (var nested in owner.Descendants().Where(e => e.Name.LocalName == "Object"))
                if ((string?)nested.Attribute("ObjectId") is { } nestedId)
                    folders.TryAdd(nestedId, "\u0001child");
        }

        var objects = new List<PlcOpenObject>();
        var warnings = new List<string>();
        void Add(string kind, XElement element)
        {
            var name = (string?)element.Attribute("name") ?? "";
            var data = element.Element(ns + "addData")?.Elements(ns + "data").ToList() ?? [];
            var objectId = data.FirstOrDefault(d => ((string?)d.Attribute("name"))?.EndsWith("/objectid", StringComparison.Ordinal) == true)?.Value.Trim();
            var children = new List<string>();
            var withoutText = new List<string>();
            var stBodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void St(string key, XElement owner)
            {
                if (StText(owner) is { } text)
                    stBodies[key] = text;
            }
            St("", element);
            foreach (var action in element.Elements(ns + "actions").Elements(ns + "action"))
            {
                children.Add($"Action {(string?)action.Attribute("name")}");
                St((string?)action.Attribute("name") ?? "", action);
            }
            foreach (var transition in element.Elements(ns + "transitions").Elements(ns + "transition"))
            {
                children.Add($"Transition {(string?)transition.Attribute("name")}");
                St((string?)transition.Attribute("name") ?? "", transition);
            }
            foreach (var d in data)
            {
                foreach (var member in d.Elements().Where(c => c.Name.LocalName is "Method" or "Property"))
                {
                    var memberName = (string?)member.Attribute("name") ?? "";
                    children.Add($"{member.Name.LocalName} {memberName}");
                    if (!member.Elements().Any(e => e.Name.LocalName == "InterfaceAsPlainText"))
                        withoutText.Add(memberName);
                    St(memberName, member);
                    foreach (var accessor in member.Elements().Where(e => e.Name.LocalName is "GetAccessor" or "SetAccessor"))
                        St($"{memberName}^{(accessor.Name.LocalName == "GetAccessor" ? "Get" : "Set")}", accessor);
                }
            }
            var plain = data.Any(d => ((string?)d.Attribute("name"))?.EndsWith("/interfaceasplaintext", StringComparison.Ordinal) == true);
            var folder = objectId is not null && folders.TryGetValue(objectId, out var f) && f != "\u0001child" ? f : null;
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting))));
            IReadOnlyList<string> negations = kind is "program" or "functionBlock" or "function" ? LdBoxFedNegations.InPlcOpenElement(element) : [];
            objects.Add(new PlcOpenObject(kind, name, LanguageOf(element.Element(ns + "body")), folder, children, plain, objectId, hash,
                withoutText.Count > 0 ? withoutText : null, stBodies.Count > 0 ? stBodies : null, negations.Count > 0 ? negations : null));
            if (folder is null && folders.Count > 0)
                warnings.Add($"{kind} '{name}': the file records no folder for it; it lands in the PLC project root.");
            if (!plain && kind != "globalVars")
                warnings.Add($"{kind} '{name}': the declaration is only stored as PLCopen variables; its comments, pragmas and layout are not in the file.");
            if (withoutText.Count > 0)
                warnings.Add($"{kind} '{name}': the declarations of {string.Join(", ", withoutText)} are only stored as PLCopen variables; access modifiers and comments are not in the file.");
        }

        foreach (var pou in root.Descendants(ns + "pou"))
            Add((string?)pou.Attribute("pouType") ?? "pou", pou);
        foreach (var dataType in root.Descendants(ns + "dataType"))
            Add("dataType", dataType);
        foreach (var globals in root.Descendants().Where(e => e.Name.LocalName == "globalVars" && e.Attribute("name") is not null &&
                                                              e.Ancestors(ns + "addData").Any()))
            Add("globalVars", globals);

        // Objects the project structure lists without an element the server reads (interfaces, visualisations, ...):
        // they are imported as well, so they take part in the conflict check.
        foreach (var listed in structureObjects)
        {
            var known = objects.Any(o => (listed.Id is not null && string.Equals(o.ObjectId, listed.Id, StringComparison.OrdinalIgnoreCase)) ||
                                         string.Equals(o.Name, listed.Name, StringComparison.OrdinalIgnoreCase));
            if (known || listed.Name.Length == 0)
                continue;
            objects.Add(new PlcOpenObject("other", listed.Name, null, listed.Folder, listed.Children.Select(c => $"Object {c}").ToList(), true, listed.Id));
            warnings.Add($"'{listed.Name}' is listed in the project structure, but the server does not read its kind; it is checked for name conflicts only.");
        }

        var libraries = new List<string>();
        foreach (var data in root.Elements(ns + "addData").Elements(ns + "data")
                     .Where(d => ((string?)d.Attribute("name"))?.EndsWith("/libraries", StringComparison.OrdinalIgnoreCase) == true))
        {
            foreach (var library in data.Descendants().Where(e => e.Name.LocalName is "Library" or "library" or "Placeholder" or "PlaceholderReference"))
            {
                var name = (string?)library.Attribute("Name") ?? (string?)library.Attribute("name") ?? (string?)library.Attribute("Placeholder");
                if (!string.IsNullOrWhiteSpace(name))
                    libraries.Add(name.Trim());
            }
        }
        if (libraries.Count > 0)
            warnings.Add($"The file carries library references: {string.Join(", ", libraries.Distinct())}.");
        if (objects.Count == 0)
            warnings.Add("The file holds no POU, data type or global variable list.");

        return new PlcOpenManifest(full, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)), objects, warnings,
            structures.Count > 0 ? folderPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : null,
            libraries.Count > 0 ? libraries.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : null);
    }

    /// <summary>
    /// The ST text of an element's body (the text of its xhtml element; the indentation around it is layout), or null
    /// when its body is not ST.
    /// </summary>
    private static string? StText(XElement owner)
    {
        var body = owner.Elements().FirstOrDefault(e => e.Name.LocalName == "body");
        var st = body?.Elements().FirstOrDefault(e => e.Name.LocalName == "ST");
        // The empty ST element before a CFC or SFC in addData is not an ST body.
        if (st is null || LanguageOf(body) != "ST")
            return null;
        return st.Elements().FirstOrDefault(e => e.Name.LocalName == "xhtml")?.Value ?? st.Value;
    }

    private static string? LanguageOf(XElement? body)
    {
        var first = body?.Elements().FirstOrDefault();
        if (first is null)
            return null;
        // TwinCAT keeps CFC in an addData element of the body. XAE's own export puts an empty ST element before it,
        // so a CFC or SFC in addData decides the language, wherever it is.
        var vendor = body!.Elements().Where(e => e.Name.LocalName == "addData")
            .SelectMany(a => a.Descendants()).FirstOrDefault(e => e.Name.LocalName is "CFC" or "SFC");
        if (vendor is not null)
            return vendor.Name.LocalName;
        if (first.Name.LocalName == "addData")
            return first.Descendants().FirstOrDefault(e => e.Name.LocalName is "CFC" or "SFC")?.Name.LocalName ?? "addData";
        return first.Name.LocalName;
    }

    /// <summary>
    /// Writes a staged copy of a PLCopen file whose project structure puts every object under
    /// <paramref name="targetFolder"/> (a caret path relative to the PLC project, "POUs^Imported"). The original file
    /// is not changed. Refused when the file records no project structure: then nothing says where objects go.
    /// </summary>
    /// <returns>The path of the staged copy in <paramref name="stageDirectory"/>.</returns>
    public static string StageWithTargetFolder(string sourcePath, string targetFolder, string stageDirectory)
    {
        var segments = TargetFolderSegments(targetFolder);
        var full = ToolFilePaths.RequireAbsolute(sourcePath, "exportFilePath");
        var bytes = File.ReadAllBytes(full);
        var document = PlcFileText.ParseStrict(bytes, full);
        var structure = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProjectStructure")
                        ?? throw new ArgumentException("targetFolder: the file records no project structure, so the folder of its objects cannot be changed. " +
                                                       "Import it without targetFolder and move the objects in XAE.");
        if (document.Descendants().Count(e => e.Name.LocalName == "ProjectStructure") > 1)
            throw new ArgumentException("targetFolder: the file has more than one project structure; it is not changed.");
        var content = structure.Nodes().ToList();
        foreach (var node in content)
            node.Remove();
        var outer = structure;
        foreach (var segment in segments)
        {
            var folder = new XElement(structure.Name.Namespace + "Folder", new XAttribute("Name", segment));
            outer.Add(folder);
            outer = folder;
        }
        outer.Add(content);

        Directory.CreateDirectory(stageDirectory);
        var target = System.IO.Path.Combine(stageDirectory, System.IO.Path.GetFileName(full));
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(true), Indent = false };
        using (var writer = XmlWriter.Create(target, settings))
            document.Save(writer);
        return target;
    }

    /// <summary>The segments of a target folder path; refused when one is empty or holds a selection or path separator.</summary>
    public static IReadOnlyList<string> TargetFolderSegments(string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(targetFolder))
            throw new ArgumentException("targetFolder: give a folder path relative to the PLC project, e.g. 'POUs^Imported'.");
        var segments = targetFolder.Trim().Trim('^').Split('^');
        foreach (var segment in segments)
        {
            if (segment.Trim().Length == 0 || segment.IndexOfAny(['.', ';', '/', '\\']) >= 0)
                throw new ArgumentException($"targetFolder: the segment '{segment}' is empty or holds '.', ';', '/' or '\\'. Separate folders with '^'.");
        }
        return segments.Select(s => s.Trim()).ToList();
    }
}
