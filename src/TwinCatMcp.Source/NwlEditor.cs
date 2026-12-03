using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// One semantic operation on an FBD/LD body (edit_plc_network_elements). The server finds the element, changes
/// the parsed model and writes the stored forms itself. Elements are named by their Id (from
/// read_plc_object_code listElements=true), networks by their Id (Body.Networks[].Id).
/// </summary>
public sealed record NwlElementOperation(
    [property: Description("rename_operand, set_operand_text, set_pin_modifier, set_coil_kind, set_network_title, set_network_comment, set_network_label, " +
        "set_network_commented_out, move_network, duplicate_network, delete_network, add_operator_input, append_coil, add_fb_call or change_fb_type.")]
    string Operation,
    [property: Description("The network's Id (Body.Networks[].Id). Needed by the network operations; optional for element operations (it then limits the search).")]
    string? NetworkId = null,
    [property: Description("With networkId: the network's Hash from the read. A different hash is a conflict and nothing is written.")]
    string? ExpectedNetworkHash = null,
    [property: Description("The network's 1-based number, title or label ('#3' is always position 3), instead of networkId.")]
    string? Network = null,
    [property: Description("The element's Id (from listElements): an operand, coil, box or assignment.")]
    string? ElementId = null,
    [property: Description("rename_operand across the body or network: the variable name to replace (also as the start of a path: old.member, old[1]).")]
    string? OldName = null,
    [property: Description("rename_operand: the new variable name.")]
    string? NewName = null,
    [property: Description("set_operand_text: the operand text (variable, path or literal). set_network_title/comment/label: the new text. add_operator_input, append_coil: the operand.")]
    string? Text = null,
    [property: Description("The type to cache in Operand.Type when the server cannot tell it from the declarations (rename_operand, set_operand_text, add_operator_input, append_coil).")]
    string? Type = null,
    [property: Description("set_pin_modifier: the 1-based input pin of the box (EN counts when the box has EN). add_operator_input: the 1-based position of the new input (default: last).")]
    int? Pin = null,
    [property: Description("set_pin_modifier: the pin's name (IN, PT, ...) instead of pin.")]
    string? PinName = null,
    [property: Description("set_pin_modifier: none, negated, rising or falling.")]
    string? Modifier = null,
    [property: Description("set_coil_kind, append_coil: assign, negated, set or reset.")]
    string? Kind = null,
    [property: Description("set_network_commented_out: true to comment the network out, false to make it run again.")]
    bool? CommentedOut = null,
    [property: Description("set_network_label: also rename the jumps that go to the old label. Without it a label that a jump uses is not renamed.")]
    bool? UpdateJumps = null,
    [property: Description("move_network, duplicate_network, add_fb_call: the 1-based position the network gets (default: last; for duplicate_network right after the original).")]
    int? Position = null,
    [property: Description("add_fb_call, change_fb_type: the function block type.")]
    string? BoxType = null,
    [property: Description("add_fb_call: the declared instance variable.")]
    string? Instance = null,
    [property: Description("add_fb_call, change_fb_type: input pin name to operand text (variable or literal).")]
    Dictionary<string, string>? Inputs = null,
    [property: Description("add_fb_call, change_fb_type: output pin name to the variable that stores it.")]
    Dictionary<string, string>? Outputs = null,
    [property: Description("Library function blocks the server cannot read: the input pins in order, as NAME or NAME:TYPE. The result marks them unchecked.")]
    string[]? InputPins = null,
    [property: Description("Library function blocks the server cannot read: the output pins in order, as NAME or NAME:TYPE.")]
    string[]? OutputPins = null,
    [property: Description("add_fb_call: the title of the new network.")]
    string? Title = null);

/// <summary>What the editor did.</summary>
/// <param name="Body">The new body.</param>
/// <param name="Notes">One line per change (elements added with their Ids, caches updated, jumps renamed).</param>
/// <param name="Unchecked">Pins the server took from the caller without a declaration to check them against.</param>
/// <param name="Scope">The network a single operation changed, so the write checks match old and new networks by the operation.</param>
public sealed record NwlEditResult(string Body, IReadOnlyList<string> Notes, IReadOnlyList<string> Unchecked, GraphicalEditScope? Scope);

/// <summary>
/// Semantic edits of an FBD/LD (NWL) body (hardening plan, section 6). The caller names an element by its Id and
/// says what to change; the server edits the parsed archive, keeps the body's invariants (unique Ids, demux
/// VarIds, list typing, InputFlags in step with the inputs, cached types consistent with the declarations) and
/// returns the new body. The write tools then run the same pipeline as every other graphical write.
///
/// Encodings follow what XAE writes (docs/GRAPHICAL_PROBES.md, section 1): a pin modifier goes on the item that
/// feeds the pin (the operand's Flags, or the feeding box's node Flags), and the box's InputFlags entry stays 0.
/// XAE never refills Operand.Type, so a change that would leave a cached type wrong is refused unless the type is
/// known from the declarations or given.
/// </summary>
public static class NwlEditor
{
    public static readonly IReadOnlyList<string> Operations =
    [
        "rename_operand", "set_operand_text", "set_pin_modifier", "set_coil_kind", "set_network_title", "set_network_comment", "set_network_label",
        "set_network_commented_out", "move_network", "duplicate_network", "delete_network", "add_operator_input", "append_coil", "add_fb_call", "change_fb_type",
    ];

    private static readonly HashSet<string> NetworkOperations = ["move_network", "duplicate_network", "delete_network", "set_network_title", "set_network_comment",
        "set_network_label", "set_network_commented_out"];

    /// <summary>Operator call types whose boxes take more inputs (the editor's "add input").</summary>
    private static readonly HashSet<string> ExtensibleOperators = new(StringComparer.Ordinal)
        { "And", "Or", "Xor", "Add", "Plus", "Mul", "Times", "Max", "Min", "Mux" };

    private static readonly Regex VariablePath = new(@"^[A-Za-z_][A-Za-z0-9_]*(\[[^\]]+\])*(\.[A-Za-z_][A-Za-z0-9_]*(\[[^\]]+\])*)*$", RegexOptions.CultureInvariant);
    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    private const long MaxCheckedId = 1_000_000_000;

    /// <summary>Checks the arguments of the operations before anything is read.</summary>
    public static IReadOnlyList<NwlElementOperation> Normalize(IReadOnlyList<NwlElementOperation>? operations)
    {
        if (operations is null || operations.Count == 0)
            throw new ArgumentException("operations is empty.");
        if (operations.Count > 50)
            throw new ArgumentException("At most 50 operations go in one edit.");
        var result = new List<NwlElementOperation>();
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            var name = op.Operation?.Trim().ToLowerInvariant() ?? "";
            var where = $"operations[{i}] ({name})";
            if (!Operations.Contains(name))
                throw new ArgumentException($"operations[{i}]: operation must be one of {string.Join(", ", Operations)}.");
            if (string.IsNullOrWhiteSpace(op.NetworkId) && !string.IsNullOrWhiteSpace(op.ExpectedNetworkHash))
                throw new ArgumentException($"{where}: expectedNetworkHash needs networkId.");
            var hasNetwork = !string.IsNullOrWhiteSpace(op.NetworkId) || !string.IsNullOrWhiteSpace(op.Network);
            var hasElement = !string.IsNullOrWhiteSpace(op.ElementId);
            switch (name)
            {
                case "rename_operand":
                    Need(op.NewName, "newName");
                    if (!hasElement)
                        Need(op.OldName, "oldName (or elementId)");
                    break;
                case "set_operand_text":
                    Need(op.ElementId, "elementId");
                    Need(op.Text, "text");
                    break;
                case "set_pin_modifier":
                    Need(op.ElementId, "elementId (the box)");
                    Need(op.Modifier, "modifier");
                    if (op.Pin is null && string.IsNullOrWhiteSpace(op.PinName))
                        throw new ArgumentException($"{where}: give pin (1-based) or pinName.");
                    _ = ParseModifier(op.Modifier!, where);
                    break;
                case "set_coil_kind":
                    Need(op.ElementId, "elementId (the coil)");
                    Need(op.Kind, "kind");
                    _ = ParseCoilKind(op.Kind!, where);
                    break;
                case "set_network_title" or "set_network_comment" or "set_network_label":
                    if (op.Text is null)
                        throw new ArgumentException($"{where}: needs text (an empty text clears it).");
                    break;
                case "set_network_commented_out":
                    if (op.CommentedOut is null)
                        throw new ArgumentException($"{where}: needs commentedOut (true or false).");
                    break;
                case "move_network":
                    if (op.Position is null)
                        throw new ArgumentException($"{where}: needs position.");
                    break;
                case "add_operator_input":
                    Need(op.ElementId, "elementId (the box)");
                    Need(op.Text, "text (the operand)");
                    break;
                case "append_coil":
                    Need(op.Text, "text (the variable)");
                    if (!hasNetwork && !hasElement)
                        throw new ArgumentException($"{where}: give networkId (or network) or elementId of the assignment.");
                    if (op.Kind is not null)
                        _ = ParseCoilKind(op.Kind, where);
                    break;
                case "add_fb_call":
                    Need(op.BoxType, "boxType");
                    Need(op.Instance, "instance");
                    break;
                case "change_fb_type":
                    Need(op.ElementId, "elementId (the box)");
                    Need(op.BoxType, "boxType");
                    break;
            }
            if (NetworkOperations.Contains(name) && !hasNetwork)
                throw new ArgumentException($"{where}: needs networkId (recommended) or network.");
            if (op.Position is < 0)
                throw new ArgumentException($"{where}: position is 1-based.");
            result.Add(op with { Operation = name });

            void Need(string? value, string what)
            {
                if (string.IsNullOrWhiteSpace(value))
                    throw new ArgumentException($"{where}: needs {what}.");
            }
        }
        return result;
    }

    /// <summary>Applies the operations in order and returns the new body.</summary>
    /// <param name="build">The TwinCAT build the body is for (4024, 4026); null when unknown. It changes only what the notes say.</param>
    public static NwlEditResult Apply(string body, IReadOnlyList<NwlElementOperation> operations, PlcSymbolContext? symbols = null, int? build = null)
    {
        if (!NwlNetworks.IsNwl(body))
            throw new ArgumentException($"The body is not FBD/LD (it is {GraphicalCodeRenderer.LanguageOf(body) ?? "ST"}); element operations work on FBD/LD only.");
        var state = new State(GraphicalXml.Parse(body), symbols ?? PlcSymbolContext.Empty, build);
        GraphicalEditScope? scope = null;
        for (var i = 0; i < operations.Count; i++)
        {
            state.Where = $"operations[{i}] ({operations[i].Operation})";
            var opScope = state.Run(operations[i]);
            if (operations.Count == 1)
                scope = opScope;
        }
        return new NwlEditResult(GraphicalXml.Serialize(state.Root), state.Notes, state.Unchecked, scope);
    }

    // ---- element list for reads ---------------------------------------------------------------------------

    /// <summary>
    /// The elements of a network (or of every network) with the Ids the operations take: assignments, coils, boxes,
    /// box inputs and outputs, operands. <paramref name="selector"/> is a number, title, label or '#n'; null lists all.
    /// </summary>
    public static IReadOnlyList<NwlElementInfo> ListElements(string body, string? selector = null, int max = 2000)
    {
        var root = GraphicalXml.Parse(body);
        var networks = NetworkList(root).Elements("o").ToList();
        var only = string.IsNullOrWhiteSpace(selector) ? (int?)null : NwlNetworks.ResolveIndex(body, selector);
        var result = new List<NwlElementInfo>();
        for (var i = 0; i < networks.Count && result.Count < max; i++)
        {
            if (only is { } k && k != i + 1)
                continue;
            var networkId = NwlNetworks.NormalizeId(FieldValue(networks[i], "Id"));
            foreach (var item in List(networks[i], "NetworkItems").Where(e => e.Name == "o"))
                Describe(item, i + 1, networkId, null, result);
        }
        return result.Take(max).ToList();
    }

    private static void Describe(XElement node, int network, string? networkId, string? role, List<NwlElementInfo> result)
    {
        var type = TypeOf(node);
        var id = IdText(node);
        switch (type)
        {
            case "BoxTreeAssign":
            {
                var targets = List(Field(node, "OutputItems"), "OutputItems").Where(e => e.Name == "o").ToList();
                result.Add(new NwlElementInfo(network, networkId, id, "assignment", null,
                    $"stores to {string.Join(", ", targets.Select(t => Name(t) is { Length: > 0 } n ? n : "<open>"))}{FlagText(FlagsOf(node), "value")}{(role is null ? "" : $"; {role}")}"));
                foreach (var target in targets)
                    result.Add(new NwlElementInfo(network, networkId, IdText(target), CoilKindText(FlagsOf(target)), Name(target), $"target of assignment {id}"));
                if (Field(node, "RValue") is { Name.LocalName: "o" } value)
                    Describe(value, network, networkId, $"value of assignment {id}", result);
                break;
            }
            case "BoxTreeBox":
            {
                var boxType = Unquote(FieldValue(node, "BoxType"));
                var instance = Unquote(FieldValue(Field(node, "Instance"), "Operand"));
                var inputs = List(node, "InputItems").ToList();
                var names = List(Field(node, "InputParam"), "Names").Select(ValueOf).ToList();
                var outputNames = List(Field(node, "OutputParam"), "Names").Select(ValueOf).ToList();
                result.Add(new NwlElementInfo(network, networkId, id, "box", boxType + (instance.Length > 0 ? " " + instance : ""),
                    $"CallType {FieldValue(node, "CallType")}, {inputs.Count} input(s){(names.Count > 0 ? $" ({string.Join(", ", names)})" : "")}" +
                    $"{(outputNames.Any(n => n.Length > 0) ? $", outputs {string.Join(", ", outputNames)}" : "")}{FlagText(FlagsOf(node), "output")}{(role is null ? "" : $"; {role}")}"));
                if (Field(node, "Instance") is { Name.LocalName: "o" } inst && instance.Length > 0)
                    result.Add(new NwlElementInfo(network, networkId, IdText(inst), "instance", instance, $"instance of box {id}"));
                var flagList = Field(node, "InputFlags") is { Name.LocalName: "l2" } l ? l.Elements().ToList() : [];
                for (var p = 0; p < inputs.Count; p++)
                {
                    var pin = $"input {p + 1}{(p < names.Count && names[p].Length > 0 ? $" ({names[p]})" : "")} of box {id}" +
                              (p < flagList.Count && FlagsValue(flagList[p]) is var slot and not 0 ? $"{FlagText(slot, "pin")} (InputFlags)" : "");
                    if (inputs[p].Name == "o")
                        Describe(inputs[p], network, networkId, pin, result);
                }
                var outputs = List(Field(node, "OutputItems"), "OutputItems").ToList();
                for (var k = 0; k < outputs.Count; k++)
                {
                    if (outputs[k].Name != "o")
                        continue;
                    var outName = k < outputNames.Count ? outputNames[k] : "";
                    result.Add(new NwlElementInfo(network, networkId, IdText(outputs[k]), "output", Name(outputs[k]),
                        $"output {k + 1}{(outName.Length > 0 ? $" ({outName})" : "")} of box {id}{FlagText(FlagsOf(outputs[k]), "store")}"));
                }
                break;
            }
            case "BoxTreeOperand":
            {
                var operand = Field(node, "Operand");
                result.Add(new NwlElementInfo(network, networkId, IdText(operand ?? node), "operand", Name(operand),
                    $"{role ?? "operand"}{FlagText(FlagsOf(operand), "operand")}; tree node {id}"));
                break;
            }
            case "BoxTreeParallel":
                result.Add(new NwlElementInfo(network, networkId, id, "parallel", null, $"parallel branches{(role is null ? "" : $"; {role}")}"));
                foreach (var tree in List(node, "Trees").Where(e => e.Name == "o"))
                    Describe(tree, network, networkId, $"branch of {id}", result);
                break;
            case "BoxTreeDemux":
                result.Add(new NwlElementInfo(network, networkId, id, "rung-condition", FieldValue(node, "VarId"),
                    Field(node, "Input") is { Name.LocalName: "o" } ? "shared rung condition (definition)" : "shared rung condition (use)"));
                if (Field(node, "Input") is { Name.LocalName: "o" } input)
                    Describe(input, network, networkId, $"input of rung condition {id}", result);
                break;
            case "BoxTreeTerminator":
                result.Add(new NwlElementInfo(network, networkId, id, "open", null, role ?? "open pin"));
                break;
            default:
                result.Add(new NwlElementInfo(network, networkId, id, type ?? "?", null, role ?? ""));
                break;
        }

        static string? Name(XElement? operand) => operand is null ? null : Unquote(FieldValue(operand, "Operand"));
    }

    private static string CoilKindText(int flags)
    {
        if ((flags & NwlFlags.Jump) != 0 && (flags & NwlFlags.Return) == 0) return "jump";
        if ((flags & NwlFlags.Return) != 0) return "return";
        return (flags & NwlFlags.ModifierMask) switch
        {
            NwlFlags.Negated => "coil (negated)",
            NwlFlags.Set => "coil (set)",
            NwlFlags.Reset => "coil (reset)",
            _ => "coil",
        };
    }

    private static string FlagText(int flags, string what)
    {
        if (flags == 0)
            return "";
        var parts = new List<string>();
        switch (flags & NwlFlags.ModifierMask)
        {
            case NwlFlags.Negated: parts.Add("negated"); break;
            case NwlFlags.Set: parts.Add("set"); break;
            case NwlFlags.Reset: parts.Add("reset"); break;
        }
        if ((flags & NwlFlags.RisingEdgeBit) != 0) parts.Add("rising edge");
        if ((flags & NwlFlags.FallingEdgeBit) != 0) parts.Add("falling edge");
        return parts.Count == 0 ? $", flags {flags}" : $", {string.Join(" + ", parts)}";
    }

    // ---- the operations -----------------------------------------------------------------------------------

    private sealed class State(XElement root, PlcSymbolContext symbols, int? build)
    {
        public XElement Root { get; } = root;
        public int? Build { get; } = build;
        public PlcSymbolContext Symbols { get; } = symbols;
        public List<string> Notes { get; } = [];
        public List<string> Unchecked { get; } = [];
        public string Where { get; set; } = "";
        private long _nextId = -1;

        public XElement Data => Root.Element("XmlArchive")?.Element("Data")?.Element("o") ?? throw new FormatException("The NWL body has no XmlArchive/Data/o.");
        public XElement ListElement => NetworkList(Root);
        public List<XElement> Networks => ListElement.Elements("o").ToList();

        /// <summary>The body is LD (DefaultViewMode), not FBD.</summary>
        public bool IsLd => string.Equals(Unquote(FieldValue(Data, "DefaultViewMode")).Trim(), "Ld", StringComparison.OrdinalIgnoreCase);

        public ArgumentException Error(string message) => new($"{Where}: {message}");

        public long NewId()
        {
            if (_nextId < 0)
            {
                long max = 0;
                foreach (var v in Root.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id"))
                {
                    if (TryParseId(ValueOf(v), out var id) && id >= 1 && id <= MaxCheckedId)
                        max = Math.Max(max, id);
                }
                _nextId = max + 1;
            }
            return _nextId++;
        }

        public GraphicalEditScope? Run(NwlElementOperation op) => op.Operation switch
        {
            "rename_operand" => RenameOperand(op),
            "set_operand_text" => SetOperandText(op),
            "set_pin_modifier" => SetPinModifier(op),
            "set_coil_kind" => SetCoilKind(op),
            "set_network_title" => SetNetworkText(op, "Title"),
            "set_network_comment" => SetNetworkText(op, "Comment"),
            "set_network_label" => SetNetworkLabel(op),
            "set_network_commented_out" => SetCommentedOut(op),
            "move_network" => MoveNetwork(op),
            "duplicate_network" => DuplicateNetwork(op),
            "delete_network" => DeleteNetwork(op),
            "add_operator_input" => AddOperatorInput(op),
            "append_coil" => AppendCoil(op),
            "add_fb_call" => AddFbCall(op),
            "change_fb_type" => ChangeFbType(op),
            _ => throw Error("unknown operation."),
        };

        // ---- finding things ----

        /// <summary>The 1-based number of the network the operation names, or null when it names none.</summary>
        public int? NetworkIndex(NwlElementOperation op, bool required)
        {
            var networks = Networks;
            if (!string.IsNullOrWhiteSpace(op.NetworkId))
            {
                var wanted = NwlNetworks.NormalizeId(op.NetworkId);
                var matches = networks.Select((n, i) => (Id: NwlNetworks.NormalizeId(FieldValue(n, "Id")), Index: i + 1)).Where(x => x.Id == wanted).ToList();
                return matches.Count switch
                {
                    1 => matches[0].Index,
                    0 => throw Error($"no network has the Id '{op.NetworkId}'."),
                    _ => throw Error($"{matches.Count} networks have the Id '{op.NetworkId}'; name the network by its number instead."),
                };
            }
            if (!string.IsNullOrWhiteSpace(op.Network))
                return NwlNetworks.ResolveIndex(GraphicalXml.Serialize(Root), op.Network);
            return required ? throw Error("name the network by networkId or network.") : null;
        }

        public XElement NetworkOf(XElement element)
        {
            for (var e = element; e is not null; e = e.Parent)
            {
                if (e.Parent == ListElement)
                    return e;
            }
            throw Error("the element is not inside a network.");
        }

        public int NumberOf(XElement network) => Networks.IndexOf(network) + 1;

        /// <summary>The object whose own Id is <paramref name="id"/>, inside the named network or anywhere in the body.</summary>
        public XElement Element(NwlElementOperation op)
        {
            var wanted = NwlNetworks.NormalizeId(op.ElementId);
            var networkIndex = NetworkIndex(op, required: false);
            IEnumerable<XElement> scope = networkIndex is { } n ? [Networks[n - 1]] : Networks;
            var matches = scope.SelectMany(net => net.Descendants("o"))
                .Where(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && NwlNetworks.NormalizeId(ValueOf(v)) == wanted))
                .ToList();
            return matches.Count switch
            {
                1 => matches[0],
                0 => throw Error($"no element has the Id '{op.ElementId}'{(networkIndex is { } k ? $" in network {k}" : "")}. read_plc_object_code with listElements=true lists the Ids."),
                _ => throw Error($"{matches.Count} elements have the Id '{op.ElementId}'; give networkId to say which network."),
            };
        }

        /// <summary>The Operand object an element Id names: an Operand, the operand of a BoxTreeOperand, or a box's instance.</summary>
        public XElement OperandOf(XElement element)
        {
            switch (TypeOf(element))
            {
                case "Operand":
                    return element;
                case "BoxTreeOperand" when Field(element, "Operand") is { Name.LocalName: "o" } operand:
                    return operand;
                default:
                    throw Error($"element {IdText(element)} is a {TypeOf(element)}, not an operand.");
            }
        }

        public XElement Box(NwlElementOperation op)
        {
            var element = Element(op);
            if (TypeOf(element) != "BoxTreeBox")
                throw Error($"element {op.ElementId} is a {TypeOf(element)}, not a box.");
            return element;
        }

        // ---- operands ----

        private GraphicalEditScope? RenameOperand(NwlElementOperation op)
        {
            var newName = op.NewName!.Trim();
            if (!VariablePath.IsMatch(newName))
                throw Error($"'{newName}' is not a variable name or path.");
            if (!string.IsNullOrWhiteSpace(op.ElementId))
            {
                var operand = OperandOf(Element(op));
                var old = OperandText(operand);
                if (IsJumpOrReturn(operand))
                    throw Error($"element {op.ElementId} is a jump or return coil; its operand is a label. Use set_network_label with updateJumps=true to rename a label.");
                SetOperand(operand, newName, op.Type, old);
                Notes.Add($"operand {IdText(operand)} in network {NumberOf(NetworkOf(operand))}: '{old}' renamed to '{newName}'.");
                return new GraphicalEditScope("replace", NumberOf(NetworkOf(operand)));
            }

            var oldName = op.OldName!.Trim();
            if (!VariablePath.IsMatch(oldName))
                throw Error($"'{oldName}' is not a variable name or path.");
            var networkIndex = NetworkIndex(op, required: false);
            IEnumerable<XElement> scope = networkIndex is { } n ? [Networks[n - 1]] : Networks;
            var renamed = 0;
            var touched = new HashSet<XElement>();
            foreach (var network in scope.ToList())
            {
                foreach (var operand in network.Descendants("o").Where(o => TypeOf(o) == "Operand" && Field(o, "Operand") is not null).ToList())
                {
                    if (IsJumpOrReturn(operand))
                        continue;
                    var text = OperandText(operand);
                    if (RenamedPath(text, oldName, newName) is not { } replaced)
                        continue;
                    SetOperand(operand, replaced, op.Type, text, oldRoot: oldName, newRoot: newName);
                    renamed++;
                    touched.Add(network);
                }
                foreach (var snippet in network.Descendants("v").Where(v => (string?)v.Attribute("n") == "Text"))
                {
                    if (Regex.IsMatch(ValueOf(snippet), $@"(?<![A-Za-z0-9_.]){Regex.Escape(oldName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase))
                        Notes.Add($"network {NumberOf(network)}: an ST snippet still names '{oldName}'; snippets are not renamed.");
                }
            }
            if (renamed == 0)
                throw Error($"no operand is named '{oldName}'{(networkIndex is { } k ? $" in network {k}" : " in the body")}.");
            Notes.Add($"'{oldName}' renamed to '{newName}' in {renamed} operand(s) in {touched.Count} network(s).");
            return touched.Count == 1 ? new GraphicalEditScope("replace", NumberOf(touched.Single())) : null;
        }

        private GraphicalEditScope? SetOperandText(NwlElementOperation op)
        {
            var operand = OperandOf(Element(op));
            var text = op.Text!.Trim();
            if (text.Length == 0)
                throw Error("text is empty; an operand needs a name or a literal.");
            if (IsJumpOrReturn(operand))
                throw Error($"element {op.ElementId} is a jump or return coil; its operand is a label.");
            if (IsOutput(operand) && !VariablePath.IsMatch(text))
                throw Error($"element {op.ElementId} stores a value; '{text}' is not a variable it can store to.");
            if (text.Contains('"'))
                throw Error("an operand text cannot contain a double quote.");
            var old = OperandText(operand);
            SetOperand(operand, text, op.Type, old);
            Notes.Add($"operand {IdText(operand)} in network {NumberOf(NetworkOf(operand))}: '{old}' set to '{text}'.");
            return new GraphicalEditScope("replace", NumberOf(NetworkOf(operand)));
        }

        /// <summary>
        /// Sets an operand's text and keeps its cached Type consistent: an empty or null cache stays as it is; a
        /// filled cache gets the new type from the declarations, from <paramref name="givenType"/>, or (for a rename of
        /// a variable whose type equals the old one's) keeps its value. Otherwise the change is refused.
        /// </summary>
        public void SetOperand(XElement operand, string text, string? givenType, string oldText, string? oldRoot = null, string? newRoot = null)
        {
            var typeField = Field(operand, "Type");
            var cached = typeField is { Name.LocalName: "v" } ? Unquote(ValueOf(typeField)).Trim() : "";
            if (cached.Length > 0)
            {
                var type = Symbols.TypeOf(text);
                if (type is null && oldRoot is not null && newRoot is not null && Symbols.TypeOf(oldRoot) is { } before &&
                    Symbols.TypeOf(newRoot) is { } after && string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
                    type = cached; // the new variable has the old one's type, so every member path keeps its type
                type ??= string.IsNullOrWhiteSpace(givenType) ? null : givenType.Trim();
                if (type is null)
                    throw Error($"operand '{oldText}' (Id {IdText(operand)}) caches the type {cached}, and the type of '{text}' is not known from the declarations. " +
                                "XAE never refills this cache, so the server does not leave it wrong: pass type with the type of the new operand.");
                if (!string.Equals(type, cached, StringComparison.Ordinal))
                {
                    SetString(operand, "Type", type);
                    Notes.Add($"operand {IdText(operand)}: cached type {cached} set to {type}.");
                }
            }
            SetString(operand, "Operand", text);
        }

        // ---- pins and coils ----

        private GraphicalEditScope? SetPinModifier(NwlElementOperation op)
        {
            var box = Box(op);
            var modifier = ParseModifier(op.Modifier!, Where);
            var inputs = Field(box, "InputItems") is { Name.LocalName: "l2" } list ? list.Elements().ToList() : [];
            var names = List(Field(box, "InputParam"), "Names").Select(ValueOf).ToList();
            int index;
            if (!string.IsNullOrWhiteSpace(op.PinName))
            {
                index = names.FindIndex(n => string.Equals(n.Trim(), op.PinName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                    throw Error($"box {op.ElementId} has no input pin named '{op.PinName}' (pins: {(names.Count == 0 ? "none named" : string.Join(", ", names))}).");
                if (op.Pin is { } given && given - 1 != index)
                    throw Error($"pin {given} and pinName '{op.PinName}' name different pins (the name is pin {index + 1}).");
            }
            else
            {
                index = op.Pin!.Value - 1;
            }
            if (index < 0 || index >= inputs.Count)
                throw Error($"box {op.ElementId} has {inputs.Count} input(s); pin {index + 1} does not exist.");
            var input = inputs[index];
            if (input.Name != "o")
                throw Error($"pin {index + 1} of box {op.ElementId} is empty (null).");

            // The InputFlags entry, if any, gives up its modifier: one encoding only.
            var flagList = Field(box, "InputFlags") is { Name.LocalName: "l2" } fl ? fl.Elements().ToList() : null;
            var slot = flagList is not null && index < flagList.Count && flagList[index].Name == "o" ? flagList[index] : null;
            XElement? flagsObject = TypeOf(input) switch
            {
                "BoxTreeOperand" => Field(Field(input, "Operand"), "Flags"),
                "BoxTreeBox" or "BoxTreeAssign" or "BoxTreeTerminator" => Field(input, "Flags"),
                _ => null,
            };
            string encoding;
            if (IsLd && TypeOf(input) != "BoxTreeOperand" && flagsObject is { Name.LocalName: "o" })
            {
                // A negation in the feeding box's Flags is built into the code by 3.1.4024.78 and 3.1.4026.27, in LD as
                // in FBD (docs/GRAPHICAL_PROBES.md, section 14: a negated REAL input fails to compile in both). The
                // 3.1.4024 LD PLCopen export does not show it. An edge there has no measured encoding, so it is refused.
                if ((modifier & (NwlFlags.RisingEdgeBit | NwlFlags.FallingEdgeBit)) != 0)
                    throw Error($"pin {index + 1} of box {op.ElementId} is fed by a {TypeOf(input)}. In LD an edge on such a pin has no measured encoding " +
                                "(the LD export drops an edge on a box). Put the edge on a contact, or feed the pin from a variable.");
                if (modifier != 0 && !TwinCatBuilds.Is4026OrLater(Build))
                    Notes.Add($"box {op.ElementId}, pin {index + 1}: the negation is built into the code on TwinCAT 3.1.4024 too (measured), but the 3.1.4024 LD " +
                              "PLCopen export does not show it. Check it in the stored body or the view, not in such an export.");
            }
            if (flagsObject is { Name.LocalName: "o" })
            {
                encoding = TypeOf(input) == "BoxTreeOperand" ? "the operand's Flags" : $"the Flags of the feeding {TypeOf(input)}";
                SetModifier(flagsObject, modifier);
                if (slot is not null && (FlagsValue(slot) & (NwlFlags.ModifierMask | NwlFlags.RisingEdgeBit | NwlFlags.FallingEdgeBit)) != 0)
                {
                    SetModifier(slot, 0);
                    Notes.Add($"box {op.ElementId}: InputFlags entry {index + 1} cleared (the modifier is stored on the item that feeds the pin, as XAE writes it).");
                }
            }
            else
            {
                // A rung condition or a parallel branch has no Flags of its own: only the box's InputFlags can carry it.
                if (flagList is null)
                {
                    var created = new XElement("l2", new XAttribute("n", "InputFlags"), new XAttribute("cet", "Flags"),
                        inputs.Select(_ => NewFlags(0)));
                    Field(box, "InputFlags")!.ReplaceWith(created);
                    flagList = created.Elements().ToList();
                    Notes.Add($"box {op.ElementId}: InputFlags list created with {inputs.Count} entries.");
                }
                while (flagList.Count <= index)
                {
                    var entry = NewFlags(0);
                    Field(box, "InputFlags")!.Add(entry);
                    flagList.Add(entry);
                }
                encoding = "the box's InputFlags entry (the feeding item has no Flags)";
                SetModifier(flagList[index], modifier);
            }
            Notes.Add($"box {op.ElementId}, pin {index + 1}{(index < names.Count && names[index].Length > 0 ? $" ({names[index]})" : "")}: {ModifierName(modifier)}, stored in {encoding}.");
            return new GraphicalEditScope("replace", NumberOf(NetworkOf(box)));
        }

        private GraphicalEditScope? SetCoilKind(NwlElementOperation op)
        {
            var element = Element(op);
            var kind = ParseCoilKind(op.Kind!, Where);
            XElement target;
            if (TypeOf(element) == "BoxTreeAssign")
            {
                var targets = List(Field(element, "OutputItems"), "OutputItems").Where(e => e.Name == "o").ToList();
                if (targets.Count != 1)
                    throw Error($"assignment {op.ElementId} stores to {targets.Count} variables; name the coil by its own Id.");
                target = targets[0];
            }
            else
            {
                target = OperandOf(element);
                if (!IsOutput(target))
                    throw Error($"element {op.ElementId} is not a coil or a stored output.");
            }
            if (IsJumpOrReturn(target))
                throw Error($"element {IdText(target)} is a jump or return, not a coil.");
            var flags = Field(target, "Flags") ?? throw Error($"coil {IdText(target)} has no Flags.");
            var before = FlagsValue(flags);
            SetFlagsValue(flags, (before & ~NwlFlags.ModifierMask) | kind);
            Notes.Add($"coil {IdText(target)} '{OperandText(target)}': {CoilKindText(before)} set to {CoilKindText(kind)}.");
            return new GraphicalEditScope("replace", NumberOf(NetworkOf(target)));
        }

        // ---- network texts ----

        private GraphicalEditScope? SetNetworkText(NwlElementOperation op, string field)
        {
            var index = NetworkIndex(op, required: true)!.Value;
            var network = Networks[index - 1];
            var text = op.Text!.Replace("\r\n", "\n").Replace('\r', '\n');
            if (field == "Title" && text.Contains('\n'))
                throw Error("a title is one line.");
            SetString(network, field, text);
            Notes.Add($"network {index}: {field.ToLowerInvariant()} set{(text.Length == 0 ? " to empty" : "")}.");
            return new GraphicalEditScope("replace", index);
        }

        private GraphicalEditScope? SetNetworkLabel(NwlElementOperation op)
        {
            var index = NetworkIndex(op, required: true)!.Value;
            var networks = Networks;
            var network = networks[index - 1];
            var label = op.Text!.Trim();
            var old = Unquote(FieldValue(network, "Label")).Trim();
            if (label.Length > 0 && !Identifier.IsMatch(label))
                throw Error($"'{label}' is not an identifier; a jump can only go to a label that is one.");
            if (label.Length > 0 && networks.Where((_, i) => i != index - 1).Any(n => string.Equals(Unquote(FieldValue(n, "Label")).Trim(), label, StringComparison.OrdinalIgnoreCase)))
                throw Error($"another network already has the label '{label}'; TwinCAT does not build a duplicate label (C0116).");
            var jumps = old.Length == 0 || string.Equals(old, label, StringComparison.OrdinalIgnoreCase) ? [] : JumpsTo(old);
            if (jumps.Count > 0)
            {
                if (op.UpdateJumps != true || label.Length == 0)
                    throw Error($"label '{old}' is the target of {jumps.Count} jump(s) (in network(s) {string.Join(", ", jumps.Select(j => NumberOf(NetworkOf(j))).Distinct())}). " +
                                (label.Length == 0 ? "Remove or change those jumps first." : "Pass updateJumps=true to rename them too."));
                foreach (var jump in jumps)
                    SetString(jump, "Operand", label);
                Notes.Add($"{jumps.Count} jump(s) to '{old}' now go to '{label}'.");
            }
            SetString(network, "Label", label);
            Notes.Add($"network {index}: label {(old.Length == 0 ? "" : $"'{old}' ")}set to {(label.Length == 0 ? "empty" : $"'{label}'")}.");
            return jumps.Count > 0 ? null : new GraphicalEditScope("replace", index);
        }

        private GraphicalEditScope? SetCommentedOut(NwlElementOperation op)
        {
            var index = NetworkIndex(op, required: true)!.Value;
            var network = Networks[index - 1];
            var value = op.CommentedOut == true;
            SetRaw(network, "OutCommented", value ? "true" : "false");
            if (value && Unquote(FieldValue(network, "Label")).Trim() is { Length: > 0 } label && JumpsTo(label).Count > 0)
                Notes.Add($"network {index} holds label '{label}', which a jump uses; build to check that the jump still works while the network is commented out.");
            Notes.Add($"network {index}: {(value ? "commented out (does not run)" : "runs again")}.");
            return new GraphicalEditScope("replace", index);
        }

        /// <summary>Jump coils (flag 4 without 8) whose operand is the label.</summary>
        private List<XElement> JumpsTo(string label) => Data.Descendants("o")
            .Where(o => NwlValidator.IsCoil(o) && (FlagsValue(Field(o, "Flags")) & (NwlFlags.Jump | NwlFlags.Return)) == NwlFlags.Jump &&
                        string.Equals(OperandText(o).Trim(), label, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // ---- whole networks ----

        private GraphicalEditScope? MoveNetwork(NwlElementOperation op)
        {
            var index = NetworkIndex(op, required: true)!.Value;
            var networks = Networks;
            var to = op.Position!.Value == 0 ? networks.Count : op.Position.Value;
            if (to < 1 || to > networks.Count)
                throw Error($"position {to} is out of range: the body has {networks.Count} network(s).");
            if (to == index)
            {
                Notes.Add($"network {index} is already at position {to}.");
                return null;
            }
            var network = networks[index - 1];
            var backwardBefore = BackwardJumps();
            Detach(network);
            InsertNetwork(network, to);
            // A jump that went forward and now goes back is a loop inside one PLC cycle: it ends only when its
            // condition changes and can trip the task watchdog. The move is refused; a backward jump that was there
            // before stays as it is.
            if (BackwardJumps().Where(j => !backwardBefore.Contains(j)).ToList() is { Count: > 0 } created)
                throw Error($"moving network {index} to position {to} turns {created.Count} forward jump(s) into backward jump(s): " +
                            string.Join(", ", created.Select(j => $"JMP {OperandText(j).Trim()} in network {NumberOf(NetworkOf(j))}")) + ". " +
                            "A backward jump loops inside one PLC cycle. Move the jump and its label together, or change the jump first.");
            Notes.Add($"network {index} moved to position {to}.");
            return null; // a pure reorder: the checks match the networks by content
        }

        /// <summary>The jump coils whose label is in the same or an earlier network.</summary>
        private HashSet<XElement> BackwardJumps()
        {
            var networks = Networks;
            var labels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < networks.Count; i++)
            {
                if (Unquote(FieldValue(networks[i], "Label")).Trim() is { Length: > 0 } label)
                    labels.TryAdd(label, i);
            }
            var result = new HashSet<XElement>();
            foreach (var jump in Data.Descendants("o").Where(o => NwlValidator.IsCoil(o) && (FlagsValue(Field(o, "Flags")) & (NwlFlags.Jump | NwlFlags.Return)) == NwlFlags.Jump))
            {
                if (labels.TryGetValue(OperandText(jump).Trim(), out var target) && target <= networks.IndexOf(NetworkOf(jump)))
                    result.Add(jump);
            }
            return result;
        }

        private GraphicalEditScope? DuplicateNetwork(NwlElementOperation op)
        {
            var index = NetworkIndex(op, required: true)!.Value;
            var networks = Networks;
            var to = op.Position is null or 0 ? index + 1 : op.Position.Value;
            if (to < 1 || to > networks.Count + 1)
                throw Error($"position {to} is out of range: 1 to {networks.Count + 1}.");
            var copy = new XElement(networks[index - 1]);
            GraphicalXml.StripLayout(copy);

            // Fresh Ids for the network and every element.
            var ids = 0;
            foreach (var v in copy.DescendantsAndSelf().Elements("v").Where(v => (string?)v.Attribute("n") == "Id").ToList())
            {
                if (TryParseId(ValueOf(v), out var id) && id >= 1 && id <= MaxCheckedId)
                {
                    v.Value = $"{NewId()}L";
                    ids++;
                }
            }

            // Fresh VarIds for the shared rung conditions defined in the copy, and the counter raised.
            var remap = new Dictionary<int, int>();
            var counterField = Field(Data, "BranchCounter");
            var counter = counterField is { Name.LocalName: "v" } && int.TryParse(ValueOf(counterField), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var c) ? c : 0;
            var maxVar = Math.Max(counter, Data.Descendants("o").Where(o => TypeOf(o) == "BoxTreeDemux").Select(VarIdOf).Max() ?? 0);
            foreach (var demux in copy.Descendants("o").Where(o => TypeOf(o) == "BoxTreeDemux"))
            {
                if (VarIdOf(demux) is not { } x)
                    continue;
                var field = Field(demux, "VarId")!;
                if (Field(demux, "Input") is { Name.LocalName: "o" })
                {
                    remap[x] = ++maxVar;
                    field.Value = maxVar.ToString(CultureInfo.InvariantCulture);
                }
                else if (remap.TryGetValue(x, out var y))
                {
                    field.Value = y.ToString(CultureInfo.InvariantCulture);
                }
            }
            if (remap.Count > 0 && counterField is { Name.LocalName: "v" } && maxVar > counter)
                counterField.Value = maxVar.ToString(CultureInfo.InvariantCulture);

            // A label must stay unique.
            var label = Unquote(FieldValue(copy, "Label")).Trim();
            if (label.Length > 0)
            {
                var labels = networks.Select(n => Unquote(FieldValue(n, "Label")).Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var k = 2;
                var fresh = $"{label}_{k}";
                while (labels.Contains(fresh))
                    fresh = $"{label}_{++k}";
                SetString(copy, "Label", fresh);
                Notes.Add($"the copy's label is '{fresh}' (labels are unique).");
            }

            var backwardBefore = BackwardJumps();
            InsertNetwork(copy, to);
            if (BackwardJumps().Where(j => !backwardBefore.Contains(j)).ToList() is { Count: > 0 } created)
                throw Error($"the copy at position {to} holds {created.Count} jump(s) that go back to a label before them ({string.Join(", ", created.Select(j => $"JMP {OperandText(j).Trim()}"))}). " +
                            "A backward jump loops inside one PLC cycle. Put the copy in front of the label.");
            Notes.Add($"network {index} copied to position {to} with {ids} new Id(s){(remap.Count > 0 ? $" and new VarIds for {remap.Count} rung condition(s)" : "")}; " +
                      $"the copy's network Id is {FieldValue(copy, "Id")}.");
            return new GraphicalEditScope("insert", to);
        }

        private GraphicalEditScope? DeleteNetwork(NwlElementOperation op)
        {
            var index = NetworkIndex(op, required: true)!.Value;
            var network = Networks[index - 1];
            if (Unquote(FieldValue(network, "Label")).Trim() is { Length: > 0 } label)
            {
                var jumps = JumpsTo(label).Where(j => NetworkOf(j) != network).ToList();
                if (jumps.Count > 0)
                    throw Error($"network {index} holds label '{label}', the target of {jumps.Count} jump(s) in network(s) " +
                                $"{string.Join(", ", jumps.Select(j => NumberOf(NetworkOf(j))).Distinct())}. Change those jumps first.");
            }
            Detach(network);
            Notes.Add($"network {index} deleted.");
            return new GraphicalEditScope("delete", index);
        }

        private void Detach(XElement network)
        {
            if (network.PreviousNode is XText layout && string.IsNullOrWhiteSpace(layout.Value))
                layout.Remove();
            network.Remove();
        }

        private void InsertNetwork(XElement network, int position)
        {
            var networks = Networks;
            if (networks.Count == 0)
            {
                ListElement.Add(network);
            }
            else if (position <= networks.Count)
            {
                var next = networks[position - 1];
                var layout = next.PreviousNode as XText;
                next.AddBeforeSelf(network);
                if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                    next.AddBeforeSelf(new XText(layout.Value));
            }
            else
            {
                var last = networks[^1];
                var layout = last.PreviousNode as XText;
                last.AddAfterSelf(network);
                if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                    last.AddAfterSelf(new XText(layout.Value));
            }
            // Only the network list's own typing: the other networks are not touched.
            var cet = (string?)ListElement.Attribute("cet");
            if (cet == "Network")
                network.Attribute("t")?.Remove();
            else if (network.Attribute("t") is null)
                SetAttributeFirst(network, "t", "Network");
        }

        // ---- adding elements ----

        private GraphicalEditScope? AddOperatorInput(NwlElementOperation op)
        {
            var box = Box(op);
            var callType = FieldValue(box, "CallType") ?? "";
            if (!ExtensibleOperators.Contains(callType))
                throw Error($"box {op.ElementId} ({Unquote(FieldValue(box, "BoxType"))}, CallType {callType}) does not take more inputs; only {string.Join(", ", ExtensibleOperators)} do.");
            var list = Field(box, "InputItems") as XElement ?? throw Error($"box {op.ElementId} has no InputItems.");
            if (list.Name.LocalName != "l2")
                throw Error($"box {op.ElementId} has no input list.");
            var count = list.Elements().Count();
            var at = (op.Pin ?? count + 1) - 1;
            if (at < 0 || at > count)
                throw Error($"pin {at + 1} is out of range: the box has {count} input(s), so 1 to {count + 1}.");
            // MUX: the first input is the selector K. A new input there would become the selector.
            if (callType == "Mux" && at == 0)
                throw Error($"pin 1 of MUX box {op.ElementId} is the selector K, not a data input. Data inputs go at pin 2 to {count + 1}.");
            var text = op.Text!.Trim();
            var type = Symbols.TypeOf(text) ?? (string.IsNullOrWhiteSpace(op.Type) ? null : op.Type!.Trim());
            var item = NewBoxTreeOperand(text, type);
            InsertItem(list, at, item);

            if (Field(box, "InputFlags") is { Name.LocalName: "l2" } flags)
            {
                InsertItem(flags, Math.Min(at, flags.Elements().Count()), NewFlags(0));
                Notes.Add($"box {op.ElementId}: an InputFlags entry 0 was added for the new input.");
            }
            var names = Field(Field(box, "InputParam"), "Names");
            var types = Field(Field(box, "InputParam"), "Types");
            if (names is { Name.LocalName: "l2" } && names.Elements().Count() == count && count > 0)
            {
                InsertItem(names, at, new XElement("v", ""));
                if (types is { Name.LocalName: "l2" } && types.Elements().Count() == count)
                    InsertItem(types, at, new XElement("v", ValueOf(types.Elements().ElementAt(Math.Max(0, at - 1)))));
            }
            RepairListTyping(box);
            Notes.Add($"box {op.ElementId}: input {at + 1} '{text}' added (operand Id {IdText(Field(item, "Operand")!)}).");
            return new GraphicalEditScope("replace", NumberOf(NetworkOf(box)));
        }

        private GraphicalEditScope? AppendCoil(NwlElementOperation op)
        {
            XElement assign;
            if (!string.IsNullOrWhiteSpace(op.ElementId))
            {
                assign = Element(op);
                if (TypeOf(assign) != "BoxTreeAssign")
                    throw Error($"element {op.ElementId} is a {TypeOf(assign)}, not an assignment.");
            }
            else
            {
                var index = NetworkIndex(op, required: true)!.Value;
                var assigns = List(Networks[index - 1], "NetworkItems").Where(e => TypeOf(e) == "BoxTreeAssign").ToList();
                if (assigns.Count != 1)
                    throw Error($"network {index} has {assigns.Count} top-level assignments{(assigns.Count > 0 ? $" (Ids {string.Join(", ", assigns.Select(IdText))})" : "")}; " +
                                "give elementId of the one to add the coil to.");
                assign = assigns[0];
            }
            var text = op.Text!.Trim();
            if (!VariablePath.IsMatch(text))
                throw Error($"'{text}' is not a variable a coil can store to.");
            var outputs = Field(Field(assign, "OutputItems"), "OutputItems") as XElement ?? throw Error("the assignment has no OutputItems list.");
            var existing = outputs.Elements("o").ToList();
            if (existing.Any(t => string.Equals(OperandText(t).Trim(), text, StringComparison.OrdinalIgnoreCase) && !IsJumpOrReturn(t)))
                throw Error($"the assignment already stores to '{text}'.");
            if (existing.Any(IsJumpOrReturn))
                throw Error("the assignment ends in a jump or return; a coil goes in a network of its own.");
            var kind = op.Kind is null ? 0 : ParseCoilKind(op.Kind, Where);
            var type = Symbols.TypeOf(text) ?? (string.IsNullOrWhiteSpace(op.Type) ? null : op.Type!.Trim());
            var coil = NewOperand(text, type, lvalue: true, instance: false, flags: kind, prototype: existing.FirstOrDefault());
            InsertItem(outputs, existing.Count, coil);
            RepairListTyping(assign);
            Notes.Add($"coil '{text}' ({CoilKindText(kind)}) added to assignment {IdText(assign)} with Id {IdText(coil)}.");
            return new GraphicalEditScope("replace", NumberOf(NetworkOf(assign)));
        }

        private GraphicalEditScope? AddFbCall(NwlElementOperation op)
        {
            var boxType = op.BoxType!.Trim();
            var instance = op.Instance!.Trim();
            if (!Identifier.IsMatch(instance))
                throw Error($"instance '{instance}' is not a variable name.");
            CheckInstance(instance, boxType);
            var pins = Interface(boxType, op);
            var networks = Networks;
            var position = op.Position is null or 0 ? networks.Count + 1 : op.Position.Value;
            if (position < 1 || position > networks.Count + 1)
                throw Error($"position {position} is out of range: 1 to {networks.Count + 1}.");

            var (box, firstTarget) = BuildFbBox(boxType, instance, pins, op.Inputs, op.Outputs, null);
            XElement item = box;
            if (firstTarget is not null)
            {
                var targetType = Symbols.TypeOf(firstTarget) ?? pins.Outputs[0].Type;
                item = new XElement("o", new XAttribute("t", "BoxTreeAssign"),
                    new XElement("o", new XAttribute("n", "OutputItems"), new XAttribute("t", "OutputItemList"),
                        new XElement("l2", new XAttribute("n", "OutputItems"), new XAttribute("cet", "Operand"),
                            NewOperand(firstTarget, targetType, lvalue: true, instance: false, flags: 0, typed: false))),
                    NewFlagsObject("Flags", 0, fixedValue: false),
                    WithName(box, "RValue"),
                    IdValue(NewId()));
            }
            var network = NewNetwork(op.Title ?? "", item);
            InsertNetwork(network, position);
            RepairListTyping(network);
            Notes.Add($"network {position} added: {boxType} call of '{instance}' (box Id {IdText(box)}, network Id {FieldValue(network, "Id")}); pins from {pins.Source}.");
            return new GraphicalEditScope("insert", position);
        }

        private GraphicalEditScope? ChangeFbType(NwlElementOperation op)
        {
            var box = Box(op);
            if (FieldValue(box, "CallType") != "FunctionBlock")
                throw Error($"box {op.ElementId} is not a function block call (CallType {FieldValue(box, "CallType")}).");
            if (FieldValue(box, "EN") == "true" || FieldValue(box, "ENO") == "true")
                throw Error($"box {op.ElementId} has EN/ENO; change_fb_type does not rebuild EN/ENO boxes yet.");
            var newType = op.BoxType!.Trim();
            var oldType = Unquote(FieldValue(box, "BoxType"));
            var instance = Unquote(FieldValue(Field(box, "Instance"), "Operand")).Trim();
            CheckInstance(instance, newType);
            var pins = Interface(newType, op);

            // Keep the connections whose pin name the new block has, unless the caller rebinds them.
            var inputs = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            var oldInputs = List(box, "InputItems").ToList();
            var oldNames = List(Field(box, "InputParam"), "Names").Select(ValueOf).ToList();
            for (var i = 0; i < oldInputs.Count && i < oldNames.Count; i++)
            {
                if (oldNames[i].Length > 0 && oldInputs[i].Name == "o" && !IsEmptyOperandItem(oldInputs[i]))
                    inputs[oldNames[i]] = oldInputs[i];
            }
            // The modifiers of what is kept stay with it: an InputFlags entry of a kept input, and the Flags of a
            // stored output (negated, set, reset, edge) that the caller does not rebind.
            var inputFlags = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            var oldFlagList = List(box, "InputFlags").ToList();
            for (var i = 0; i < oldFlagList.Count && i < oldNames.Count; i++)
            {
                if (oldNames[i].Length > 0 && inputs.ContainsKey(oldNames[i]) && oldFlagList[i].Name == "o" && FlagsValue(oldFlagList[i]) != 0)
                    inputFlags[oldNames[i]] = oldFlagList[i];
            }
            var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var outputFlags = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            var oldOutputs = List(Field(box, "OutputItems"), "OutputItems").ToList();
            var oldOutNames = List(Field(box, "OutputParam"), "Names").Select(ValueOf).ToList();
            for (var k = 0; k < oldOutputs.Count && k < oldOutNames.Count; k++)
            {
                if (oldOutputs[k].Name == "o" && OperandText(oldOutputs[k]).Trim() is { Length: > 0 } stored)
                {
                    outputs[oldOutNames[k]] = stored;
                    if (Field(oldOutputs[k], "Flags") is { Name.LocalName: "o" } flags && FlagsValue(flags) != 0)
                        outputFlags[oldOutNames[k]] = flags;
                }
            }
            foreach (var (pin, value) in op.Inputs ?? [])
            {
                inputs.Remove(pin);
                inputFlags.Remove(pin);
            }
            foreach (var (pin, value) in op.Outputs ?? [])
            {
                outputs[pin] = value;
                outputFlags.Remove(pin);
            }
            var lost = inputs.Keys.Where(k => pins.Inputs.All(p => !string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase)))
                .Concat(outputs.Keys.Where(k => pins.Outputs.All(p => !string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (lost.Count > 0)
                Notes.Add($"box {op.ElementId}: {newType} has no pin(s) {string.Join(", ", lost)}; what was connected there is dropped (the removal check counts it).");

            var (rebuilt, firstTarget) = BuildFbBox(newType, instance, pins, op.Inputs, outputs, inputs, inputFlags, outputFlags);
            var keptModifiers = inputFlags.Keys.Where(k => pins.Inputs.Any(p => string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase)))
                .Concat(outputFlags.Keys.Where(k => pins.Outputs.Skip(1).Any(p => string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (keptModifiers.Count > 0)
                Notes.Add($"box {op.ElementId}: the modifiers on {string.Join(", ", keptModifiers)} are kept.");
            if (firstTarget is not null)
                throw Error($"output {pins.Outputs[0].Name} continues the network; it is stored where the box's first output was stored before. Leave it out of outputs.");
            if (box.Attribute("t") is null)
                rebuilt.Attribute("t")?.Remove();
            if ((string?)box.Attribute("n") is { } fieldName)
                SetAttributeFirst(rebuilt, "n", fieldName);
            // The box node's own Flags (a negated output) stay.
            if (Field(box, "Flags") is { Name.LocalName: "o" } nodeFlags && Field(rebuilt, "Flags") is { } newFlags)
                newFlags.ReplaceWith(new XElement(nodeFlags));
            box.ReplaceWith(rebuilt);
            RepairListTyping(NetworkOf(rebuilt));
            Notes.Add($"box {op.ElementId} ({oldType}) rebuilt as {newType} with Id {IdText(rebuilt)}: Instance.Type and the pin lists from {pins.Source}.");
            return new GraphicalEditScope("replace", NumberOf(NetworkOf(rebuilt)));
        }

        private static bool IsEmptyOperandItem(XElement item)
            => TypeOf(item) == "BoxTreeOperand" && Unquote(FieldValue(Field(item, "Operand"), "Operand")).Trim().Length == 0 &&
               FlagsValue(Field(Field(item, "Operand"), "Flags")) == 0;

        /// <summary>The instance must be declared with this type when the object's declaration is known.</summary>
        private void CheckInstance(string instance, string boxType)
        {
            if (!Symbols.HasLocalDeclaration)
            {
                Notes.Add($"the declaration was not available, so '{instance}' was not checked to be a {boxType}.");
                return;
            }
            var variable = Symbols.LocalVariable(instance)
                           ?? throw Error($"'{instance}' is not declared in the object. Declare '{instance} : {boxType};' first (edit_plc_object takes the declaration and these operations in one transaction).");
            var declared = variable.Type.Trim();
            static string Short(string t) => t.Contains('.') ? t[(t.LastIndexOf('.') + 1)..] : t;
            if (!string.Equals(declared, boxType, StringComparison.OrdinalIgnoreCase) && !string.Equals(Short(declared), Short(boxType), StringComparison.OrdinalIgnoreCase))
                throw Error($"'{instance}' is declared as {declared}, not {boxType}. Change the declaration in the same edit_plc_object call.");
        }

        private PlcFbInterface Interface(string boxType, NwlElementOperation op)
        {
            PlcFbInterface? known;
            try { known = Symbols.FunctionBlock(boxType); }
            catch (ArgumentException ex) { throw Error(ex.Message); }
            if (op.InputPins is not null || op.OutputPins is not null)
            {
                var given = new PlcFbInterface(boxType, Pins(op.InputPins, "VAR_INPUT"), Pins(op.OutputPins, "VAR_OUTPUT"), false, "the caller (unchecked)");
                if (known is not null)
                {
                    var same = given.Inputs.Select(p => p.Name).SequenceEqual(known.Inputs.Select(p => p.Name), StringComparer.OrdinalIgnoreCase) &&
                               given.Outputs.Select(p => p.Name).SequenceEqual(known.Outputs.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
                    if (!same)
                        throw Error($"the pins given for {boxType} differ from its declaration ({known.Source}): inputs {string.Join(", ", known.Inputs.Select(p => p.Name))}, " +
                                    $"outputs {string.Join(", ", known.Outputs.Select(p => p.Name))}. Leave inputPins and outputPins out.");
                    return known;
                }
                Unchecked.Add($"{boxType}: pins from the caller, not checked against a declaration (inputs {string.Join(", ", given.Inputs.Select(p => p.Name))}; outputs {string.Join(", ", given.Outputs.Select(p => p.Name))}).");
                return given;
            }
            return known ?? throw Error($"the pins of {boxType} are not known: it is not declared in the project and not in the built-in table. " +
                                        "For a library block pass inputPins and outputPins (NAME or NAME:TYPE, in declaration order); the result marks them unchecked.");
        }

        private List<PlcVariable> Pins(string[]? pins, string section)
        {
            var result = new List<PlcVariable>();
            foreach (var pin in pins ?? [])
            {
                var parts = pin.Split(':', 2);
                var name = parts[0].Trim();
                if (!Identifier.IsMatch(name))
                    throw Error($"pin '{pin}' is not NAME or NAME:TYPE.");
                result.Add(new PlcVariable(name, parts.Length > 1 ? parts[1].Trim() : "", section));
            }
            return result;
        }

        /// <summary>
        /// A function block box in the shape XAE stores (docs: a network whose only item is the box): instance with
        /// the block type cached, one OutputItems entry per output (the first a null entry, it continues the network),
        /// one input item per input (an empty operand when unconnected), InputFlags null, parallel Names/Types.
        /// Returns the variable the first output is stored in, if any (it needs an assignment around the box).
        /// </summary>
        private (XElement Box, string? FirstTarget) BuildFbBox(string boxType, string instance, PlcFbInterface pins,
            IReadOnlyDictionary<string, string>? inputValues, IReadOnlyDictionary<string, string>? outputValues, Dictionary<string, XElement>? keepInputs,
            IReadOnlyDictionary<string, XElement>? keepInputFlags = null, IReadOnlyDictionary<string, XElement>? keepOutputFlags = null)
        {
            foreach (var pin in (inputValues ?? new Dictionary<string, string>()).Keys)
            {
                if (pins.Inputs.All(p => !string.Equals(p.Name, pin, StringComparison.OrdinalIgnoreCase)))
                    throw Error($"{boxType} has no input '{pin}' (inputs: {string.Join(", ", pins.Inputs.Select(p => p.Name))}).");
            }
            foreach (var pin in (outputValues ?? new Dictionary<string, string>()).Keys)
            {
                if (pins.Outputs.All(p => !string.Equals(p.Name, pin, StringComparison.OrdinalIgnoreCase)) && keepInputs is null)
                    throw Error($"{boxType} has no output '{pin}' (outputs: {string.Join(", ", pins.Outputs.Select(p => p.Name))}).");
            }

            var instanceOperand = NewOperand(instance, Symbols.LocalVariable(instance)?.Type ?? boxType, lvalue: false, instance: true, flags: 0, name: "Instance");
            var outputItems = new XElement("l2", new XAttribute("n", "OutputItems"), new XAttribute("cet", "Operand"));
            string? firstTarget = null;
            for (var k = 0; k < pins.Outputs.Count; k++)
            {
                var value = outputValues?.FirstOrDefault(p => string.Equals(p.Key, pins.Outputs[k].Name, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
                if (!string.IsNullOrEmpty(value) && !VariablePath.IsMatch(value))
                    throw Error($"output {pins.Outputs[k].Name}: '{value}' is not a variable it can store to.");
                if (k == 0)
                {
                    outputItems.Add(new XElement("n"));
                    firstTarget = string.IsNullOrEmpty(value) ? null : value;
                    continue;
                }
                var type = string.IsNullOrEmpty(value) ? null : Symbols.TypeOf(value) ?? pins.Outputs[k].Type;
                var output = NewOperand(value ?? "", type, lvalue: true, instance: false, flags: 0, typed: false, nullType: string.IsNullOrEmpty(value));
                if (!string.IsNullOrEmpty(value) && keepOutputFlags is not null && keepOutputFlags.TryGetValue(pins.Outputs[k].Name, out var outputFlags) &&
                    Field(output, "Flags") is { } fresh)
                    fresh.ReplaceWith(new XElement(outputFlags));
                outputItems.Add(output);
            }
            if (pins.Outputs.Count == 0)
                outputItems.Add(new XElement("n"));

            var inputItems = new XElement("l2", new XAttribute("n", "InputItems"));
            var inputFlagEntries = new List<XElement>();
            foreach (var pin in pins.Inputs)
            {
                if (keepInputs is not null && keepInputs.TryGetValue(pin.Name, out var kept) &&
                    (inputValues is null || !inputValues.Keys.Contains(pin.Name, StringComparer.OrdinalIgnoreCase)))
                {
                    var copy = new XElement(kept);
                    copy.Attribute("t")?.Remove();
                    copy.SetAttributeValue("t", TypeOf(kept));
                    inputItems.Add(copy);
                    inputFlagEntries.Add(keepInputFlags is not null && keepInputFlags.TryGetValue(pin.Name, out var entry) ? new XElement(entry) : NewFlags(0));
                    continue;
                }
                inputFlagEntries.Add(NewFlags(0));
                var value = inputValues?.FirstOrDefault(p => string.Equals(p.Key, pin.Name, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
                if (value is not null && value.Contains('"'))
                    throw Error($"input {pin.Name}: an operand text cannot contain a double quote.");
                var type = string.IsNullOrEmpty(value) ? null : Symbols.TypeOf(value) ?? (pin.Type.Length > 0 ? pin.Type : null);
                inputItems.Add(NewBoxTreeOperand(value ?? "", type, nullType: string.IsNullOrEmpty(value)));
            }

            var box = new XElement("o", new XAttribute("t", "BoxTreeBox"),
                StringValue("BoxType", boxType),
                instanceOperand,
                new XElement("o", new XAttribute("n", "OutputItems"), new XAttribute("t", "OutputItemList"), outputItems),
                NewFlagsObject("Flags", 0, fixedValue: true),
                // InputFlags stays null unless a kept input brings a modifier; then one entry per input (a short list drops the POU from the build).
                inputFlagEntries.Any(e => FlagsValue(e) != 0)
                    ? new XElement("l2", new XAttribute("n", "InputFlags"), new XAttribute("cet", "Flags"), inputFlagEntries)
                    : new XElement("n", new XAttribute("n", "InputFlags")),
                inputItems,
                ParamList("InputParam", pins.Inputs),
                ParamList("OutputParam", pins.Outputs),
                new XElement("v", new XAttribute("n", "CallType"), new XAttribute("t", "Operator"), "FunctionBlock"),
                new XElement("v", new XAttribute("n", "EN"), "false"),
                new XElement("v", new XAttribute("n", "ENO"), "false"),
                new XElement("n", new XAttribute("n", "STSnippet")),
                new XElement("v", new XAttribute("n", "ContainsExtensibleInputs"), "false"),
                new XElement("v", new XAttribute("n", "ProvidesSTSnippet"), "false"),
                IdValue(NewId()));
            RepairListTyping(box);
            return (box, firstTarget);
        }

        private static XElement ParamList(string name, IReadOnlyList<PlcVariable> pins)
            => new("o", new XAttribute("n", name), new XAttribute("t", "ParamList"),
                new XElement("l2", new XAttribute("n", "Names"), pins.Select(p => new XElement("v", p.Name))),
                new XElement("l2", new XAttribute("n", "Types"), pins.Select(p => new XElement("v", p.Type))));

        private XElement NewNetwork(string title, XElement item)
            => new("o", new XAttribute("t", "Network"),
                new XElement("v", new XAttribute("n", "ILActive"), "false"),
                new XElement("v", new XAttribute("n", "FBDValid"), "false"),
                new XElement("v", new XAttribute("n", "ILValid"), "false"),
                new XElement("l2", new XAttribute("n", "ILLines")),
                StringValue("Comment", ""),
                StringValue("Title", title),
                StringValue("Label", ""),
                new XElement("v", new XAttribute("n", "OutCommented"), "false"),
                new XElement("l2", new XAttribute("n", "NetworkItems"), item),
                new XElement("l2", new XAttribute("n", "Connectors")),
                IdValue(NewId()));

        private XElement NewBoxTreeOperand(string text, string? type, bool nullType = false)
            => new("o", new XAttribute("t", "BoxTreeOperand"),
                NewOperand(text, type, lvalue: false, instance: false, flags: 0, name: "Operand", nullType: nullType),
                IdValue(NewId()));

        /// <summary>
        /// An Operand in XAE's field order. <paramref name="name"/> is its field name (Operand, Instance) or null for a
        /// list item; <paramref name="typed"/> adds t="Operand" (a list item gets its type from the list). The Flags
        /// object copies Fixed and Extensible from <paramref name="prototype"/> or from the first operand of the body.
        /// </summary>
        private XElement NewOperand(string text, string? type, bool lvalue, bool instance, int flags, string? name = null, bool typed = true,
            XElement? prototype = null, bool nullType = false)
        {
            var proto = Field(prototype ?? Root.Descendants("o").FirstOrDefault(o => TypeOf(o) == "Operand" && Field(o, "Flags") is { Name.LocalName: "o" }), "Flags");
            var o = new XElement("o");
            if (name is not null)
                o.SetAttributeValue("n", name);
            if (typed || name is not null)
                o.SetAttributeValue("t", "Operand");
            o.Add(instance && text.Length == 0 ? new XElement("n", new XAttribute("n", "Operand")) : StringValue("Operand", text),
                nullType || type is null && text.Length == 0 ? new XElement("n", new XAttribute("n", "Type")) : StringValue("Type", type ?? ""),
                StringValue("Comment", ""),
                StringValue("SymbolComment", ""),
                StringValue("Address", ""),
                NewFlagsObject("Flags", flags, FieldValue(proto, "Fixed") == "true", FieldValue(proto, "Extensible") == "true"),
                new XElement("v", new XAttribute("n", "LValue"), lvalue ? "true" : "false"),
                new XElement("v", new XAttribute("n", "Boolean"), "false"),
                new XElement("v", new XAttribute("n", "IsInstance"), instance ? "true" : "false"),
                IdValue(NewId()));
            return o;
        }

        private static XElement WithName(XElement element, string name)
        {
            SetAttributeFirst(element, "n", name);
            return element;
        }
    }

    // ---- small helpers ------------------------------------------------------------------------------------

    private static XElement NetworkList(XElement root)
        => Field(root.Element("XmlArchive")?.Element("Data")?.Element("o"), "NetworkList") is { Name.LocalName: "l2" } list
            ? list
            : throw new FormatException("The NWL body has no NetworkList.");

    private static IEnumerable<XElement> List(XElement? o, string name) => Field(o, name) is { Name.LocalName: "l2" } l ? l.Elements() : [];

    private static string IdText(XElement o) => FieldValue(o, "Id") ?? "?";

    private static string OperandText(XElement operand) => Unquote(FieldValue(operand, "Operand"));

    private static int FlagsValue(XElement? flagsObject)
        => int.TryParse(FieldValue(flagsObject, "Flags"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var f) ? f : 0;

    private static int FlagsOf(XElement? o) => FlagsValue(Field(o, "Flags"));

    private static int? VarIdOf(XElement demux)
        => int.TryParse(FieldValue(demux, "VarId"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool IsJumpOrReturn(XElement operand)
        => NwlValidator.IsCoil(operand) && (FlagsOf(operand) & (NwlFlags.Jump | NwlFlags.Return)) != 0;

    /// <summary>An operand in an OutputItems list: a coil, or a box output stored in a variable.</summary>
    private static bool IsOutput(XElement operand)
        => operand.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "OutputItems";

    /// <summary>The operand text with the variable <paramref name="oldName"/> (also as the start of a path) renamed, or null when it does not name it.</summary>
    public static string? RenamedPath(string text, string oldName, string newName)
    {
        var t = text.Trim();
        if (string.Equals(t, oldName, StringComparison.OrdinalIgnoreCase))
            return newName;
        if (t.Length > oldName.Length && t.StartsWith(oldName, StringComparison.OrdinalIgnoreCase) && t[oldName.Length] is '.' or '[')
            return newName + t[oldName.Length..];
        return null;
    }

    /// <summary>Sets an attribute and puts it first (XAE writes n before t).</summary>
    private static void SetAttributeFirst(XElement element, string name, string value)
    {
        var others = element.Attributes().Where(a => a.Name.LocalName != name).ToList();
        element.RemoveAttributes();
        element.Add(new XAttribute(name, value));
        foreach (var attribute in others)
            element.Add(attribute);
    }

    private static void SetString(XElement o, string field, string text)
    {
        var value = "\"" + text + "\"";
        if (Field(o, field) is { } existing)
        {
            if (existing.Name.LocalName == "v")
                existing.Value = value;
            else
                existing.ReplaceWith(StringValue(field, text));
        }
        else
        {
            throw new FormatException($"The element has no field {field}.");
        }
    }

    private static void SetRaw(XElement o, string field, string value)
    {
        if (Field(o, field) is { Name.LocalName: "v" } existing)
            existing.Value = value;
        else if (Field(o, field) is { } other)
            other.ReplaceWith(new XElement("v", new XAttribute("n", field), value));
        else
            throw new FormatException($"The element has no field {field}.");
    }

    private static XElement StringValue(string field, string text) => new("v", new XAttribute("n", field), "\"" + text + "\"");

    private static XElement IdValue(long id) => new("v", new XAttribute("n", "Id"), $"{id}L");

    private static XElement NewFlags(int value) => new("o",
        new XElement("v", new XAttribute("n", "Flags"), value.ToString(CultureInfo.InvariantCulture)),
        new XElement("v", new XAttribute("n", "Fixed"), "false"),
        new XElement("v", new XAttribute("n", "Extensible"), "false"));

    private static XElement NewFlagsObject(string name, int value, bool fixedValue, bool extensible = false) => new("o",
        new XAttribute("n", name), new XAttribute("t", "Flags"),
        new XElement("v", new XAttribute("n", "Flags"), value.ToString(CultureInfo.InvariantCulture)),
        new XElement("v", new XAttribute("n", "Fixed"), fixedValue ? "true" : "false"),
        new XElement("v", new XAttribute("n", "Extensible"), extensible ? "true" : "false"));

    private static void SetFlagsValue(XElement flagsObject, int value)
    {
        if (Field(flagsObject, "Flags") is { Name.LocalName: "v" } v)
            v.Value = value.ToString(CultureInfo.InvariantCulture);
        else
            throw new FormatException("A Flags object without a Flags value.");
    }

    private const int ModifierBits = NwlFlags.ModifierMask | NwlFlags.RisingEdgeBit | NwlFlags.FallingEdgeBit;

    /// <summary>Sets the pin modifier bits (negation and edges) and keeps every other bit.</summary>
    private static void SetModifier(XElement flagsObject, int modifier)
        => SetFlagsValue(flagsObject, (FlagsValue(flagsObject) & ~ModifierBits) | modifier);

    /// <summary>Inserts an item into a list at a 0-based position, copying the layout text in front of its neighbour.</summary>
    private static void InsertItem(XElement list, int at, XElement item)
    {
        var items = list.Elements().ToList();
        if (items.Count == 0)
        {
            list.Add(item);
            return;
        }
        if (at < items.Count)
        {
            var next = items[at];
            var layout = next.PreviousNode as XText;
            next.AddBeforeSelf(item);
            if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                next.AddBeforeSelf(new XText(layout.Value));
        }
        else
        {
            var last = items[^1];
            var layout = last.PreviousNode as XText;
            last.AddAfterSelf(item);
            if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                last.AddAfterSelf(new XText(layout.Value));
        }
    }

    internal static int ParseModifier(string modifier, string where) => modifier.Trim().ToLowerInvariant() switch
    {
        "none" => 0,
        "negated" or "not" => NwlFlags.Negated,
        "rising" or "r_edge" => NwlFlags.RisingEdgeBit,
        "falling" or "f_edge" => NwlFlags.FallingEdgeBit,
        _ => throw new ArgumentException($"{where}: modifier must be none, negated, rising or falling."),
    };

    private static string ModifierName(int modifier) => modifier switch
    {
        0 => "no modifier",
        NwlFlags.Negated => "negated",
        NwlFlags.RisingEdgeBit => "rising edge",
        NwlFlags.FallingEdgeBit => "falling edge",
        _ => modifier.ToString(CultureInfo.InvariantCulture),
    };

    internal static int ParseCoilKind(string kind, string where) => kind.Trim().ToLowerInvariant() switch
    {
        "assign" or "normal" => 0,
        "negated" or "not" => NwlFlags.Negated,
        "set" => NwlFlags.Set,
        "reset" => NwlFlags.Reset,
        _ => throw new ArgumentException($"{where}: kind must be assign, negated, set or reset."),
    };
}

/// <summary>An element of an FBD/LD body with the Id the element operations take.</summary>
/// <param name="Network">1-based network number.</param>
/// <param name="NetworkId">The network's Id.</param>
/// <param name="Kind">assignment, coil, jump, return, box, instance, operand, output, parallel, rung-condition, open.</param>
/// <param name="Name">The operand or box name, when it has one.</param>
/// <param name="Detail">Where it sits (pin of which box) and its modifiers.</param>
public sealed record NwlElementInfo(int Network, string? NetworkId, string Id, string Kind, string? Name, string Detail);
