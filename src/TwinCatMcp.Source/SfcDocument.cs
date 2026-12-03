using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// The SFC attributes XAE writes (AttributeId GUIDs), from the bodies XAE stored on 3.1.4024.78 and 3.1.4026.27
/// (docs/GRAPHICAL_PROBES.md, section 10). Every attribute value is a string in double quotes.
/// </summary>
public static class SfcAttributeIds
{
    public const string Name = "38391c6d-6d4a-42f8-8ee7-9f45e5adafa8";
    public const string Comment = "7d894980-aeea-405c-a0f6-e2b26429c58f";
    public const string Exclude = "01580b27-6378-448b-8ecb-0e4b795b58d6";
    public const string Symbol = "bc882c11-1e91-4dd8-a6b8-2075724ed18b";
    public const string InitStep = "6844a48e-46c2-4cc8-a185-a478f3b99cc0";
    public const string Duplication = "62e1754b-7629-4e63-9cec-10ae0c536f1f";
    public const string MinTime = "cacf1a68-236e-47c2-b7b1-1cf9199718cb";
    public const string MaxTime = "b693554c-1b01-4a8d-afde-9e3a46f7465d";
    public const string MainAction = "700a583f-b4d4-43e4-8c14-629c7cd3bec8";
    public const string EntryAction = "a6b08bd8-b696-47e3-9cbf-7408b61c9ff8";
    public const string ExitAction = "a2621e18-7de3-4ea6-ae6d-89e9e0b7befd";
    public const string Monitoring = "8294df19-5962-4dee-a874-1051dabb0e3e";
    public const string Parallel = "23bdaa98-72ec-41f7-817b-9dede5697086";
    public const string Qualifier = "e174fc0d-80b0-4a9e-a530-ca239c249a50";

    /// <summary>The enum template of Symbol: 0 Unspecified, 1 None, 2 Read, 3 Write, 4 ReadWrite.</summary>
    public const string SymbolTemplate = "79a4fdd5-c859-4de4-aa8d-c03372c880c2";

    /// <summary>The enum template of Monitoring: 0 None, 1 Variable, 2 Call.</summary>
    public const string MonitoringTemplate = "6ecff51c-9b8f-4338-aab0-67c2b31b07e9";

    /// <summary>The identifier XAE gives each attribute in the body's attribute dictionary.</summary>
    public static readonly IReadOnlyDictionary<string, string> Identifiers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [Name] = "Name", [Comment] = "Comment", [Exclude] = "Exclude", [Symbol] = "Symbol", [InitStep] = "InitStep",
        [Duplication] = "Duplication", [MinTime] = "MinTime", [MaxTime] = "MaxTime", [MainAction] = "MainAction",
        [EntryAction] = "EntryAction", [ExitAction] = "ExitAction", [Monitoring] = "Monitoring", [Parallel] = "Parallel",
        [Qualifier] = "Qualifier",
    };

    public static readonly IReadOnlyList<string> SymbolValues = ["Unspecified", "None", "Read", "Write", "ReadWrite"];
    public static readonly IReadOnlyList<string> MonitoringValues = ["None", "Variable", "Call"];

    /// <summary>The GUID without braces, lower case.</summary>
    public static string Normalize(string? guid) => (guid ?? "").Trim().Trim('{', '}').ToLowerInvariant();
}

/// <summary>The kinds of SFC elements.</summary>
public enum SfcKind
{
    Step,
    Transition,
    Jump,
    Branch,
    Segment,
    ActionAssociation,
    /// <summary>An SFC element type the server does not know; its content is passed through.</summary>
    Unknown,
}

/// <summary>One attribute of an SFC element: AttributeId, a typed value object and its own Id.</summary>
public sealed class SfcAttribute
{
    internal SfcAttribute(XElement element)
    {
        Element = element;
        AttributeIdElement = Field(element, "AttributeId") is { Name.LocalName: "v" } a ? a : null;
        Guid = SfcAttributeIds.Normalize(AttributeIdElement is null ? null : ValueOf(AttributeIdElement));
        ValueObject = Field(element, "Value") is { Name.LocalName: "o" } o ? o : null;
        ValueType = ValueObject is null ? null : (string?)ValueObject.Attribute("t");
        ValueElement = Field(ValueObject, "Value") is { Name.LocalName: "v" } v ? v : null;
    }

    /// <summary>The attribute object (an item of the element's Attributes list).</summary>
    public XElement Element { get; }

    public XElement? AttributeIdElement { get; }

    /// <summary>The AttributeId without braces, lower case.</summary>
    public string Guid { get; }

    /// <summary>The identifier of a known attribute (Name, InitStep, ...); null for one the server does not know.</summary>
    public string? Identifier => SfcAttributeIds.Identifiers.TryGetValue(Guid, out var name) ? name : null;

    public XElement? ValueObject { get; }

    /// <summary>StringValue, BoolValue, EnumValue or another value type.</summary>
    public string? ValueType { get; }

    public XElement? ValueElement { get; }

    /// <summary>The value as stored, quotes included.</summary>
    public string? RawValue => ValueElement is null ? null : ValueOf(ValueElement);

    /// <summary>The value without its outer quotes.</summary>
    public string? Value => RawValue is null ? null : Unquote(RawValue);

    /// <summary>Stores a value in the lexical form XAE writes: a string in double quotes.</summary>
    public void Set(string value)
    {
        if (ValueElement is null)
            throw new InvalidOperationException($"The attribute {Identifier ?? Guid} has no value field.");
        ValueElement.Value = SfcDocument.Quote(value);
    }
}

/// <summary>A body stored inside an SFC element (an embedded action or transition), or the field that would hold it.</summary>
/// <param name="Field">The field: EmbeddedEntryAction, EmbeddedMainAction, EmbeddedExitAction, EmbeddedTransition, their Properties lists, VariableName.</param>
/// <param name="Element">The stored field.</param>
public sealed record SfcEmbedded(string Field, XElement Element);

/// <summary>An element of an SFC chart; a view over the stored archive object.</summary>
public class SfcNode
{
    private readonly List<SfcAttribute> _attributes;

    internal SfcNode(XElement element, SfcKind kind, SfcNode? parent)
    {
        Element = element;
        Kind = kind;
        Parent = parent;
        Type = TypeOf(element) ?? element.Name.LocalName;
        _attributes = Field(element, "Attributes") is { Name.LocalName: "l2" } list
            ? list.Elements("o").Select(a => new SfcAttribute(a)).ToList()
            : [];
    }

    public XElement Element { get; }

    public SfcKind Kind { get; }

    /// <summary>The archive type (SFCStep, SFCTransition, ...).</summary>
    public string Type { get; }

    /// <summary>The segment or element that holds this one; null for the chart's root segment.</summary>
    public SfcNode? Parent { get; }

    public IReadOnlyList<SfcAttribute> Attributes => _attributes;

    /// <summary>The stored Id ("12L"), or null.</summary>
    public string? Id => FieldValue(Element, "Id");

    public long? IdNumber => Id is { } id && TryParseId(id, out var n) ? n : null;

    public string? IdParent => FieldValue(Element, "IdParent");

    public SfcAttribute? Attribute(string guid) => _attributes.FirstOrDefault(a => a.Guid == SfcAttributeIds.Normalize(guid));

    public string? AttributeValue(string guid) => Attribute(guid)?.Value;

    /// <summary>The Name attribute: a step's name, a transition's condition, a jump's target, an association's action.</summary>
    public string Name => AttributeValue(SfcAttributeIds.Name) ?? "";

    public string Comment => AttributeValue(SfcAttributeIds.Comment) ?? "";

    public bool Excluded => string.Equals(AttributeValue(SfcAttributeIds.Exclude), "TRUE", StringComparison.OrdinalIgnoreCase);

    /// <summary>The segment the element is an item of, or null (the root segment, an association, a branch's segment).</summary>
    public SfcSegment? Segment => Parent as SfcSegment;

    /// <summary>The position in <see cref="Segment"/>.</summary>
    public int Index => Segment?.Elements.ToList().IndexOf(this) ?? -1;

    /// <summary>Segments below this element: a branch's branches, or those of an element the server does not know.</summary>
    public virtual IReadOnlyList<SfcSegment> Segments => [];

    /// <summary>For people: "step Init", "transition bA", "jump to Init", "alternative branch 22L".</summary>
    public virtual string Describe() => $"{Type} {Id}".Trim();

    public override string ToString() => Describe();
}

public sealed class SfcStep : SfcNode
{
    internal SfcStep(XElement element, SfcNode? parent) : base(element, SfcKind.Step, parent)
    {
        Actions = SfcDocument.InnerList(element) is { } list
            ? list.Elements("o").Select(a => SfcDocument.Build(a, this)).ToList()
            : [];
    }

    public bool IsInitial => string.Equals(AttributeValue(SfcAttributeIds.InitStep), "TRUE", StringComparison.OrdinalIgnoreCase);

    /// <summary>The action associations (IEC actions with a qualifier), and anything else stored in the step's element list.</summary>
    public IReadOnlyList<SfcNode> Actions { get; }

    public IEnumerable<SfcActionAssociation> Associations => Actions.OfType<SfcActionAssociation>();

    public IReadOnlyList<SfcEmbedded> Embedded => SfcDocument.EmbeddedOf(Element,
        ["EmbeddedEntryAction", "EmbeddedMainAction", "EmbeddedExitAction", "EmbeddedEntryActionProperties", "EmbeddedMainActionProperties", "EmbeddedExitActionProperties"]);

    public override string Describe() => $"step {Name}";
}

public sealed class SfcTransition : SfcNode
{
    internal SfcTransition(XElement element, SfcNode? parent) : base(element, SfcKind.Transition, parent) { }

    /// <summary>The condition: an ST expression, or the name of a transition object of the POU.</summary>
    public string Condition => Name;

    public IReadOnlyList<SfcEmbedded> Embedded => SfcDocument.EmbeddedOf(Element, ["VariableName", "EmbeddedTransition", "EmbeddedTransitionProperties"]);

    public override string Describe() => $"transition {(Condition.Length > 40 ? Condition[..40] + "..." : Condition)}{(Id is null ? "" : " (" + Id + ")")}";
}

public sealed class SfcJump : SfcNode
{
    internal SfcJump(XElement element, SfcNode? parent) : base(element, SfcKind.Jump, parent) { }

    public string Target => Name;

    public override string Describe() => $"jump to {Target}";
}

public sealed class SfcBranch : SfcNode
{
    private readonly List<SfcSegment> _segments;

    internal SfcBranch(XElement element, SfcNode? parent) : base(element, SfcKind.Branch, parent)
        => _segments = SfcDocument.ChildSegments(element).Select(s => (SfcSegment)SfcDocument.Build(s, this)).ToList();

    /// <summary>The Parallel attribute, or a Parallel field where a body stores one.</summary>
    public string? ParallelValue => AttributeValue(SfcAttributeIds.Parallel) ?? (FieldValue(Element, "Parallel") is { } v ? Unquote(v) : null);

    public bool Parallel => string.Equals(ParallelValue, "TRUE", StringComparison.OrdinalIgnoreCase);

    public override IReadOnlyList<SfcSegment> Segments => _segments;

    public override string Describe() => $"{(Parallel ? "parallel" : "alternative")} branch{(Id is null ? "" : " " + Id)}";
}

public sealed class SfcSegment : SfcNode
{
    internal SfcSegment(XElement element, SfcNode? parent) : base(element, SfcKind.Segment, parent)
    {
        InnerList = SfcDocument.InnerList(element);
        Elements = InnerList is null ? [] : InnerList.Elements("o").Select(e => SfcDocument.Build(e, this)).ToList();
    }

    /// <summary>The list that holds the elements (ElementList/InnerList).</summary>
    public XElement? InnerList { get; }

    public IReadOnlyList<SfcNode> Elements { get; }

    /// <summary>The number of this branch in its branch (1-based); 0 for the root segment.</summary>
    public int Number => Parent?.Segments.ToList().IndexOf(this) + 1 ?? 0;

    public override string Describe() => Parent is null ? "the chart's root sequence" : $"branch {Number} of the {Parent.Describe()}";
}

public sealed class SfcActionAssociation : SfcNode
{
    internal SfcActionAssociation(XElement element, SfcNode? parent) : base(element, SfcKind.ActionAssociation, parent) { }

    public string Action => Name;

    /// <summary>The Qualifier attribute as stored (for example "N", or a qualifier and a time).</summary>
    public string QualifierText => AttributeValue(SfcAttributeIds.Qualifier) ?? "";

    public string Qualifier => SfcQualifier.Split(QualifierText).Qualifier;

    public string? Time => SfcQualifier.Split(QualifierText).Time;

    public override string Describe() => $"action {Action} ({QualifierText}) of {Parent?.Describe() ?? "?"}";
}

/// <summary>
/// IEC qualifiers of an action association. A qualifier with a time (L, D, SD, DS, SL) is stored as the qualifier,
/// a space and the time ("L T#5S"): the bodies XAE wrote have no separate time attribute, and the PLCopen export
/// has a duration field. This form is not yet confirmed against XAE.
/// </summary>
public static class SfcQualifier
{
    public static readonly IReadOnlyList<string> Plain = ["N", "R", "S", "P", "P0", "P1"];
    public static readonly IReadOnlyList<string> Timed = ["L", "D", "SD", "DS", "SL"];

    private static readonly Regex TimeForm = new(@"^((T|TIME|LT|LTIME)#[0-9A-Za-z_.]+|[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static (string Qualifier, string? Time) Split(string text)
    {
        var trimmed = text.Trim();
        var space = trimmed.IndexOfAny([' ', '\t']);
        return space < 0 ? (trimmed, null) : (trimmed[..space], trimmed[(space + 1)..].Trim());
    }

    /// <summary>Why the stored qualifier text is not valid; null when it is.</summary>
    public static string? Problem(string text)
    {
        var (qualifier, time) = Split(text);
        if (qualifier.Length == 0)
            return "the action association has no qualifier.";
        var upper = qualifier.ToUpperInvariant();
        if (Plain.Contains(upper))
            return time is null ? null : $"qualifier {qualifier} takes no time, but '{time}' is given.";
        if (Timed.Contains(upper))
            return time is null ? $"qualifier {qualifier} needs a time (for example {qualifier} T#5S)."
                : TimeForm.IsMatch(time) ? null : $"'{time}' is not a TIME literal or a variable.";
        return $"'{qualifier}' is not an IEC qualifier ({string.Join(", ", Plain.Concat(Timed))}).";
    }

    /// <summary>The text to store for a qualifier and an optional time.</summary>
    public static string Format(string qualifier, string? time)
    {
        var text = string.IsNullOrWhiteSpace(time) ? qualifier.Trim().ToUpperInvariant() : $"{qualifier.Trim().ToUpperInvariant()} {time.Trim()}";
        return Problem(text) is { } problem ? throw new ArgumentException(problem) : text;
    }
}

/// <summary>
/// A parsed SFC body (<c>&lt;SFC&gt;</c>): the root segment with its steps, transitions, branches, jumps and action
/// associations, read from the archive as XAE stores it (docs/GRAPHICAL_PROBES.md, section 10). The model is a view
/// over the XML: edits change the XML, <see cref="Refresh"/> reads it again, and <see cref="Serialize"/> writes the
/// stored forms (values in double quotes, Ids with an L suffix, list typing as XAE writes it).
///
/// Branches are found by a generic walk: every SFCSegment below an element that is not below another SFC element
/// is one of its branches, whether it sits in an ElementList (as XAE writes it) or in another list.
/// </summary>
public sealed class SfcDocument
{
    private long _nextId = -1;

    private SfcDocument(XElement root)
    {
        Root = root;
        Data = root.Element("XmlArchive")?.Element("Data")?.Element("o") ?? throw new FormatException("The SFC body has no XmlArchive/Data/o.");
        Refresh();
    }

    public XElement Root { get; }

    /// <summary>The archive's top object (SFCImplementationObject).</summary>
    public XElement Data { get; }

    /// <summary>The root segment; null when the body has none.</summary>
    public SfcSegment? Main { get; private set; }

    /// <summary>Parses an SFC body. Throws <see cref="GraphicalBodyException"/> for text that is not an SFC body.</summary>
    public static SfcDocument Parse(string body)
    {
        XElement root;
        try
        {
            root = GraphicalXml.Parse(body);
        }
        catch (XmlException ex)
        {
            throw new GraphicalBodyException(GraphicalBodyError.NotXml, $"The body is not well-formed XML ({ex.Message}).", ex);
        }
        if (root.Name.LocalName != "SFC")
            throw new GraphicalBodyException(GraphicalBodyError.WrongRoot, $"The root element is <{root.Name.LocalName}>; an SFC body has <SFC>.");
        return new SfcDocument(root);
    }

    /// <summary>Reads the model from a data object (XmlArchive/Data/o) without a document around it.</summary>
    internal static SfcSegment? ReadMain(XElement data)
        => Field(data, "Root") is { Name.LocalName: "o" } main ? (SfcSegment)Build(main, null) : null;

    /// <summary>Reads the model again after the XML changed.</summary>
    public void Refresh() => Main = ReadMain(Data);

    /// <summary>The body text: the parsed XML written back without changing a value.</summary>
    public string Serialize() => GraphicalXml.Serialize(Root);

    /// <summary>Every element depth first in stored order: segments, steps with their associations, transitions, branches, jumps.</summary>
    public IEnumerable<SfcNode> All() => Main is null ? [] : Walk(Main);

    public static IEnumerable<SfcNode> Walk(SfcNode node)
    {
        yield return node;
        var children = node switch
        {
            SfcSegment s => s.Elements,
            SfcStep step => step.Actions,
            _ => node.Segments,
        };
        foreach (var child in children)
        {
            foreach (var n in Walk(child))
                yield return n;
        }
    }

    public IEnumerable<SfcStep> Steps => All().OfType<SfcStep>();

    /// <summary>The step with this name (case-insensitive, as IEC names are); null when there is none.</summary>
    public SfcStep? FindStep(string name) => Steps.FirstOrDefault(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The element with this Id ("12", "12L").</summary>
    public SfcNode? FindById(string id)
    {
        var wanted = id.Trim().TrimEnd('L', 'l');
        return All().FirstOrDefault(n => n.Id is { } own && own.TrimEnd('L') == wanted);
    }

    // ---- structure helpers -------------------------------------------------------------------------------------

    /// <summary>Archive types that hold SFC elements without being one.</summary>
    private static readonly HashSet<string> Containers = new(StringComparer.Ordinal)
    {
        "SFCElementList", "SFCSegmentList", "SFCAttribute", "SFCImplementationObject", "SFCAttributeCategory", "SFCAttributeDescription",
    };

    /// <summary>Whether an archive object is an SFC element (step, transition, segment, ..., or an unknown SFC type).</summary>
    public static bool IsNode(XElement e)
        => e.Name.LocalName == "o" && TypeOf(e) is { } t && t.StartsWith("SFC", StringComparison.Ordinal) && !Containers.Contains(t);

    internal static SfcNode Build(XElement element, SfcNode? parent) => TypeOf(element) switch
    {
        "SFCStep" => new SfcStep(element, parent),
        "SFCTransition" => new SfcTransition(element, parent),
        "SFCJump" => new SfcJump(element, parent),
        "SFCBranch" => new SfcBranch(element, parent),
        "SFCSegment" => new SfcSegment(element, parent),
        "SFCActionAssociation" => new SfcActionAssociation(element, parent),
        _ => new SfcUnknown(element, parent),
    };

    /// <summary>The ElementList/InnerList of a segment, step or branch; null when it has none.</summary>
    internal static XElement? InnerList(XElement element)
        => Field(Field(element, "ElementList"), "InnerList") is { Name.LocalName: "l2" } list ? list : null;

    /// <summary>The segments that belong to <paramref name="element"/>: no other SFC element lies between them.</summary>
    internal static IEnumerable<XElement> ChildSegments(XElement element)
        => element.Descendants("o").Where(o => TypeOf(o) == "SFCSegment" &&
                                               o.Ancestors().TakeWhile(a => a != element).All(a => !IsNode(a)));

    internal static IReadOnlyList<SfcEmbedded> EmbeddedOf(XElement element, IEnumerable<string> fields)
    {
        var found = new List<SfcEmbedded>();
        foreach (var name in fields)
        {
            if (Field(element, name) is not { } field || field.Name.LocalName == "n")
                continue;
            // An empty list (the Properties lists) holds nothing.
            if (field.Name.LocalName is "l2" or "l" && !field.Elements().Any())
                continue;
            found.Add(new SfcEmbedded(name, field));
        }
        return found;
    }

    /// <summary>
    /// The kind a sequence sees at the start ('S' step, 'T' transition, 'J' jump) of an element: a parallel branch
    /// starts with steps, an alternative branch with transitions. '?' for an element the server does not know.
    /// </summary>
    public static char FirstKind(SfcNode node) => node switch
    {
        SfcStep => 'S',
        SfcTransition => 'T',
        SfcJump => 'J',
        SfcBranch b => b.Parallel ? 'S' : 'T',
        _ => '?',
    };

    /// <summary>The kind a sequence sees at the end of an element (see <see cref="FirstKind"/>).</summary>
    public static char LastKind(SfcNode node) => FirstKind(node);

    // ---- writing -----------------------------------------------------------------------------------------------

    /// <summary>A value in the stored lexical form of attribute values: a string in double quotes.</summary>
    public static string Quote(string value) => "\"" + value + "\"";

    /// <summary>
    /// A new Id: one more than the largest Id in the body (sentinels at the top of the range are skipped). Ids are
    /// given out as XAE does: the element, then its attributes, then what it holds.
    /// </summary>
    public long NewId()
    {
        if (_nextId < 0)
        {
            long max = 0;
            foreach (var v in Root.Descendants("v").Where(v => (string?)v.Attribute("n") is "Id" or "ImplId" or "IdParent"))
            {
                if (TryParseId(ValueOf(v), out var id) && id >= 1 && id < 1_000_000_000)
                    max = Math.Max(max, id);
            }
            _nextId = max + 1;
        }
        return _nextId++;
    }

    private sealed record AttributeSpec(string Guid, string ValueType, string Default, string? Template = null);

    private static readonly AttributeSpec NameSpec = new(SfcAttributeIds.Name, "StringValue", "");
    private static readonly AttributeSpec CommentSpec = new(SfcAttributeIds.Comment, "StringValue", "");
    private static readonly AttributeSpec ExcludeSpec = new(SfcAttributeIds.Exclude, "BoolValue", "FALSE");
    private static readonly AttributeSpec SymbolSpec = new(SfcAttributeIds.Symbol, "EnumValue", "0", SfcAttributeIds.SymbolTemplate);
    private static readonly AttributeSpec DuplicationSpec = new(SfcAttributeIds.Duplication, "BoolValue", "FALSE");

    // The attributes of each element kind, in the order XAE writes them.
    private static readonly AttributeSpec[] StepAttributes =
    [
        NameSpec, CommentSpec, ExcludeSpec, SymbolSpec, new(SfcAttributeIds.InitStep, "BoolValue", "FALSE"), DuplicationSpec,
        new(SfcAttributeIds.MinTime, "StringValue", ""), new(SfcAttributeIds.MaxTime, "StringValue", ""),
        new(SfcAttributeIds.MainAction, "StringValue", ""), new(SfcAttributeIds.EntryAction, "StringValue", ""),
        new(SfcAttributeIds.ExitAction, "StringValue", ""),
    ];

    private static readonly AttributeSpec[] TransitionAttributes =
        [NameSpec, CommentSpec, ExcludeSpec, SymbolSpec, DuplicationSpec, new(SfcAttributeIds.Monitoring, "EnumValue", "0", SfcAttributeIds.MonitoringTemplate)];

    private static readonly AttributeSpec[] JumpAttributes = [NameSpec, CommentSpec, ExcludeSpec];
    private static readonly AttributeSpec[] SegmentAttributes = [NameSpec, CommentSpec, ExcludeSpec];
    private static readonly AttributeSpec[] BranchAttributes = [NameSpec, CommentSpec, ExcludeSpec, new(SfcAttributeIds.Parallel, "BoolValue", "FALSE")];
    private static readonly AttributeSpec[] AssociationAttributes = [NameSpec, CommentSpec, ExcludeSpec, SymbolSpec, new(SfcAttributeIds.Qualifier, "StringValue", "")];

    private static XElement V(string name, string value) => new("v", new XAttribute("n", name), value);

    private static XElement Null(string name) => new("n", new XAttribute("n", name));

    private static XElement EmptyList(string name) => new("l2", new XAttribute("n", name));

    private static string IdText(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L";

    private XElement Attributes(long owner, AttributeSpec[] specs, IReadOnlyDictionary<string, string> values)
        => new("l2", new XAttribute("n", "Attributes"), new XAttribute("cet", "SFCAttribute"),
            specs.Select(spec =>
            {
                var value = values.TryGetValue(spec.Guid, out var given) ? given : spec.Default;
                var valueObject = new XElement("o", new XAttribute("n", "Value"), new XAttribute("t", spec.ValueType));
                if (spec.Template is not null)
                    valueObject.Add(V("TemplateGuid", "{" + spec.Template + "}"), Null("BaseType"));
                valueObject.Add(V("Value", Quote(value)), V("DefaultValue", Quote(spec.Default)));
                return new XElement("o", V("AttributeId", "{" + spec.Guid + "}"), valueObject, V("Id", IdText(NewId())), V("IdParent", IdText(owner)));
            }).ToList());

    private static XElement ElementList(IEnumerable<XElement> items)
    {
        var list = EmptyList("InnerList");
        list.Add(items);
        RepairListTyping(list);
        return new XElement("o", new XAttribute("n", "ElementList"), new XAttribute("t", "SFCElementList"), list);
    }

    /// <summary>A new step (not initial unless <paramref name="initial"/>) for the segment with Id <paramref name="parent"/>.</summary>
    public XElement NewStep(string name, long parent, bool initial = false)
    {
        var id = NewId();
        var attributes = Attributes(id, StepAttributes, new Dictionary<string, string>
        {
            [SfcAttributeIds.Name] = name,
            [SfcAttributeIds.InitStep] = initial ? "TRUE" : "FALSE",
        });
        return new XElement("o", new XAttribute("t", "SFCStep"),
            Null("EmbeddedMainAction"), Null("EmbeddedEntryAction"), Null("EmbeddedExitAction"),
            EmptyList("EmbeddedMainActionProperties"), EmptyList("EmbeddedEntryActionProperties"), EmptyList("EmbeddedExitActionProperties"),
            ElementList([]), attributes, V("Id", IdText(id)), V("IdParent", IdText(parent)));
    }

    /// <summary>A new transition with an ST condition.</summary>
    public XElement NewTransition(string condition, long parent)
    {
        var id = NewId();
        var attributes = Attributes(id, TransitionAttributes, new Dictionary<string, string> { [SfcAttributeIds.Name] = condition });
        return new XElement("o", new XAttribute("t", "SFCTransition"),
            Null("VariableName"), Null("EmbeddedTransition"), EmptyList("EmbeddedTransitionProperties"),
            attributes, V("Id", IdText(id)), V("IdParent", IdText(parent)));
    }

    /// <summary>A new jump to the step <paramref name="target"/>.</summary>
    public XElement NewJump(string target, long parent)
    {
        var id = NewId();
        var attributes = Attributes(id, JumpAttributes, new Dictionary<string, string> { [SfcAttributeIds.Name] = target });
        return new XElement("o", new XAttribute("t", "SFCJump"), attributes, V("Id", IdText(id)), V("IdParent", IdText(parent)));
    }

    /// <summary>A new action association: <paramref name="qualifier"/> is the stored text (see <see cref="SfcQualifier"/>).</summary>
    public XElement NewAssociation(string action, string qualifier, long step)
    {
        var id = NewId();
        var attributes = Attributes(id, AssociationAttributes, new Dictionary<string, string>
        {
            [SfcAttributeIds.Name] = action,
            [SfcAttributeIds.Qualifier] = qualifier,
        });
        return new XElement("o", new XAttribute("t", "SFCActionAssociation"), attributes, V("Id", IdText(id)), V("IdParent", IdText(step)));
    }

    /// <summary>
    /// A new branch. Each entry of <paramref name="branches"/> gives the elements of one branch from the new
    /// segment's Id (existing elements are moved in with their IdParent set).
    /// </summary>
    public XElement NewBranch(bool parallel, long parent, IReadOnlyList<Func<long, IEnumerable<XElement>>> branches)
    {
        var id = NewId();
        var attributes = Attributes(id, BranchAttributes, new Dictionary<string, string> { [SfcAttributeIds.Parallel] = parallel ? "TRUE" : "FALSE" });
        var segments = new List<XElement>();
        foreach (var content in branches)
        {
            var segmentId = NewId();
            var segmentAttributes = Attributes(segmentId, SegmentAttributes, new Dictionary<string, string>());
            var items = content(segmentId).ToList();
            foreach (var item in items)
                SetIdParent(item, segmentId);
            segments.Add(new XElement("o", new XAttribute("t", "SFCSegment"), ElementList(items), segmentAttributes,
                V("Id", IdText(segmentId)), V("IdParent", IdText(id))));
        }
        return new XElement("o", new XAttribute("t", "SFCBranch"), ElementList(segments), attributes, V("Id", IdText(id)), V("IdParent", IdText(parent)));
    }

    /// <summary>Sets the IdParent field of an element.</summary>
    public static void SetIdParent(XElement element, long parent)
    {
        if (Field(element, "IdParent") is { Name.LocalName: "v" } v)
            v.Value = IdText(parent);
    }

    /// <summary>Takes an element out of its list, keeping its type on itself; the list's typing is repaired.</summary>
    public static XElement Detach(XElement item)
    {
        if (item.Attribute("t") is null && TypeOf(item) is { } type)
            item.SetAttributeValue("t", type);
        var list = item.Parent;
        if (item.PreviousNode is XText space && string.IsNullOrWhiteSpace(space.Value))
            space.Remove();
        item.Remove();
        if (list is not null)
            Tidy(list);
        return item;
    }

    /// <summary>Inserts <paramref name="items"/> into a segment's list at <paramref name="index"/> and repairs the list typing.</summary>
    public static void Insert(SfcSegment segment, int index, IEnumerable<XElement> items)
    {
        var list = segment.InnerList ?? throw new FormatException($"{segment.Describe()} has no element list.");
        var parentId = segment.IdNumber ?? -1;
        var existing = list.Elements("o").ToList();
        var anchor = index > 0 && index <= existing.Count ? existing[index - 1] : null;
        foreach (var item in items.ToList())
        {
            if (item.Attribute("t") is null && TypeOf(item) is { } type)
                item.SetAttributeValue("t", type);
            SetIdParent(item, parentId);
            if (anchor is null)
            {
                if (existing.Count > 0 && index == 0)
                    existing[0].AddBeforeSelf(item);
                else
                    list.Add(item);
            }
            else
            {
                anchor.AddAfterSelf(item);
            }
            anchor = item;
        }
        Tidy(list);
    }

    /// <summary>Repairs a list's typing; an empty list loses its layout so it is written as an empty-element tag.</summary>
    internal static void Tidy(XElement list)
    {
        // Items typed by the list's cet keep their type while the typing is re-derived.
        var cet = (string?)list.Attribute("cet");
        if (cet is not null)
        {
            foreach (var o in list.Elements("o").Where(o => o.Attribute("t") is null))
                o.SetAttributeValue("t", cet);
        }
        if (!list.Elements().Any())
        {
            list.RemoveNodes();
            list.Attribute("cet")?.Remove();
            return;
        }
        RepairListTyping(list);
    }
}

/// <summary>An SFC element type the server does not know: shown and passed through, never changed.</summary>
public sealed class SfcUnknown : SfcNode
{
    private readonly List<SfcSegment> _segments;

    internal SfcUnknown(XElement element, SfcNode? parent) : base(element, SfcKind.Unknown, parent)
        => _segments = SfcDocument.ChildSegments(element).Select(s => (SfcSegment)SfcDocument.Build(s, this)).ToList();

    public override IReadOnlyList<SfcSegment> Segments => _segments;

    public override string Describe() => $"{Type}{(Name.Length > 0 ? " " + Name : "")}{(Id is null ? "" : " " + Id)}";
}
