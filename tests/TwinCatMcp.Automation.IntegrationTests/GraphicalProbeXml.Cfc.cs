using System.Xml.Linq;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// One CFC element as built by <see cref="CfcBuilder"/>: its archive XML, its Id and the Ids of its pins.
/// </summary>
internal sealed record CfcElement(string Xml, long Id, long[] Inputs, long[] Outputs)
{
    public long In(int index = 0) => Inputs[index];
    public long Out(int index = 0) => Outputs[index];
}

/// <summary>
/// Builds CFC elements in the shape XAE stores them (field order, Id order: the element first, then its pins and
/// texts). <see cref="Body"/> puts them into a body XAE stored itself (the cfc-elements fixture of the same build), so
/// the fields that differ between builds come from XAE. On 4024 an output element's pin is a plain CFCInputPin with
/// IsExtensiblePin, and a box has no IsFeedbackStart.
/// </summary>
internal sealed class CfcBuilder(bool legacy, long firstId = 1)
{
    private long _id = firstId;

    /// <summary>The 4024 storage shape: chosen when the scratch project is pinned to a 4024 build.</summary>
    public static bool LegacyBuild => (Environment.GetEnvironmentVariable("TWINCAT_E2E_TCVERSION") ?? "").StartsWith("3.1.4024", StringComparison.Ordinal);

    /// <summary>The fixture folder of the build the probe runs on.</summary>
    public static string FixtureBuild => LegacyBuild ? "3.1.4024.78" : "3.1.4026.27";

    /// <summary>
    /// The archive types found in the installed CFCObject.plugin.dll (TypeGuidAttribute), the same in 4024.78 and
    /// 4026.27. Used when the catalog does not have them yet.
    /// </summary>
    public static readonly Dictionary<string, string> AssemblyTypes = new(StringComparer.Ordinal)
    {
        ["CFCComposerElement"] = "{a4751422-6e5b-4ae2-a4e0-8fff1adc15a8}",
        ["CFCSelectorElement"] = "{f7f87748-4e00-446f-a611-911d09ba7bcc}",
        ["CFCSourceConnectionMark"] = "{cfa51168-a508-4d4f-a62d-d65bd44a895b}",
        ["CFCSinkConnectionMark"] = "{9e94943e-4951-4da7-a4e2-1f1bb71a6228}",
        ["CFCInOutPin"] = "{1570565e-4cd5-490e-9211-f9985790d5db}",
    };

    public long Next() => _id++;

    private static string B(bool value) => value ? "true" : "false";

    private static string Text(long id, string text, bool modifiable = true, string? field = "Text") =>
        $"""<o{(field is null ? "" : $" n=\"{field}\" t=\"CFCText\"")}><v n="Bounds">"0, 0, 0, 0"</v><n n="ElementGroupId" /><v n="Text">"{text}"</v><v n="Modifiable">{B(modifiable)}</v><v n="Id">{id}L</v></o>""";

    private static string InputPin(long id, string? field, bool negated = false, string setReset = "None", string type = "CFCInputPin") =>
        $"""<o{(field is null ? "" : $" n=\"{field}\" t=\"{type}\"")}><v n="Bounds">"0, 0, 0, 0"</v><n n="ElementGroupId" />""" +
        (type == "CFCInputPin" ? """<v n="IsExtensiblePin">false</v>""" : "") +
        $"""<v n="ProcessValue">""</v><v n="Access" t="ProcessValueAccess">None</v><v n="Negated">{B(negated)}</v><v n="SetReset" t="SetReset">{setReset}</v>""" +
        $"""<v n="SetResetRef" t="SetResetRef">None</v><v n="PretendsToBeConnected">false</v><v n="Id">{id}L</v></o>""";

    private static string OutputPin(long id, string? field, bool negated = false) =>
        $"""<o{(field is null ? "" : $" n=\"{field}\" t=\"CFCOutputPin\"")}><v n="Bounds">"0, 0, 0, 0"</v><n n="ElementGroupId" /><v n="Negated">{B(negated)}</v>""" +
        $"""<v n="SetReset" t="SetReset">None</v><v n="SetResetRef" t="SetResetRef">None</v><v n="PretendsToBeConnected">false</v><v n="Id">{id}L</v></o>""";

    private static string Tail(long id, int x, int y, int w = 0, int h = 0) =>
        $"""<v n="PageArea">0</v><v n="Bounds">"{x}, {y}, {w}, {h}"</v><n n="ElementGroupId" /><v n="OwningPageId">-1L</v><v n="Id">{id}L</v>""";

    private static string List(string field, string cet, IEnumerable<string> items)
    {
        var all = string.Concat(items);
        return all.Length == 0
            ? $"""<o n="{field}" t="CFCItemList"><l2 n="InnerList" /></o>"""
            : $"""<o n="{field}" t="CFCItemList"><l2 n="InnerList" cet="{cet}">{all}</l2></o>""";
    }

    public CfcElement Input(string text, int x, int y)
    {
        long id = Next(), pin = Next(), txt = Next();
        return new($"""<o t="CFCInputElement">{OutputPin(pin, "Output")}{Text(txt, text)}{Tail(id, x, y)}</o>""", id, [], [pin]);
    }

    public CfcElement Output(string text, int x, int y, string setReset = "None")
    {
        long id = Next(), pin = Next(), txt = Next();
        var input = legacy ? InputPin(pin, "Input", setReset: setReset) : InputPin(pin, "Input", setReset: setReset, type: "CFCInputPinWithSetReset");
        return new($"""<o t="CFCOutputElement">{input}{Text(txt, text)}{Tail(id, x, y)}</o>""", id, [pin], []);
    }

    /// <summary>A box: texts are the input names, the output names, the type and the instance (inputs + outputs + 2).</summary>
    public CfcElement Box(string type, string instance, string[] inputs, string[] outputs, string kindOfCall, int x, int y, bool enEno = false)
    {
        var id = Next();
        var ins = inputs.Select(_ => Next()).ToArray();
        var outs = outputs.Select(_ => Next()).ToArray();
        var texts = inputs.Concat(outputs).Select(n => (Id: Next(), Text: n, Mod: n is not ("EN" or "ENO"))).ToList();
        texts.Add((Next(), type, true));
        texts.Add((Next(), instance, instance.Length > 0));
        var xml = "<o t=\"CFCBoxElement\">" +
                  List("Inputs", "CFCInputPin", ins.Select(p => InputPin(p, null))) +
                  List("Outputs", "CFCOutputPin", outs.Select(p => OutputPin(p, null))) +
                  List("Texts", "CFCText", texts.Select(t => Text(t.Id, t.Text, t.Mod, null))) +
                  """<o n="Parameters" t="CFCItemList"><l2 n="InnerList" /></o><n n="PreparedParameters" />""" +
                  $"""<v n="PageArea">0</v><v n="Bounds">"{x}, {y}, 0, 0"</v><n n="ElementGroupId" /><v n="EnEno">{B(enEno)}</v><v n="KindOfCall" t="KindOfCall">{kindOfCall}</v>""" +
                  """<v n="ContainsExtensibleInputs">false</v><v n="Forced">false</v>""" + (legacy ? "" : """<v n="IsFeedbackStart">false</v>""") +
                  $"""<v n="OwningPageId">-1L</v><v n="Id">{id}L</v></o>""";
        return new(xml, id, ins, outs);
    }

    public CfcElement Connection(long sourcePin, long destPin)
    {
        var id = Next();
        return new($"""<o t="CFCConnection"><v n="Bounds">"0, 0, 0, 0"</v><n n="ElementGroupId" /><v n="SourcePinId">{sourcePin}L</v><v n="DestPinId">{destPin}L</v><v n="Id">{id}L</v></o>""", id, [], []);
    }

    public CfcElement Jump(string label, int x, int y)
    {
        long id = Next(), pin = Next(), txt = Next();
        return new($"""<o t="CFCJumpElement">{InputPin(pin, "Input")}{Text(txt, label)}{Tail(id, x, y)}</o>""", id, [pin], []);
    }

    public CfcElement Label(string label, int x, int y)
    {
        long id = Next(), txt = Next();
        return new($"""<o t="CFCLabelElement">{Text(txt, label)}{Tail(id, x, y)}</o>""", id, [], []);
    }

    public CfcElement Return(int x, int y)
    {
        long id = Next(), pin = Next(), txt = Next();
        return new($"""<o t="CFCReturnElement">{InputPin(pin, "Input")}{Text(txt, "RETURN")}{Tail(id, x, y)}</o>""", id, [pin], []);
    }

    /// <summary>A composer: one output (the structure), one input per member, and the texts given.</summary>
    public CfcElement Composer(string[] members, string[] texts, int x, int y)
    {
        var id = Next();
        var output = Next();
        var ins = members.Select(_ => Next()).ToArray();
        var xml = "<o t=\"CFCComposerElement\">" + OutputPin(output, "Output") +
                  List("Inputs", "CFCInputPin", ins.Select(p => InputPin(p, null))) +
                  List("Texts", "CFCText", texts.Select(t => Text(Next(), t, t.Length > 0, null))) + Tail(id, x, y) + "</o>";
        return new(xml, id, ins, [output]);
    }

    /// <summary>A selector: one input (the structure), one output per member, and the texts given.</summary>
    public CfcElement Selector(string[] members, string[] texts, int x, int y)
    {
        var id = Next();
        var input = Next();
        var outs = members.Select(_ => Next()).ToArray();
        var xml = "<o t=\"CFCSelectorElement\">" + InputPin(input, "Input") +
                  List("Outputs", "CFCOutputPin", outs.Select(p => OutputPin(p, null))) +
                  List("Texts", "CFCText", texts.Select(t => Text(Next(), t, t.Length > 0, null))) + Tail(id, x, y) + "</o>";
        return new(xml, id, [input], outs);
    }

    /// <summary>A source connection mark (it takes a signal) named <paramref name="name"/>.</summary>
    public CfcElement SourceMark(string name, int x, int y)
    {
        long id = Next(), pin = Next(), txt = Next();
        return new($"""<o t="CFCSourceConnectionMark">{InputPin(pin, "Input")}{Text(txt, name)}{Tail(id, x, y)}</o>""", id, [pin], []);
    }

    /// <summary>A sink connection mark (it gives the signal of the source mark with the same name).</summary>
    public CfcElement SinkMark(string name, int x, int y)
    {
        long id = Next(), pin = Next(), txt = Next();
        return new($"""<o t="CFCSinkConnectionMark">{OutputPin(pin, "Output")}{Text(txt, name)}{Tail(id, x, y)}</o>""", id, [], [pin]);
    }

    /// <summary>
    /// <paramref name="shell"/> (a CFC body XAE stored) with its element list replaced by <paramref name="items"/> and
    /// its TypeList rebuilt: the primitives of the shell, and every type the body names, with the catalog's GUID (or
    /// the one found in the assembly).
    /// </summary>
    public static string Body(string shell, IEnumerable<CfcElement> items)
    {
        var root = GraphicalXml.Parse(shell);
        var data = root.Element("XmlArchive")!.Element("Data")!.Element("o")!;
        var list = data.Elements("o").First(e => (string?)e.Attribute("n") == "Items").Elements("l2").First();
        list.RemoveNodes();
        foreach (var item in items)
            list.Add(XElement.Parse(item.Xml));
        RebuildTypeList(root);
        return GraphicalXml.Serialize(root);
    }

    /// <summary>The TypeList rebuilt from the types the data names; primitives (System.*) of the old list are kept.</summary>
    public static void RebuildTypeList(XElement root)
    {
        var archive = root.Element("XmlArchive")!;
        var old = archive.Element("TypeList")!;
        var names = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in old.Elements("Type").Where(t => t.Value.StartsWith("System.", StringComparison.Ordinal)))
            names[(string)type.Attribute("n")!] = type.Value;
        foreach (var e in archive.Element("Data")!.Descendants())
        {
            foreach (var attribute in new[] { "t", "cet", "ckt", "cvt" })
            {
                if ((string?)e.Attribute(attribute) is not { } name || names.ContainsKey(name))
                    continue;
                names[name] = ArchiveTypeCatalog.TryGetGuid(name, out var guid) ? guid
                    : AssemblyTypes.TryGetValue(name, out var found) ? found
                    : old.Elements("Type").FirstOrDefault(t => (string?)t.Attribute("n") == name)?.Value ?? "{00000000-0000-0000-0000-000000000000}";
            }
        }
        old.ReplaceWith(new XElement("TypeList", names.Select(n => new XElement("Type", new XAttribute("n", n.Key), n.Value))));
    }
}

/// <summary>
/// Edits SFC bodies the way a generator would: clones elements of a body XAE stored, gives the clones fresh Ids,
/// sets attribute values, and keeps XAE's list typing (a list whose items all have one type names it once in cet).
/// </summary>
internal static class SfcEdit
{
    public const string NameAttribute = "{38391c6d-6d4a-42f8-8ee7-9f45e5adafa8}";
    public const string InitStepAttribute = "{6844a48e-46c2-4cc8-a185-a478f3b99cc0}";
    public const string QualifierAttribute = "{e174fc0d-80b0-4a9e-a530-ca239c249a50}";

    private static XElement? Field(XElement parent, string name) => parent.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == name);

    public static XElement Data(XElement root) => root.Element("XmlArchive")!.Element("Data")!.Element("o")!;

    /// <summary>The element list of a container (the root segment, a step, a branch or a segment).</summary>
    public static XElement List(XElement container) => Field(Field(container, "ElementList")!, "InnerList")!;

    public static XElement RootSegment(XElement root) => Field(Data(root), "Root")!;

    public static List<XElement> Top(XElement root) => List(RootSegment(root)).Elements("o").ToList();

    /// <summary>The archive type of an item: its own t, or the cet of its list.</summary>
    public static string? TypeOf(XElement o) => (string?)o.Attribute("t") ?? (string?)o.Parent?.Attribute("cet");

    public static string? Attribute(XElement element, string attributeId) =>
        Field(element, "Attributes")?.Elements("o").FirstOrDefault(a => Field(a, "AttributeId")?.Value == attributeId) is { } a
            ? Field(Field(a, "Value")!, "Value")?.Value : null;

    public static void SetAttribute(XElement element, string attributeId, string value)
    {
        var a = Field(element, "Attributes")!.Elements("o").First(x => Field(x, "AttributeId")?.Value == attributeId);
        Field(Field(a, "Value")!, "Value")!.Value = value;
    }

    public static string? Name(XElement element) => Attribute(element, NameAttribute)?.Trim('"');

    public static XElement Named(XElement root, string type, string name) =>
        Data(root).Descendants("o").First(o => TypeOf(o) == type && Name(o) == name);

    /// <summary>Sets t on every item of every l2 from its list's cet, so items can move between lists.</summary>
    public static void Explicit(XElement root)
    {
        foreach (var list in Data(root).Descendants("l2").ToList())
        {
            if ((string?)list.Attribute("cet") is not { } cet || list.Elements().Any(e => e.Name != "o"))
                continue;
            foreach (var item in list.Elements("o"))
                item.SetAttributeValue("t", cet);
            list.SetAttributeValue("cet", null);
        }
    }

    /// <summary>XAE's list typing: a non-empty list whose items have one type names it once in cet; otherwise each item has t.</summary>
    public static void Retype(XElement root)
    {
        foreach (var list in Data(root).Descendants("l2"))
        {
            var items = list.Elements("o").ToList();
            var types = items.Select(i => (string?)i.Attribute("t")).Distinct().ToList();
            if (items.Count > 0 && types.Count == 1 && types[0] is { } only && list.Elements().All(e => e.Name == "o"))
            {
                list.SetAttributeValue("cet", only);
                foreach (var item in items) item.SetAttributeValue("t", null);
            }
        }
    }

    public static long MaxId(XElement root) =>
        Data(root).Descendants("v").Where(v => (string?)v.Attribute("n") is "Id").Select(v => long.TryParse(v.Value.TrimEnd('L'), out var id) ? id : 0).Max();

    /// <summary>
    /// A copy of <paramref name="element"/> with fresh Ids from <paramref name="next"/>; IdParent values that point into
    /// the copy follow, and the copy's own IdParent becomes <paramref name="parentId"/>.
    /// </summary>
    public static XElement Clone(XElement element, ref long next, long parentId)
    {
        var copy = new XElement(element);
        var map = new Dictionary<string, string>();
        foreach (var id in copy.DescendantsAndSelf().Elements("v").Where(v => (string?)v.Attribute("n") == "Id" && v.Value.EndsWith('L')).ToList())
        {
            var fresh = $"{next++}L";
            map[id.Value] = fresh;
            id.Value = fresh;
        }
        foreach (var parent in copy.DescendantsAndSelf().Elements("v").Where(v => (string?)v.Attribute("n") == "IdParent"))
        {
            if (map.TryGetValue(parent.Value, out var mapped))
                parent.Value = mapped;
        }
        Field(copy, "IdParent")!.Value = $"{parentId}L";
        return copy;
    }

    public static long IdOf(XElement element) => long.Parse(Field(element, "Id")!.Value.TrimEnd('L'));

    /// <summary>Moves <paramref name="element"/> into the list of <paramref name="container"/> (its IdParent follows).</summary>
    public static void Reparent(XElement element, XElement container) => Field(element, "IdParent")!.Value = $"{IdOf(container)}L";

    /// <summary>Applies <paramref name="change"/> to the body and returns it with XAE's list typing.</summary>
    public static string Apply(string body, Action<XElement> change)
    {
        var root = GraphicalXml.Parse(body);
        Explicit(root);
        change(root);
        Retype(root);
        CfcBuilder.RebuildTypeList(root);
        return GraphicalXml.Serialize(root);
    }
}
