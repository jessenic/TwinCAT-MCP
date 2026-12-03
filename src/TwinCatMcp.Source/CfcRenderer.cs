using System.Text;
using System.Xml.Linq;
using static TwinCatMcp.Source.ArchiveReader;

namespace TwinCatMcp.Source;

/// <summary>
/// The CFC part of <see cref="GraphicalCodeRenderer"/>: one statement per element in stored order, each with its
/// execution number (<c>// #n</c>). XAE runs CFC elements in the order of the element list; inputs and comments do
/// not run (docs/GRAPHICAL_PROBES.md, section 5).
///
/// <list type="bullet">
/// <item>A value at an input pin is traced through its connection to the element that drives it: an input element
/// gives its text, a function block output <c>inst.Q</c>, an instance-less box with one consumer that runs later is
/// written inline, any other instance-less box gets a statement <c>_bN := ...</c> and is named by it. A cycle is
/// printed as <c>(* feedback, previous cycle *)</c>, so the view grows linearly with the body. A composer or selector is
/// written inline where it is read; when its value is read more than once it gets a statement <c>_bN := ...</c>.</item>
/// <item>Negation and set/reset of a pin are shown where the value is used; on an output pin with no connection they
/// are shown on the box's own line.</item>
/// <item>A box with EnEno has EN as its first input and ENO as its first output (fixtures of 3.1.4024.78 and
/// 3.1.4026.27): the call runs under <c>IF EN THEN ... END_IF</c> and ENO reads as the EN value.</item>
/// <item>An input element with no connection is listed with its text. Connection marks (a source mark with an input
/// pin, a sink mark with an output pin, the same name) pass the value through; their stored type names are not
/// captured from XAE yet, so any element type containing "ConnectionMark" is read this way.</item>
/// </list>
/// </summary>
internal sealed class CfcRenderer
{
    private const string Unconnected = "(* unconnected *)";

    private sealed record Pin(string Id, string Name, XElement Element, Element Owner, int Index, bool Output, bool StoredName = false);

    private sealed class Element(XElement x, string type, int order)
    {
        public XElement X { get; } = x;
        public string Type { get; } = type;
        public int Order { get; } = order;   // 0: does not run (inputs, comments)
        public string Id { get; } = Raw(x, "Id")?.TrimEnd('L') ?? "?";
        public List<Pin> Inputs { get; } = [];
        public List<Pin> Outputs { get; } = [];
        public string BoxType { get; set; } = "?";
        public string? Instance { get; set; }
        public string? Kind { get; set; }
        public bool Inline { get; set; }
        /// <summary>A composer or selector whose value is read more than once: written once as <c>_bN := ...</c> and named by it.</summary>
        public bool Temp { get; set; }
        /// <summary>EnEno is set and the first input is EN: the first input and output are EN and ENO.</summary>
        public bool EnEno { get; set; }
        public Pin? En => EnEno ? Inputs.FirstOrDefault() : null;
        public Pin? Eno => EnEno && Outputs.Count > 0 ? Outputs[0] : null;
        public IEnumerable<Pin> DataInputs => EnEno ? Inputs.Skip(1) : Inputs;
        public IEnumerable<Pin> DataOutputs => EnEno ? Outputs.Skip(1) : Outputs;
        public Pin? Primary => DataOutputs.FirstOrDefault();
    }

    private readonly StringBuilder _output;
    private readonly ArchiveReader _r;
    private readonly List<Element> _elements = [];
    private readonly Dictionary<string, Pin> _outputPins = [];
    private readonly Dictionary<string, Pin> _inputPins = [];
    private readonly Dictionary<string, string> _connections = [];          // destination pin id -> source pin id
    private readonly Dictionary<string, List<string>> _consumers = [];      // source pin id -> destination pin ids
    private readonly HashSet<Element> _marksVisiting = [];
    private readonly List<string> _markers = [];
    private bool _positionalPins;

    private CfcRenderer(StringBuilder output, ArchiveReader reader)
    {
        _output = output;
        _r = reader;
    }

    /// <summary>Writes the view of a CFC body's data object.</summary>
    public static void Write(StringBuilder output, ArchiveReader reader, XElement data)
    {
        var writer = new CfcRenderer(output, reader);
        writer.WriteBody(data);
        if (writer._positionalPins)
            output.AppendLine("// inN/outN: pins with the block's default names, which the project does not store; numbered by position.");
    }

    /// <summary>The element a stored value belongs to, for the NOT RENDERED footer ("element 12").</summary>
    public static string? ElementOf(XElement value)
    {
        foreach (var o in value.Ancestors("o"))
        {
            if (o.Parent is { } list && (string?)list.Attribute("n") == "InnerList" && (string?)list.Parent?.Attribute("n") == "Items"
                && list.Parent?.Parent?.Parent?.Name == "Data")
                return $"element {Raw(o, "Id")?.TrimEnd('L') ?? "?"}";
        }
        return null;
    }

    /// <summary>Whether an element type is a connection mark (source or sink). The stored names are not captured yet.</summary>
    internal static bool IsMark(string type) => type.Contains("ConnectionMark", StringComparison.Ordinal);

    private void WriteBody(XElement root)
    {
        var items = List(Obj(root, "Items"), "InnerList").Where(e => e.Name == "o").ToList();
        if (items.Count == 0)
        {
            _output.AppendLine("(* empty CFC *)");
            return;
        }

        // Elements in stored order; the order number counts the elements that run (not inputs and comments).
        var order = 0;
        foreach (var item in items)
        {
            var type = TypeOf(item);
            if (type == "CFCConnection")
                continue;
            var runs = type is not ("CFCInputElement" or "CFCComment" or "CFCCommentElement");
            var element = new Element(item, type, runs ? ++order : 0);
            _elements.Add(element);
            RegisterPins(element);
        }

        foreach (var connection in items.Where(i => TypeOf(i) == "CFCConnection"))
        {
            var source = _r.Val(connection, "SourcePinId")?.TrimEnd('L');
            var dest = _r.Val(connection, "DestPinId")?.TrimEnd('L');
            if (source is null || dest is null)
                continue;
            if (!_connections.TryAdd(dest, source))
            {
                _markers.Add($"(* WARNING: DOUBLE CONNECTION to pin {dest}: the one from pin {source} is not shown *)");
                continue;
            }
            if (!_consumers.TryGetValue(source, out var list))
                _consumers[source] = list = [];
            list.Add(dest);
        }

        // Instance-less boxes are written inline in their only consumer when that consumer runs later; with several
        // consumers, none, several outputs, EN/ENO, a connection mark as consumer or a consumer that runs first they
        // get a statement _bN.
        foreach (var box in _elements.Where(e => e.Type == "CFCBoxElement" && e.Instance is null))
        {
            var consumers = box.Outputs.SelectMany(p => _consumers.GetValueOrDefault(p.Id) ?? [])
                .Select(dest => _inputPins.GetValueOrDefault(dest)?.Owner).ToList();
            box.Inline = !box.EnEno && box.Outputs.Count == 1 && consumers.Count == 1 && consumers[0] is { } consumer &&
                         consumer.Order > box.Order && !IsMark(consumer.Type);
        }

        // A composer or selector is written inline where it is read. When its value is read more than once (several
        // consumers) it gets a statement _bN instead, so a chain of them is written once per element and the view grows
        // linearly. A selector of a plain variable or instance output stays inline: its value is the member read.
        foreach (var element in _elements.Where(e => e.Type is "CFCComposerElement" or "CFCSelectorElement"))
        {
            var consumers = element.Outputs.Sum(p => (_consumers.GetValueOrDefault(p.Id) ?? []).Count(_inputPins.ContainsKey));
            if (consumers < 2)
                continue;
            if (element.Type == "CFCComposerElement")
            {
                element.Temp = true;
                continue;
            }
            var input = element.Inputs.FirstOrDefault();
            var source = input is not null && _connections.TryGetValue(input.Id, out var sourceId) ? _outputPins.GetValueOrDefault(sourceId) : null;
            element.Temp = source is not null && !(source.Owner.Type == "CFCInputElement" ||
                                                   source.Owner.Type == "CFCBoxElement" && (source.Owner.Instance is not null || !source.Owner.Inline));
        }

        foreach (var marker in _markers)
            _output.AppendLine(marker);

        foreach (var element in _elements)
            WriteElement(element);
    }

    private void RegisterPins(Element element)
    {
        var x = element.X;
        if (element.Type == "CFCBoxElement")
        {
            var texts = List(Obj(x, "Texts"), "InnerList").Select(t => _r.Val(t, "Text") ?? "").ToList();
            var inputs = List(Obj(x, "Inputs"), "InnerList").Where(e => e.Name == "o").ToList();
            var outputs = List(Obj(x, "Outputs"), "InnerList").Where(e => e.Name == "o").ToList();
            element.BoxType = texts.ElementAtOrDefault(inputs.Count + outputs.Count) is { Length: > 0 } t ? t : "?";
            element.Instance = texts.ElementAtOrDefault(inputs.Count + outputs.Count + 1) is { Length: > 0 } i ? i : null;
            element.Kind = _r.Val(x, "KindOfCall");
            for (var k = 0; k < inputs.Count; k++)
                Add(new Pin(PinId(inputs[k]), PinName(texts.ElementAtOrDefault(k), "in", k), inputs[k], element, k, false, !string.IsNullOrEmpty(texts.ElementAtOrDefault(k))));
            for (var k = 0; k < outputs.Count; k++)
                Add(new Pin(PinId(outputs[k]), PinName(texts.ElementAtOrDefault(inputs.Count + k), "out", k), outputs[k], element, k, true, !string.IsNullOrEmpty(texts.ElementAtOrDefault(inputs.Count + k))));
            element.EnEno = _r.Val(x, "EnEno") == "true" && element.Inputs.FirstOrDefault()?.Name == "EN";
            return;
        }

        // A composer builds a structure from its inputs: texts are the member names in input order, then the type. A
        // selector reads members of a structure: texts are the type, then the member names in output order (probe 9,
        // docs/GRAPHICAL_PROBES.md section 11).
        if (element.Type is "CFCComposerElement" or "CFCSelectorElement")
        {
            var texts = List(Obj(x, "Texts"), "InnerList").Select(t => _r.Val(t, "Text") ?? "").ToList();
            var composer = element.Type == "CFCComposerElement";
            element.BoxType = (composer ? texts.LastOrDefault() : texts.FirstOrDefault()) is { Length: > 0 } t ? t : "?";
            var members = composer ? texts.Take(Math.Max(0, texts.Count - 1)).ToList() : texts.Skip(1).ToList();
            int memberIns = 0, memberOuts = 0;
            foreach (var pin in x.Descendants("o").Where(o => TypeOf(o).EndsWith("Pin", StringComparison.Ordinal)))
            {
                var output = TypeOf(pin).Contains("OutputPin", StringComparison.Ordinal);
                var index = output ? memberOuts++ : memberIns++;
                var member = composer == output ? null : members.ElementAtOrDefault(index);
                Add(new Pin(PinId(pin), member is { Length: > 0 } ? member : PinName(null, output ? "out" : "in", index), pin, element, index, output, member is { Length: > 0 }));
            }
            return;
        }

        // Other elements: their pins in document order (an input element has one output pin, an output or return
        // element one input pin; unknown kinds are handled the same way).
        int ins = 0, outs = 0;
        foreach (var pin in x.Descendants("o").Where(o => TypeOf(o).EndsWith("Pin", StringComparison.Ordinal) || TypeOf(o).EndsWith("PinWithSetReset", StringComparison.Ordinal)))
        {
            var output = TypeOf(pin).Contains("OutputPin", StringComparison.Ordinal);
            Add(new Pin(PinId(pin), "", pin, element, output ? outs++ : ins++, output));
        }
    }

    private static string PinId(XElement pin) => Raw(pin, "Id")?.TrimEnd('L') ?? "?";

    private void Add(Pin pin)
    {
        var map = pin.Output ? _outputPins : _inputPins;
        if (!map.TryAdd(pin.Id, pin))
            _markers.Add($"(* WARNING: DUPLICATE PIN ID {pin.Id} in element {pin.Owner.Id}: connections go to the pin of element {map[pin.Id].Owner.Id} *)");
        if (pin.Output) pin.Owner.Outputs.Add(pin);
        else pin.Owner.Inputs.Add(pin);
    }

    private static string PinName(string? stored, string prefix, int index)
        => !string.IsNullOrEmpty(stored) ? stored : $"{prefix}{index + 1}";

    /// <summary>A pin's name as printed; a name the project does not store is numbered by position, and the view says so.</summary>
    private string N(Pin pin)
    {
        if (!pin.StoredName)
            _positionalPins = true;
        return pin.Name;
    }

    private static string Suffix(Element element, string? extra = null)
        => $"  // #{element.Order}{(extra is null ? "" : " " + extra)}";

    private string TextOf(Element element) => _r.Val(Obj(element.X, "Text"), "Text") ?? "";

    private string SetResetMarker(Pin pin)
    {
        var setReset = _r.Val(pin.Element, "SetReset");
        return setReset is null or "None" ? "" : $" (* SetReset {setReset} *)";
    }

    private bool Negated(Pin pin) => _r.Val(pin.Element, "Negated") == "true";

    /// <summary>An output pin feeds an existing input pin; an input pin has a connection.</summary>
    private bool Connected(Pin pin)
        => pin.Output ? _consumers.TryGetValue(pin.Id, out var dests) && dests.Any(_inputPins.ContainsKey) : _connections.ContainsKey(pin.Id);

    /// <summary>Negation and set/reset of a pin, as words; reads both values.</summary>
    private List<string> PinModifiers(Pin pin)
    {
        var parts = new List<string>();
        if (Negated(pin))
            parts.Add("NOT");
        if (_r.Val(pin.Element, "SetReset") is { } setReset and not "None")
            parts.Add("SetReset " + setReset);
        return parts;
    }

    /// <summary>Negation and set/reset of a pin that nothing is connected to, for the line of its element.</summary>
    private string UnconnectedModifiers(IEnumerable<Pin> pins)
    {
        var marks = new StringBuilder();
        foreach (var pin in pins)
        {
            if (Connected(pin))
                continue;
            var parts = PinModifiers(pin);
            if (parts.Count > 0)
                marks.Append($" (* {(pin.Output ? "output" : "input")} {(pin.Name.Length > 0 ? N(pin) + " " : "")}{string.Join(", ", parts)}, not connected *)");
        }
        return marks.ToString();
    }

    /// <summary>The value at an input pin, through its connection; negation and set/reset of the input pin are not applied.</summary>
    private string Source(string destPin, HashSet<Element> visiting)
    {
        if (!_connections.TryGetValue(destPin, out var sourceId))
            return Unconnected;
        if (!_outputPins.TryGetValue(sourceId, out var source))
            return $"(* dangling connection from pin {sourceId} *)";

        var owner = source.Owner;
        string value;
        switch (owner.Type)
        {
            case "CFCInputElement":
                value = TextOf(owner) is { Length: > 0 } text ? text : "?";
                break;
            case "CFCBoxElement" when owner.EnEno && source == owner.Eno:
                // ENO is TRUE when the box ran, which is the EN value.
                value = $"{EnValue(owner, visiting)} (* ENO of {owner.Instance ?? "_b" + owner.Id} *)";
                break;
            case "CFCBoxElement" when owner.Instance is not null:
                value = $"{owner.Instance}.{N(source)}";
                break;
            case "CFCBoxElement" when owner.Inline:
                if (!visiting.Add(owner))
                {
                    value = $"_b{owner.Id} (* feedback, previous cycle *)";
                    break;
                }
                value = BoxCall(owner, visiting, bindOutputs: false);
                visiting.Remove(owner);
                break;
            case "CFCBoxElement":
                value = TempName(owner, source);
                if (visiting.Contains(owner))
                    value += " (* feedback, previous cycle *)";
                break;
            case var type when IsMark(type):
                value = ThroughMark(owner, visiting);
                break;
            case "CFCComposerElement" when owner.Temp:
                value = $"_b{owner.Id}" + (visiting.Contains(owner) ? " (* feedback, previous cycle *)" : "");
                break;
            case "CFCSelectorElement" when owner.Temp:
                value = $"_b{owner.Id}.{N(source)}" + (visiting.Contains(owner) ? " (* feedback, previous cycle *)" : "");
                break;
            case "CFCComposerElement":
                if (!visiting.Add(owner))
                {
                    value = $"_b{owner.Id} (* feedback, previous cycle *)";
                    break;
                }
                value = Composed(owner, visiting);
                visiting.Remove(owner);
                break;
            case "CFCSelectorElement":
                if (!visiting.Add(owner))
                {
                    value = $"_b{owner.Id} (* feedback, previous cycle *)";
                    break;
                }
                value = Selected(owner, source, visiting);
                visiting.Remove(owner);
                break;
            default:
                var label = TextOf(owner);
                value = $"(* from {owner.Type}{(label.Length > 0 ? " " + label : "")} {owner.Id} *)";
                break;
        }
        var shown = Negated(source) ? $"NOT ({value})" : value;
        return shown + SetResetMarker(source);
    }

    /// <summary>The value a sink mark passes on: the input of the source mark with the same name.</summary>
    private string ThroughMark(Element sink, HashSet<Element> visiting)
    {
        var name = TextOf(sink);
        var sources = _elements.Where(e => IsMark(e.Type) && e.Inputs.Count > 0 && e.Outputs.Count == 0 &&
                                           string.Equals(Raw(Obj(e.X, "Text"), "Text"), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sources.Count == 0)
            return $"(* connection mark {name}: no source mark with this name *)";
        if (!_marksVisiting.Add(sink))
            return $"(* connection mark {name}: loop *)";
        var value = Argument(sources[0].Inputs[0], visiting);
        _marksVisiting.Remove(sink);
        return sources.Count > 1 ? $"{value} (* {sources.Count} source marks named {name}; the first is shown *)" : value;
    }

    /// <summary>A composer as a structure value: the type with each member and what feeds it.</summary>
    private string Composed(Element composer, HashSet<Element> visiting)
        => $"{composer.BoxType}({string.Join(", ", composer.Inputs.Select(p => $"{N(p)} := {Argument(p, visiting)}"))})";

    /// <summary>A selector output: the member of the structure at the selector's input.</summary>
    private string Selected(Element selector, Pin output, HashSet<Element> visiting)
    {
        var structure = selector.Inputs.FirstOrDefault() is { } input ? Argument(input, visiting) : Unconnected;
        var simple = System.Text.RegularExpressions.Regex.IsMatch(structure, @"^[A-Za-z_][\w.\[\]]*$");
        return $"{(simple ? structure : "(" + structure + ")")}.{N(output)}";
    }

    private string EnValue(Element box, HashSet<Element> visiting)
        => box.En is { } en && Connected(en) ? Argument(en, visiting) : "TRUE";

    private string TempName(Element box, Pin output)
        => output == box.Primary ? $"_b{box.Id}" : $"_b{box.Id}_{N(output)}";

    private string Argument(Pin input, HashSet<Element> visiting)
    {
        var value = Source(input.Id, visiting);
        return (Negated(input) ? $"NOT ({value})" : value) + SetResetMarker(input);
    }

    /// <summary>An instance-less box as an expression; with <paramref name="bindOutputs"/> its extra outputs are bound to temporaries.</summary>
    private string BoxCall(Element box, HashSet<Element> visiting, bool bindOutputs)
    {
        var inputs = box.DataInputs.ToList();
        var outputs = box.DataOutputs.ToList();
        var args = inputs.Select(p => Argument(p, visiting)).ToList();
        // Pin names stored on an instance-less box are shown: the call is written with named inputs.
        var call = inputs.Any(p => p.StoredName)
            ? $"{box.BoxType}({string.Join(", ", inputs.Select((p, i) => $"{N(p)} := {args[i]}"))})"
            : OperatorLike(box.BoxType, args);
        if (bindOutputs && outputs.Count > 1)
            call = $"{box.BoxType}({string.Join(", ", inputs.Select((p, i) => p.StoredName ? $"{p.Name} := {args[i]}" : args[i]).Concat(outputs.Skip(1).Select(o => $"{N(o)} => {TempName(box, o)}")))})";
        if (outputs.FirstOrDefault() is { StoredName: true } first && !first.Name.Equals(box.BoxType, StringComparison.OrdinalIgnoreCase))
            call += $" (* output {first.Name} *)";
        return call;
    }

    private void WriteElement(Element element)
    {
        var x = element.X;
        switch (element.Type)
        {
            case "CFCInputElement":
            {
                // Connected inputs are read where they are used; an input nothing reads is still listed.
                if (element.Outputs.Count == 0 || element.Outputs.All(p => !Connected(p)))
                {
                    var modifiers = element.Outputs.SelectMany(PinModifiers).ToList();
                    var dangling = element.Outputs.SelectMany(p => _consumers.GetValueOrDefault(p.Id) ?? []).ToList();
                    var state = dangling.Count > 0 ? $"its connection goes to pin {string.Join(", ", dangling)}, which does not exist" : "not connected";
                    _output.AppendLine($"(* input {(TextOf(element) is { Length: > 0 } t ? t : "?")}, {state}{(modifiers.Count > 0 ? ", " + string.Join(", ", modifiers) : "")} *)");
                }
                break;
            }
            case "CFCBoxElement":
                WriteBox(element);
                break;
            case "CFCOutputElement":
            {
                var target = TextOf(element) is { Length: > 0 } t ? t : "?";
                if (element.Inputs.FirstOrDefault() is not { } pin)
                {
                    _output.AppendLine($"{target} := (* no input pin *);{Suffix(element)}");
                    break;
                }
                var value = Source(pin.Id, []);
                if (Negated(pin))
                    value = $"NOT ({value})";
                var setReset = _r.Val(pin.Element, "SetReset");
                var line = setReset switch
                {
                    null or "None" => $"{target} := {value};",
                    "Set" => $"{target} S= {value};",
                    "Reset" => $"{target} R= {value};",
                    _ => $"{target} := {value}; (* SetReset {setReset} *)",
                };
                _output.AppendLine(line + Suffix(element));
                break;
            }
            case "CFCComment" or "CFCCommentElement":
            {
                var textValue = x.Descendants("v").FirstOrDefault(v => (string?)v.Attribute("n") == "Text");
                _r.Mark(textValue);
                Comment(textValue is null ? null : Unquote(textValue.Value));
                break;
            }
            case "CFCReturnElement":
            {
                var condition = element.Inputs.FirstOrDefault() is { } pin ? Argument(pin, []) : null;
                var text = TextOf(element);
                var extra = text is "" or "RETURN" ? "" : $" (* text {text} *)";
                _output.AppendLine((condition is null or Unconnected ? "RETURN;" : $"IF {condition} THEN RETURN; END_IF") + extra + Suffix(element));
                break;
            }
            case "CFCJumpElement":
            {
                // Stored shape captured from XAE 3.1.4024.78 and 3.1.4026.27 (docs/GRAPHICAL_PROBES.md, section 6).
                var label = TextOf(element) is { Length: > 0 } l ? l : "?";
                var condition = element.Inputs.FirstOrDefault() is { } pin ? Argument(pin, []) : null;
                _output.AppendLine((condition is null or Unconnected ? $"JMP {label};" : $"IF {condition} THEN JMP {label}; END_IF") + Suffix(element));
                break;
            }
            case "CFCLabelElement":
            {
                var label = TextOf(element) is { Length: > 0 } l ? l : "?";
                _output.AppendLine($"{label}:{Suffix(element)}");
                break;
            }
            case "CFCComposerElement" or "CFCSelectorElement" when element.Temp:
            {
                var value = element.Type == "CFCComposerElement"
                    ? Composed(element, [element])
                    : element.Inputs.FirstOrDefault() is { } input ? Argument(input, [element]) : Unconnected;
                _output.AppendLine($"_b{element.Id} := {value};{Suffix(element, element.Type == "CFCComposerElement" ? "composer" : "selector")}");
                break;
            }
            case "CFCComposerElement" or "CFCSelectorElement":
            {
                // The value is shown where it is read; a composer or selector nothing reads is still listed.
                if (element.Outputs.All(p => !Connected(p)))
                {
                    var what = element.Type == "CFCComposerElement"
                        ? $"composer {Composed(element, [element])}"
                        : $"selector {element.BoxType} of {(element.Inputs.FirstOrDefault() is { } input ? Argument(input, [element]) : Unconnected)}";
                    _output.AppendLine($"(* {what}, output not connected *){Suffix(element)}");
                }
                break;
            }
            case var type when IsMark(type) && element.Outputs.Count == 0 && element.Inputs.Count > 0:
            {
                var name = TextOf(element);
                _output.AppendLine($"(* connection mark {name} = {Argument(element.Inputs[0], [])} *){Suffix(element)}");
                break;
            }
            case var type when IsMark(type) && element.Outputs.Count > 0:
            {
                var name = TextOf(element);
                if (element.Outputs.All(p => !Connected(p)))
                    _output.AppendLine($"(* connection mark {name}, output not connected{UnconnectedModifiers(element.Outputs)} *){Suffix(element)}");
                break;
            }
            default:
            {
                var text = TextOf(element);
                var inputs = element.Inputs.Select(p => Argument(p, [])).ToList();
                _output.AppendLine($"(* unrendered {element.Type}{(string.IsNullOrEmpty(text) ? "" : " " + text)}{(inputs.Count > 0 ? " from " + string.Join(", ", inputs) : "")}" +
                                   $"{UnconnectedModifiers(element.Outputs)} *){Suffix(element)}");
                break;
            }
        }
    }

    private void WriteBox(Element element)
    {
        var x = element.X;
        var notes = "";
        if (_r.Val(x, "EnEno") is "true" && !element.EnEno)
            notes += $" (* EnEno is set, but the first input is {(element.Inputs.FirstOrDefault()?.Name ?? "missing")}, not EN *)";
        if (element.EnEno && element.Eno is { } eno && eno.Name != "ENO")
            notes += $" (* EnEno is set, but the first output is {eno.Name}, not ENO *)";
        var kindKnown = element.Kind switch
        {
            // None: what XAE stores for an operator imported from PLCopen (the cfc-elements fixture).
            null or "FunctionBlock" or "Operator" or "None" => true,
            "Function" => element.Instance is null,
            _ => false,
        };
        if (!kindKnown)
            notes += $" (* KindOfCall {element.Kind} *)";
        var visiting = new HashSet<Element> { element };
        var outputMarks = UnconnectedModifiers(element.Outputs);
        string statement;
        if (element.Instance is not null)
        {
            // Unconnected inputs are left out of calls, as an FB keeps its previous input value.
            var args = element.DataInputs.Where(Connected).Select(p => $"{N(p)} := {Argument(p, visiting)}");
            statement = $"{element.Instance}({string.Join(", ", args)});";
        }
        else if (!element.Inline)
        {
            statement = $"_b{element.Id} := {BoxCall(element, visiting, bindOutputs: true)};";
        }
        else
        {
            if (notes.Length > 0 || outputMarks.Length > 0)
                _output.AppendLine($"(* box {element.BoxType} {element.Id}, written in its consumer:{outputMarks}{notes} *){Suffix(element)}");
            return;
        }

        if (element.EnEno)
        {
            var en = element.En!;
            statement = Connected(en) || Negated(en)
                ? $"IF {Argument(en, visiting)} THEN {statement} END_IF;"
                : statement + " (* EN not connected *)";
        }
        _output.AppendLine($"{statement}{outputMarks}{notes}{Suffix(element, element.Instance is null ? null : element.BoxType)}");
    }

    private void Comment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        foreach (var line in text.Replace("\r", "").Split('\n'))
            _output.AppendLine($"// {line}");
    }

    private static string OperatorLike(string type, List<string> args) => type.ToUpperInvariant() switch
    {
        "AND" when args.Count > 1 => "(" + string.Join(" AND ", args.Select(StAtom.Operand)) + ")",
        "OR" when args.Count > 1 => "(" + string.Join(" OR ", args.Select(StAtom.Operand)) + ")",
        "XOR" when args.Count > 1 => "(" + string.Join(" XOR ", args.Select(StAtom.Operand)) + ")",
        "ADD" when args.Count > 1 => "(" + string.Join(" + ", args.Select(StAtom.Operand)) + ")",
        "MUL" when args.Count > 1 => "(" + string.Join(" * ", args.Select(StAtom.Operand)) + ")",
        "MOVE" when args.Count == 1 => args[0],
        "NOT" when args.Count == 1 => $"NOT ({args[0]})",
        _ => $"{type}({string.Join(", ", args)})",
    };
}
