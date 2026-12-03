using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>The kinds of CFC elements.</summary>
public enum CfcElementKind
{
    Box,
    /// <summary>A composer: builds a structure from its inputs (texts: the member names, then the type).</summary>
    Composer,
    /// <summary>A selector: reads members of the structure at its input (texts: the type, then the member names).</summary>
    Selector,
    Input,
    Output,
    Comment,
    Jump,
    Label,
    Return,
    /// <summary>A connection mark (source or sink); the stored type names are not captured from XAE yet.</summary>
    ConnectionMark,
    Other,
}

/// <summary>A pin of a CFC element. Pins share one Id space with elements, texts and connections.</summary>
public sealed class CfcPin
{
    internal CfcPin(XElement x, CfcElement owner, bool isInput, int index, string name)
    {
        X = x;
        Owner = owner;
        IsInput = isInput;
        Index = index;
        Name = name;
        Id = CfcDocument.ParseId(FieldValue(x, "Id"));
    }

    public XElement X { get; }
    public long Id { get; }
    public CfcElement Owner { get; }
    public bool IsInput { get; }
    /// <summary>0-based position among the element's inputs (or outputs).</summary>
    public int Index { get; }
    /// <summary>The pin name stored in the box texts (for a composer its inputs, for a selector its outputs: the member names); empty for operator pins and other elements.</summary>
    public string Name { get; }
    public string Type => TypeOf(X) ?? (X.Parent?.Attribute("cet") is { } cet ? cet.Value : "");
    /// <summary>A VAR_IN_OUT pin (CFCInOutPin): it takes a connection and passes the variable on, so it counts as both sides.</summary>
    public bool IsInOut => Type == "CFCInOutPin";
    /// <summary>A connection may start here: an output pin or an in-out pin.</summary>
    public bool IsSource => !IsInput || IsInOut;
    public bool Negated => FieldValue(X, "Negated") == "true";
    /// <summary>None, Set or Reset; null when the pin has no SetReset field.</summary>
    public string? SetReset => FieldValue(X, "SetReset");

    /// <summary>"Q" or "input 2" for a pin of a box, composer or selector; "input"/"output" for the pin of another element.</summary>
    public string Label => Owner.Kind is CfcElementKind.Box or CfcElementKind.Composer or CfcElementKind.Selector
        ? Name.Length > 0 ? Name : $"{(IsInput ? "input" : "output")} {Index + 1}"
        : IsInput ? "input" : "output";
}

/// <summary>A connection: from an output pin to an input pin.</summary>
public sealed record CfcConnection(XElement X, long Id, long SourcePinId, long DestPinId);

/// <summary>An element of a CFC body (anything in the item list except connections).</summary>
public sealed class CfcElement
{
    internal CfcElement(XElement x, int position, int order)
    {
        X = x;
        Type = TypeOf(x) ?? "";
        Kind = KindOf(Type);
        Position = position;
        Order = order;
        Id = CfcDocument.ParseId(FieldValue(x, "Id"));
        Bounds = CfcDocument.ParseBounds(FieldValue(x, "Bounds"));
    }

    public XElement X { get; }
    public string Type { get; }
    public CfcElementKind Kind { get; }
    public long Id { get; }
    /// <summary>0-based position in the item list (connections counted).</summary>
    public int Position { get; }
    /// <summary>Execution number: 1-based among the elements that run (all but inputs and comments); 0 when it does not run.</summary>
    public int Order { get; }
    public (int X, int Y, int Width, int Height)? Bounds { get; }
    public List<CfcPin> Inputs { get; } = [];
    public List<CfcPin> Outputs { get; } = [];
    /// <summary>The element's text: the variable or literal of an input or output, a jump target, a label, a comment; for a box, composer or selector its type.</summary>
    public string Text { get; internal set; } = "";
    /// <summary>The CFCText that holds <see cref="Text"/> (for a box: the type text).</summary>
    public XElement? TextElement { get; internal set; }
    /// <summary>Box: the instance (empty for operators and functions).</summary>
    public string Instance { get; internal set; } = "";
    public XElement? InstanceElement { get; internal set; }
    /// <summary>Box: FunctionBlock, Function, Operator or None as stored.</summary>
    public string? KindOfCall => FieldValue(X, "KindOfCall");
    public bool EnEno => FieldValue(X, "EnEno") == "true";
    public bool Runs => Order > 0;

    public IEnumerable<CfcPin> Pins => Inputs.Concat(Outputs);

    /// <summary>"box TON fbT", "input bA", "output bOut", "jump lbl", ...</summary>
    public string Describe() => Kind switch
    {
        CfcElementKind.Box => $"box {Text}{(Instance.Length > 0 ? " " + Instance : "")}",
        CfcElementKind.Composer => $"composer {Text}",
        CfcElementKind.Selector => $"selector {Text}",
        CfcElementKind.Input => $"input {Text}",
        CfcElementKind.Output => $"output {Text}",
        CfcElementKind.Comment => "comment",
        CfcElementKind.Jump => $"jump {Text}",
        CfcElementKind.Label => $"label {Text}",
        CfcElementKind.Return => "return",
        CfcElementKind.ConnectionMark => $"connection mark {Text}",
        _ => Type,
    };

    internal static CfcElementKind KindOf(string type) => type switch
    {
        "CFCBoxElement" => CfcElementKind.Box,
        "CFCComposerElement" => CfcElementKind.Composer,
        "CFCSelectorElement" => CfcElementKind.Selector,
        "CFCInputElement" => CfcElementKind.Input,
        "CFCOutputElement" => CfcElementKind.Output,
        "CFCCommentElement" or "CFCComment" => CfcElementKind.Comment,
        "CFCJumpElement" => CfcElementKind.Jump,
        "CFCLabelElement" => CfcElementKind.Label,
        "CFCReturnElement" => CfcElementKind.Return,
        _ when CfcRenderer.IsMark(type) => CfcElementKind.ConnectionMark,
        _ => CfcElementKind.Other,
    };
}

/// <summary>
/// A parsed CFC body: the elements in list order with their pins and texts, the connections, and the one Id space
/// they share (hardening plan, section 4.3). Execution order is the position in the element list: inputs and comments
/// do not run, every other element runs in list order (docs/GRAPHICAL_PROBES.md, section 5).
///
/// The model reads the archive in place: <see cref="Root"/> is the parsed XML, and an edit changes it and then calls
/// <see cref="Refresh"/>. New parts are built in XAE's lexical forms: Ids as <c>12L</c>, strings in double quotes,
/// Bounds as four integers in quotes, and zero Bounds on pins, texts and connections.
/// </summary>
public sealed class CfcDocument
{
    /// <summary>Ids from here up are sentinels; with -1 they are not allocated and not checked.</summary>
    public const long FirstSentinel = 2147483646;

    private const long MaxAllocatedId = 1_000_000_000;

    private static readonly Regex BoundsForm = new(@"^""(-?\d+), (-?\d+), (-?\d+), (-?\d+)""$", RegexOptions.CultureInvariant);

    private CfcDocument(XElement root)
    {
        Root = root;
        if (root.Name.LocalName != "CFC")
            throw new ArgumentException($"The body is not CFC (its root is <{root.Name.LocalName}>).");
        Data = root.Element("XmlArchive")?.Element("Data")?.Element("o")
               ?? throw new ArgumentException("The CFC body has no XmlArchive/Data/o.");
        ItemList = Field(Field(Data, "Items"), "InnerList") is { Name.LocalName: "l2" } list
            ? list
            : throw new ArgumentException("The CFC body has no Items list.");
        Refresh();
    }

    public XElement Root { get; }
    public XElement Data { get; }
    /// <summary>The <c>Items/InnerList</c> list that holds elements and connections.</summary>
    public XElement ItemList { get; }

    /// <summary>The elements in list order (connections left out).</summary>
    public IReadOnlyList<CfcElement> Elements { get; private set; } = [];
    public IReadOnlyList<CfcConnection> Connections { get; private set; } = [];
    /// <summary>Pins by Id; with duplicate Ids the first one.</summary>
    public IReadOnlyDictionary<long, CfcPin> Pins { get; private set; } = new Dictionary<long, CfcPin>();

    /// <summary>Parses a CFC body. Throws <see cref="ArgumentException"/> for anything else.</summary>
    public static CfcDocument Parse(string body)
    {
        if (GraphicalBody.RootTagOf(body) != "CFC")
            throw new ArgumentException($"The body is not CFC (it is {GraphicalCodeRenderer.LanguageOf(body) ?? "ST"}).");
        return new CfcDocument(GraphicalXml.Parse(body));
    }

    /// <summary>The body text (values unchanged, line breaks as CRLF).</summary>
    public string Serialize() => GraphicalXml.Serialize(Root);

    /// <summary>Reads the model again from the XML after a change.</summary>
    public void Refresh()
    {
        var elements = new List<CfcElement>();
        var connections = new List<CfcConnection>();
        var pins = new Dictionary<long, CfcPin>();
        var order = 0;
        var position = 0;
        foreach (var item in ItemList.Elements("o"))
        {
            var type = TypeOf(item) ?? "";
            if (type == "CFCConnection")
            {
                connections.Add(new CfcConnection(item, ParseId(FieldValue(item, "Id")), ParseId(FieldValue(item, "SourcePinId")), ParseId(FieldValue(item, "DestPinId"))));
                position++;
                continue;
            }
            var kind = CfcElement.KindOf(type);
            var runs = kind is not (CfcElementKind.Input or CfcElementKind.Comment);
            var element = new CfcElement(item, position++, runs ? ++order : 0);
            ReadParts(element);
            foreach (var pin in element.Pins)
                pins.TryAdd(pin.Id, pin);
            elements.Add(element);
        }
        Elements = elements;
        Connections = connections;
        Pins = pins;
    }

    private static void ReadParts(CfcElement element)
    {
        var x = element.X;
        if (element.Kind == CfcElementKind.Box)
        {
            var inputs = Items(x, "Inputs");
            var outputs = Items(x, "Outputs");
            var texts = Items(x, "Texts");
            string TextAt(int i) => i < texts.Count ? Unquote(FieldValue(texts[i], "Text")) : "";
            // An in-out pin (CFCInOutPin) is stored with the inputs; it counts as both sides (IsInOut).
            for (var i = 0; i < inputs.Count; i++)
                element.Inputs.Add(new CfcPin(inputs[i], element, true, i, TextAt(i)));
            for (var i = 0; i < outputs.Count; i++)
                element.Outputs.Add(new CfcPin(outputs[i], element, false, i, TextAt(inputs.Count + i)));
            var typeAt = inputs.Count + outputs.Count;
            element.TextElement = typeAt < texts.Count ? texts[typeAt] : null;
            element.Text = TextAt(typeAt);
            element.InstanceElement = typeAt + 1 < texts.Count ? texts[typeAt + 1] : null;
            element.Instance = TextAt(typeAt + 1);
            return;
        }

        if (element.Kind is CfcElementKind.Composer or CfcElementKind.Selector)
        {
            // A composer keeps its single output as a direct child and its inputs in an Inputs list; a selector keeps
            // its single input as a direct child and its outputs in an Outputs list (both builds). The texts are the
            // member names in pin order with the structure type last (composer) or first (selector).
            var composer = element.Kind == CfcElementKind.Composer;
            var texts = Items(x, "Texts");
            var members = composer ? texts.Take(Math.Max(0, texts.Count - 1)).ToList() : texts.Skip(1).ToList();
            string Member(int i) => i < members.Count ? Unquote(FieldValue(members[i], "Text")) : "";
            ReadDirectPins(element);
            var listed = Items(x, composer ? "Inputs" : "Outputs");
            for (var i = 0; i < listed.Count; i++)
            {
                if (composer)
                    element.Inputs.Add(new CfcPin(listed[i], element, true, element.Inputs.Count, Member(i)));
                else
                    element.Outputs.Add(new CfcPin(listed[i], element, false, element.Outputs.Count, Member(i)));
            }
            element.TextElement = composer ? texts.LastOrDefault() : texts.FirstOrDefault();
            element.Text = Unquote(FieldValue(element.TextElement, "Text"));
            return;
        }

        ReadDirectPins(element);
        element.TextElement = Field(x, "Text") is { Name.LocalName: "o" } text ? text : null;
        element.Text = Unquote(FieldValue(element.TextElement, "Text"));
    }

    /// <summary>The pins stored as direct children of an element (input, output, jump, return, marks; a composer's output, a selector's input).</summary>
    private static void ReadDirectPins(CfcElement element)
    {
        foreach (var o in element.X.Elements("o"))
        {
            var type = TypeOf(o) ?? "";
            if (type is "CFCInputPin" or "CFCInputPinWithSetReset" or "CFCInOutPin")
                element.Inputs.Add(new CfcPin(o, element, true, element.Inputs.Count, ""));
            else if (type == "CFCOutputPin")
                element.Outputs.Add(new CfcPin(o, element, false, element.Outputs.Count, ""));
        }
    }

    /// <summary>The object items of a box's pin or text list (<c>Inputs/InnerList</c> and the like).</summary>
    internal static List<XElement> Items(XElement box, string list)
        => Field(Field(box, list), "InnerList") is { Name.LocalName: "l2" } l ? l.Elements("o").ToList() : [];

    internal static XElement? ListOf(XElement box, string list) => Field(Field(box, list), "InnerList") is { Name.LocalName: "l2" } l ? l : null;

    // ---- queries --------------------------------------------------------------------------------------------

    public CfcElement? Find(long id) => Elements.FirstOrDefault(e => e.Id == id);

    /// <summary>The connections that end at an input pin (normally one).</summary>
    public IEnumerable<CfcConnection> ConnectionsTo(long pinId) => Connections.Where(c => c.DestPinId == pinId);

    /// <summary>The connections that start at an output pin (or an in-out pin).</summary>
    public IEnumerable<CfcConnection> ConnectionsFrom(long pinId) => Connections.Where(c => c.SourcePinId == pinId);

    /// <summary>A connection whose source is not an output (or in-out) pin or whose destination is not an input pin.</summary>
    public bool Dangles(CfcConnection connection)
        => !(Pins.TryGetValue(connection.SourcePinId, out var source) && source.IsSource) ||
           !(Pins.TryGetValue(connection.DestPinId, out var dest) && dest.IsInput);

    /// <summary>"source 12 (output Q of box TON fbT) -> 20 (input of output bOut)".</summary>
    public string DescribeConnection(CfcConnection connection)
    {
        string End(long pinId) => Pins.TryGetValue(pinId, out var pin)
            ? $"{pin.Id} ({pin.Label} of {pin.Owner.Describe()})"
            : $"{pinId} (no pin)";
        return $"connection {connection.Id}: {End(connection.SourcePinId)} -> {End(connection.DestPinId)}";
    }

    // ---- Ids ------------------------------------------------------------------------------------------------

    private long _nextId = -1;

    /// <summary>
    /// A new Id: one above the largest Id in the body, elements, pins, texts and connections alike. -1 and the
    /// sentinels from 2147483646 up are skipped, as are values above 1 000 000 000.
    /// </summary>
    public long NewId()
    {
        if (_nextId < 0)
        {
            long max = 0;
            foreach (var v in Data.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id"))
            {
                if (TryParseId(ValueOf(v), out var id) && id >= 1 && id <= MaxAllocatedId)
                    max = Math.Max(max, id);
            }
            _nextId = max + 1;
        }
        return _nextId++;
    }

    /// <summary>12 for "12L"; -1 for anything that is not an Id.</summary>
    public static long ParseId(string? value) => value is not null && TryParseId(value, out var id) ? id : -1;

    // ---- lexical forms --------------------------------------------------------------------------------------

    public static string IdValue(long id) => id.ToString(CultureInfo.InvariantCulture) + "L";

    /// <summary>A string value: in double quotes; the XML writer escapes what XML needs, nothing else is doubled.</summary>
    public static string Quote(string text) => "\"" + text + "\"";

    public static string BoundsValue(int x, int y, int width = 0, int height = 0)
        => string.Create(CultureInfo.InvariantCulture, $"\"{x}, {y}, {width}, {height}\"");

    public const string ZeroBounds = "\"0, 0, 0, 0\"";

    public static (int X, int Y, int Width, int Height)? ParseBounds(string? value)
    {
        if (value is null || BoundsForm.Match(value) is not { Success: true } m)
            return null;
        static int I(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);
        return (I(m.Groups[1]), I(m.Groups[2]), I(m.Groups[3]), I(m.Groups[4]));
    }

    internal static void SetValue(XElement o, string field, string value)
    {
        if (Field(o, field) is { Name.LocalName: "v" } v)
            v.Value = value;
        else
            throw new InvalidOperationException($"The {TypeOf(o)} has no field {field}.");
    }

    // ---- building new parts in XAE's shapes ----------------------------------------------------------------

    /// <summary>
    /// Which variant of the stored shapes this body uses. 3.1.4026.27 stores IsFeedbackStart on boxes and the fields
    /// EditorConfiguration and AreElementsSpaceOptimized on the implementation object; 3.1.4024.78 stores none of them.
    /// 3.1.4024.78 gave an output element a CFCInputPin with IsExtensiblePin, 3.1.4026.27 and the local corpus a
    /// CFCInputPinWithSetReset without it. A body with an existing box or output element is followed. Without one, a
    /// body with the 3.1.4026.27 fields gets that build's shapes. Any other body gets the shapes every build reads:
    /// no IsFeedbackStart, and an output pin of type CFCInputPin with IsExtensiblePin (the type box inputs use). On
    /// such a pin set and reset are refused, as 3.1.4024.78 builds them as a plain assignment.
    /// </summary>
    internal sealed record Shape(bool BoxFeedbackStart, string OutputPinType, bool OutputPinExtensibleField);

    internal Shape DetectShape()
    {
        var box = Elements.FirstOrDefault(e => e.Kind == CfcElementKind.Box);
        var output = Elements.FirstOrDefault(e => e.Kind == CfcElementKind.Output && e.Inputs.Count > 0);
        var pin = output?.Inputs[0].X;
        var newer = Field(Data, "AreElementsSpaceOptimized") is not null || Field(Data, "EditorConfiguration") is not null ||
                    Elements.Any(e => e.Kind == CfcElementKind.Box && Field(e.X, "IsFeedbackStart") is not null);
        return new Shape(
            box is not null ? Field(box.X, "IsFeedbackStart") is not null : newer,
            pin is not null ? TypeOf(pin) ?? "CFCInputPinWithSetReset" : newer ? "CFCInputPinWithSetReset" : "CFCInputPin",
            pin is not null ? Field(pin, "IsExtensiblePin") is not null : !newer);
    }

    private static XElement V(string name, string value, string? type = null)
    {
        var v = new XElement("v", new XAttribute("n", name));
        if (type is not null)
            v.Add(new XAttribute("t", type));
        v.Value = value;
        return v;
    }

    private static XElement Null(string name) => new("n", new XAttribute("n", name));

    private static XElement Obj(string? name, string? type, params object[] content)
    {
        var o = new XElement("o");
        if (name is not null) o.Add(new XAttribute("n", name));
        if (type is not null) o.Add(new XAttribute("t", type));
        o.Add(content);
        return o;
    }

    /// <summary>A CFCText (pin name, box type, instance, element text).</summary>
    internal XElement NewText(string? name, bool listItem, string text, bool modifiable)
        => Obj(name, listItem ? null : "CFCText", V("Bounds", ZeroBounds), Null("ElementGroupId"), V("Text", Quote(text)),
            V("Modifiable", modifiable ? "true" : "false"), V("Id", IdValue(NewId())));

    /// <summary>An input pin of a box, jump or return (CFCInputPin).</summary>
    internal XElement NewInputPin(string? name, bool listItem)
        => Obj(name, listItem ? null : "CFCInputPin", V("Bounds", ZeroBounds), Null("ElementGroupId"), V("IsExtensiblePin", "false"),
            V("ProcessValue", "\"\""), V("Access", "None", "ProcessValueAccess"), V("Negated", "false"), V("SetReset", "None", "SetReset"),
            V("SetResetRef", "None", "SetResetRef"), V("PretendsToBeConnected", "false"), V("Id", IdValue(NewId())));

    /// <summary>The input pin of an output element, in the body's shape.</summary>
    internal XElement NewOutputElementPin(Shape shape)
    {
        var pin = Obj("Input", shape.OutputPinType, V("Bounds", ZeroBounds), Null("ElementGroupId"));
        if (shape.OutputPinExtensibleField)
            pin.Add(V("IsExtensiblePin", "false"));
        pin.Add(V("ProcessValue", "\"\""), V("Access", "None", "ProcessValueAccess"), V("Negated", "false"), V("SetReset", "None", "SetReset"),
            V("SetResetRef", "None", "SetResetRef"), V("PretendsToBeConnected", "false"), V("Id", IdValue(NewId())));
        return pin;
    }

    /// <summary>An output pin (CFCOutputPin).</summary>
    internal XElement NewOutputPin(string? name, bool listItem)
        => Obj(name, listItem ? null : "CFCOutputPin", V("Bounds", ZeroBounds), Null("ElementGroupId"), V("Negated", "false"),
            V("SetReset", "None", "SetReset"), V("SetResetRef", "None", "SetResetRef"), V("PretendsToBeConnected", "false"), V("Id", IdValue(NewId())));

    private static XElement[] ElementTail(int x, int y, long id)
        => [V("PageArea", "0"), V("Bounds", BoundsValue(x, y)), Null("ElementGroupId"), V("OwningPageId", "-1L"), V("Id", IdValue(id))];

    /// <summary>An input element: the variable or literal <paramref name="text"/>, with one output pin.</summary>
    internal XElement NewInputElement(string text, int x, int y)
    {
        var id = NewId();
        return Obj(null, "CFCInputElement", [NewOutputPin("Output", false), NewText("Text", false, text, true), .. ElementTail(x, y, id)]);
    }

    /// <summary>An output element: the variable <paramref name="text"/>, with one input pin.</summary>
    internal XElement NewOutputElement(string text, int x, int y, Shape shape)
    {
        var id = NewId();
        return Obj(null, "CFCOutputElement", [NewOutputElementPin(shape), NewText("Text", false, text, true), .. ElementTail(x, y, id)]);
    }

    /// <summary>A jump to <paramref name="label"/> with its condition pin.</summary>
    internal XElement NewJumpElement(string label, int x, int y)
    {
        var id = NewId();
        return Obj(null, "CFCJumpElement", [NewInputPin("Input", false), NewText("Text", false, label, true), .. ElementTail(x, y, id)]);
    }

    /// <summary>A box. <paramref name="pinNames"/> are the input names then the output names; KindOfCall as stored.</summary>
    internal XElement NewBox(string boxType, string instance, IReadOnlyList<string> inputNames, IReadOnlyList<string> outputNames, string kindOfCall,
        bool enEno, bool pinTextsModifiable, int x, int y, Shape shape)
    {
        var id = NewId();
        var inputs = inputNames.Select(_ => NewInputPin(null, true)).ToList();
        var outputs = outputNames.Select(_ => NewOutputPin(null, true)).ToList();
        var texts = new List<XElement>();
        for (var i = 0; i < inputNames.Count; i++)
            texts.Add(NewText(null, true, inputNames[i], pinTextsModifiable && !(enEno && i == 0)));
        for (var i = 0; i < outputNames.Count; i++)
            texts.Add(NewText(null, true, outputNames[i], pinTextsModifiable && !(enEno && i == 0)));
        texts.Add(NewText(null, true, boxType, true));
        texts.Add(NewText(null, true, instance, instance.Length > 0));

        static XElement List(string cet, List<XElement> items)
        {
            var l2 = new XElement("l2", new XAttribute("n", "InnerList"));
            if (items.Count > 0)
                l2.Add(new XAttribute("cet", cet));
            l2.Add(items);
            return Obj("Inputs", "CFCItemList", l2);
        }

        var inputList = List("CFCInputPin", inputs);
        var outputList = List("CFCOutputPin", outputs);
        outputList.SetAttributeValue("n", "Outputs");
        var textList = List("CFCText", texts);
        textList.SetAttributeValue("n", "Texts");
        var box = Obj(null, "CFCBoxElement", inputList, outputList, textList,
            Obj("Parameters", "CFCItemList", new XElement("l2", new XAttribute("n", "InnerList"))), Null("PreparedParameters"),
            V("PageArea", "0"), V("Bounds", BoundsValue(x, y)), Null("ElementGroupId"), V("EnEno", enEno ? "true" : "false"),
            V("KindOfCall", kindOfCall, "KindOfCall"), V("ContainsExtensibleInputs", "false"), V("Forced", "false"));
        if (shape.BoxFeedbackStart)
            box.Add(V("IsFeedbackStart", "false"));
        box.Add(V("OwningPageId", "-1L"), V("Id", IdValue(id)));
        return box;
    }

    /// <summary>A connection from output pin <paramref name="source"/> to input pin <paramref name="dest"/>.</summary>
    internal XElement NewConnection(long source, long dest)
        => Obj(null, "CFCConnection", V("Bounds", ZeroBounds), Null("ElementGroupId"), V("SourcePinId", IdValue(source)),
            V("DestPinId", IdValue(dest)), V("Id", IdValue(NewId())));
}
