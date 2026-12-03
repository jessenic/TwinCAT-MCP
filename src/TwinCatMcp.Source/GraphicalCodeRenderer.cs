using System.Text;
using System.Xml.Linq;
using static TwinCatMcp.Source.ArchiveReader;

namespace TwinCatMcp.Source;

/// <summary>
/// Renders graphical PLC bodies as readable, ST-like text so an agent can follow the logic. TwinCAT stores
/// FBD and LD (both "NWL", told apart by DefaultViewMode), SFC and CFC as a serialized object archive:
/// &lt;o&gt; objects with n (field name) and t (type), &lt;v&gt; values (strings quoted), &lt;l2&gt; lists whose cet names the
/// element type, &lt;n/&gt; for null. The rendering is for reading only; the XML stays the source of truth.
///
/// Every value the renderer reads is recorded. A value with a meaning that is not shown (an unknown flag bit, a
/// field of an element kind the renderer does not know) is listed in a <c>(* NOT RENDERED: ... *)</c> footer with
/// its field and network, so two bodies with different logic never give the same view without the footer
/// saying why. Layout, identity and cached declaration data are left out on purpose (see <see cref="GraphicalCoverage"/>).
/// </summary>
public static class GraphicalCodeRenderer
{
    // SFC element attributes (AttributeId GUIDs): the element's text (step name, transition condition, jump
    // target), its comment, and whether a step is the initial step.
    private const string SfcName = "38391c6d-6d4a-42f8-8ee7-9f45e5adafa8";
    private const string SfcComment = "7d894980-aeea-405c-a0f6-e2b26429c58f";
    private const string SfcInitialStep = "6844a48e-46c2-4cc8-a185-a478f3b99cc0";

    /// <summary>Views longer than this are cut with a notice; read single networks or the XML instead.</summary>
    public const int MaxViewChars = 400_000;

    private const string Open = StAtom.Open;

    /// <summary>
    /// The language of a graphical body: "FBD" or "LD" (NWL), "SFC", "CFC", or the root tag for anything else;
    /// null for Structured Text (or empty).
    /// </summary>
    public static string? LanguageOf(string? implementation)
    {
        if (GraphicalBody.TryParse(implementation, out _) is { } body)
            return body.Language;
        // Not a well-formed graphical body: name it by its first element, as far as that can be read.
        var root = RootTag(implementation);
        if (root is null)
            return null;
        return root.Equals("NWL", StringComparison.OrdinalIgnoreCase) ? "FBD" : root.ToUpperInvariant();
    }

    /// <summary>
    /// The XML root tag of a graphical body (NWL, SFC, CFC, ...) as written, or null for Structured Text. Read with an
    /// XML reader (see <see cref="GraphicalBody.RootTagOf"/>), so it does not say whether the rest is well-formed.
    /// </summary>
    public static string? RootTag(string? implementation) => GraphicalBody.RootTagOf(implementation);

    /// <summary>Readable text for a graphical body, or null when it isn't one (or can't be parsed).</summary>
    public static string? Render(string? implementation) => RenderView(implementation)?.Text;

    /// <summary>The same, with the number the first FBD/LD network gets in its header (for a single network of a larger body).</summary>
    public static string? Render(string? implementation, int firstNetworkNumber) => RenderView(implementation, firstNetworkNumber)?.Text;

    /// <summary>The view with the count and list of stored values it does not show; null for Structured Text.</summary>
    public static GraphicalView? RenderView(string? implementation, int firstNetworkNumber = 1)
    {
        var root = RootTag(implementation);
        if (root is null)
            return null;

        XElement data;
        try
        {
            data = GraphicalBody.ParseElement(implementation!).Element("XmlArchive")?.Element("Data")?.Element("o")
                ?? throw new FormatException("No XmlArchive data object.");
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException)
        {
            return new GraphicalView($"(* {root} body could not be parsed: {ex.Message} *){Environment.NewLine}", 0, []);
        }

        var reader = new ArchiveReader();
        var output = new StringBuilder();
        Func<XElement, string?> locate = _ => null;
        try
        {
            switch (root.ToUpperInvariant())
            {
                case "NWL":
                    new NwlWriter(output, reader).Write(data, firstNetworkNumber);
                    locate = v => NetworkOf(v, firstNetworkNumber);
                    break;
                case "CFC":
                    var cfc = new CfcWriter(output, reader);
                    cfc.Write(data);
                    if (cfc.UsedPositionalPins)
                        output.AppendLine("// inN/outN: pins with the block's default names, which the project does not store; numbered by position.");
                    locate = CfcElementOf;
                    break;
                case "SFC":
                    new SfcWriter(output, reader).Write(data);
                    break;
                default:
                    return new GraphicalView($"(* {root} bodies are not rendered; read the XML. *){Environment.NewLine}", 0, []);
            }
        }
        catch (Exception ex)
        {
            // A view must never take a read down; the marker tells the reader (and the corpus test) that it failed.
            output.AppendLine($"(* VIEW ERROR: {ex.GetType().Name}: {ex.Message} *)");
        }

        var text = output.ToString().TrimEnd();
        if (text.Length > MaxViewChars)
        {
            var cut = text.LastIndexOf('\n', MaxViewChars);
            var total = text.Length;
            text = text[..(cut > 0 ? cut : MaxViewChars)].TrimEnd() + Environment.NewLine +
                   $"(* VIEW CUT: {total} characters, only the first part is shown; read single networks or the XML *)";
        }
        return GraphicalCoverage.Finish(text + Environment.NewLine, data, reader, locate);
    }

    private static string? NetworkOf(XElement value, int firstNumber)
    {
        foreach (var o in value.Ancestors("o"))
        {
            if (o.Parent is { } list && (string?)list.Attribute("n") == "NetworkList")
                return $"network {list.Elements("o").TakeWhile(e => e != o).Count() + firstNumber}";
        }
        return null;
    }

    private static string? CfcElementOf(XElement value)
    {
        foreach (var o in value.Ancestors("o"))
        {
            if (o.Parent is { } list && (string?)list.Attribute("n") == "InnerList" && (string?)list.Parent?.Attribute("n") == "Items"
                && list.Parent?.Parent?.Parent?.Name == "Data")
                return $"element {Raw(o, "Id")?.TrimEnd('L') ?? "?"}";
        }
        return null;
    }

    private static void Comment(StringBuilder output, string indent, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        foreach (var line in text.Replace("\r", "").Split('\n'))
            output.AppendLine($"{indent}// {line}");
    }

    // ---- FBD / LD ----------------------------------------------------------------------------------------

    private sealed class NwlWriter(StringBuilder output, ArchiveReader r)
    {
        private readonly Dictionary<string, string> _rung = [];
        private StringBuilder _out = new();
        private int _anonymous;

        public void Write(XElement root, int firstNumber = 1)
        {
            Comment(output, "", r.Val(root, "NetworkListComment"));
            var number = firstNumber - 1;
            var any = false;
            foreach (var network in List(root, "NetworkList").Where(e => e.Name == "o"))
            {
                number++;
                any = true;
                var title = r.Val(network, "Title");
                var label = r.Val(network, "Label");
                var commented = r.Val(network, "OutCommented") == "true";
                var header = new StringBuilder($"// ---- Network {number}");
                if (!string.IsNullOrEmpty(title)) header.Append(": ").Append(title);
                if (!string.IsNullOrEmpty(label)) header.Append($"  [label {label}]");
                if (commented) header.Append("  (commented out, does not run)");
                output.AppendLine(header.ToString());
                Comment(output, "", r.Val(network, "Comment"));

                _rung.Clear();
                _out = new StringBuilder();
                foreach (var item in List(network, "NetworkItems").Where(e => e.Name == "o"))
                    WriteItem(item);
                WriteIl(network);

                foreach (var line in _out.ToString().Replace("\r", "").Split('\n').Where(l => l.Length > 0))
                    output.AppendLine(commented ? "// " + line : line);
            }

            if (!any)
                output.AppendLine("(* no networks *)");
        }

        private void WriteIl(XElement network)
        {
            var active = r.Val(network, "ILActive") == "true";
            var lines = List(network, "ILLines").Where(e => e.Name == "o").ToList();
            if (lines.Count == 0)
            {
                if (active)
                    _out.AppendLine("(* IL is active but the network has no IL lines *)");
                return;
            }
            _out.AppendLine(active ? "(* IL, active: *)" : "(* IL lines, not active: *)");
            foreach (var statement in lines)
            {
                var operand = Operand(Obj(statement, "Operand"));
                var text = $"{r.Val(statement, "Prefix")}{r.Val(statement, "Operator")}{(operand is null ? "" : " " + operand)}{r.Val(statement, "Postfix")}";
                _out.AppendLine(active ? text : "// " + text);
            }
        }

        private void Emit(IEnumerable<string> lines)
        {
            foreach (var line in lines)
                _out.AppendLine(line);
        }

        private void WriteItem(XElement item)
        {
            var type = TypeOf(item);
            var pre = new List<string>();
            switch (type)
            {
                case "BoxTreeAssign":
                {
                    var value = AssignValue(item, pre);
                    Emit(pre);
                    var any = false;
                    foreach (var target in List(Obj(item, "OutputItems"), "OutputItems").Where(e => e.Name == "o"))
                    {
                        any = true;
                        _out.AppendLine(NwlFlags.Store(TargetName(target), r.FlagsOf(target), value));
                    }
                    if (!any && pre.Count == 0)
                        _out.AppendLine($"(* result not assigned: {value} *)");
                    break;
                }
                case "BoxTreeDemux":
                {
                    var name = Demux(item, pre);
                    Emit(pre);
                    if (name is null)
                        _out.AppendLine($"(* rung condition {r.Val(item, "VarId")} without an input *)");
                    break;
                }
                case "BoxTreeBox":
                {
                    // A box on its own: usually a function block, program or action call without an assignment.
                    var value = Box(item, pre, continuingUsed: false);
                    Emit(pre);
                    if (value is not null && pre.Count == 0)
                        _out.AppendLine($"{value};");  // a function or operator whose result is not used
                    else if (value is not null && r.FlagsOf(item) != 0)
                        _out.AppendLine($"(* box output {value} is not used *)");
                    break;
                }
                case "BoxTreeTerminator":
                    break;
                default:
                    var detail = r.Val(item, "Label") ?? r.Val(item, "Operand") ?? r.Val(item, "BoxType");
                    _out.AppendLine($"(* unrendered {type}{(detail is null ? "" : " " + detail)} *)");
                    break;
            }
        }

        private string TargetName(XElement target) => r.Val(target, "Operand") is { Length: > 0 } name ? name : Open;

        /// <summary>The value an assignment node passes on: its RValue through the node's own flags.</summary>
        private string AssignValue(XElement assign, List<string> pre)
        {
            var value = Expr(Obj(assign, "RValue"), pre) ?? "(* open *)";
            var flags = r.FlagsOf(assign);
            // Bit 1 negates the value (the PLCopen export of 3.1.4026 shows an extra NOT box).
            return NwlFlags.Input(value, flags, parenthesize: true);
        }

        /// <summary>A shared rung condition: evaluated once as _rungN and referenced by the following items.</summary>
        private string? Demux(XElement demux, List<string> pre)
        {
            var id = r.Val(demux, "VarId") ?? "?";
            if (Obj(demux, "Input") is not { } input)
                return null;
            var value = Expr(input, pre) ?? Open;
            var name = $"_rung{id}";
            if (!_rung.TryAdd(id, name))
                pre.Add($"(* WARNING: rung condition {id} is defined twice *)");
            pre.Add($"{name} := {value};");
            return name;
        }

        private string? Expr(XElement? node, List<string> pre)
        {
            if (node is null || node.Name == "n")
                return null;

            var type = TypeOf(node);
            switch (type)
            {
                case "BoxTreeOperand":
                    return Operand(Obj(node, "Operand"));
                case "Operand":
                    return Operand(node);
                case "BoxTreeParallel":
                    return Parallel(node, pre);
                case "BoxTreeDemux":
                    if (Demux(node, pre) is { } defined)
                        return defined;
                    var id = r.Val(node, "VarId") ?? "?";
                    return _rung.TryGetValue(id, out var shared) ? shared : $"(* rung condition {id} not defined before use *)";
                case "BoxTreeBox":
                    return Box(node, pre);
                case "BoxTreeAssign":
                {
                    // An assignment in the middle of a network: store the value, then pass it on.
                    var value = AssignValue(node, pre);
                    foreach (var target in List(Obj(node, "OutputItems"), "OutputItems").Where(e => e.Name == "o"))
                        pre.Add(NwlFlags.Store(TargetName(target), r.FlagsOf(target), value));
                    return value;
                }
                case "BoxTreeTerminator":
                    return null;
                default:
                    return $"(* unrendered {type} *)";
            }
        }

        /// <summary>An operand with its flags; null for an open (empty) one without flags.</summary>
        private string? Operand(XElement? operand)
        {
            if (operand is null)
                return null;
            var name = r.Val(operand, "Operand");
            var flags = r.FlagsOf(operand);
            if (string.IsNullOrEmpty(name))
            {
                if (flags == 0)
                    return null;
                name = Open;
            }
            return NwlFlags.Input(name, flags, parenthesize: false);
        }

        private string Parallel(XElement node, List<string> pre)
        {
            var mode = r.Val(node, "Mode");
            var (op, note) = mode switch
            {
                null or "Sequential" => ("OR", ""),
                "BoxShortCircuit" => ("OR_ELSE", ""),
                _ => ("OR", $" (* parallel Mode {mode} *)"),
            };

            var branches = new List<string>();
            foreach (var tree in List(node, "Trees"))
            {
                var own = new List<string>();
                var value = Expr(tree, own) ?? Open;
                // With short circuit a later branch runs only when the branches before it are FALSE.
                if (op == "OR_ELSE" && branches.Count > 0 && own.Count > 0)
                {
                    pre.Add($"IF NOT ({string.Join(" OR ", branches.Select(StAtom.Operand))}) THEN");
                    pre.AddRange(own.Select(s => "    " + s));
                    pre.Add("END_IF");
                }
                else
                {
                    pre.AddRange(own);
                }
                branches.Add(value);
            }
            var joined = branches.Count switch
            {
                0 => Open,
                1 => branches[0],
                _ => "(" + string.Join($" {op} ", branches.Select(StAtom.Operand)) + ")",
            };
            return joined + note;
        }

        private enum Kind { FunctionBlock, Program, Method, Function, Operator }

        /// <param name="continuingUsed">False for a box on its own: the output that continues the network goes nowhere.</param>
        private string? Box(XElement box, List<string> pre, bool continuingUsed = true)
        {
            var boxType = r.Val(box, "BoxType") ?? "?";
            var callType = r.Val(box, "CallType") ?? "";
            var instance = r.Val(Obj(box, "Instance"), "Operand");
            var id = Raw(box, "Id")?.TrimEnd('L') is { Length: > 0 } stored ? stored : $"x{++_anonymous}";
            var inputNames = new Names(r, List(Obj(box, "InputParam"), "Names"));
            var outputNames = new Names(r, List(Obj(box, "OutputParam"), "Names"));
            // Per-input flags: a list parallel to InputItems (null when no input of the box uses them; a negated
            // plain operand carries the bit on the operand itself).
            var flagList = ListElement(box, "InputFlags");
            var inputFlags = flagList?.Elements().Select(e => e.Name == "o" ? r.FlagsValue(e) : 0).ToList() ?? [];
            var notes = new List<string>();

            var args = new List<string?>();
            var index = 0;
            foreach (var input in List(box, "InputItems"))
            {
                var value = Expr(input, pre);
                var flags = index < inputFlags.Count ? inputFlags[index] : 0;
                if (flags != 0)
                    value = NwlFlags.Input(value ?? Open, flags, parenthesize: true);
                args.Add(value);
                index++;
            }
            if (flagList is not null && inputFlags.Count != index)
                notes.Add($"(* WARNING: box {boxType} has {index} input(s) but {inputFlags.Count} InputFlags entries; the negations shown may not match the diagram *)");

            // EN boxes: the first input is the enable condition (named EN), and ENO is the first output.
            var en = r.Val(box, "EN");
            var eno = r.Val(box, "ENO");
            string? enable = null;
            if (en == "true")
            {
                if (args.Count > 0)
                {
                    enable = args[0] ?? Open;
                    args.RemoveAt(0);
                    if (inputNames.Count > 0)
                    {
                        if (!inputNames.Peek(0).Equals("EN", StringComparison.OrdinalIgnoreCase))
                            notes.Add($"(* WARNING: the enable input of box {boxType} is named {inputNames.Peek(0)} *)");
                        inputNames.RemoveAt(0);
                    }
                }
                else
                {
                    notes.Add($"(* WARNING: box {boxType} has EN=true but no inputs *)");
                }
            }
            else if (en == "false" && inputNames.Count > 0 && inputNames.Peek(0).Equals("EN", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"(* WARNING: box {boxType} has an input named EN but EN=false *)");
            }
            var hasEnoName = Enumerable.Range(0, outputNames.Count).Any(i => outputNames.Peek(i).Equals("ENO", StringComparison.OrdinalIgnoreCase));
            if (eno == "true" && !hasEnoName)
                notes.Add($"(* WARNING: box {boxType} has ENO=true but no output named ENO *)");
            else if (eno == "false" && hasEnoName)
                notes.Add($"(* WARNING: box {boxType} has an output named ENO but ENO=false *)");

            var statements = new List<string>();
            string? main = null;

            if (r.Val(box, "ProvidesSTSnippet") == "true")
            {
                // EXECUTE box: embedded ST lines, run while the enable is true.
                if (!boxType.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase) || callType != "None")
                    statements.Add($"(* ST snippet in box {boxType}, CallType {callType} *)");
                if (args.Count > 0)
                    statements.Add($"(* inputs: {string.Join(", ", args.Select(a => a ?? Open))} *)");
                foreach (var line in (Obj(box, "STSnippet")?.Descendants("v") ?? []).Where(v => (string?)v.Attribute("n") == "Text"))
                {
                    r.Mark(line);
                    statements.Add(Unquote(line.Value));
                }
                WriteOutputs(box, _ => enable ?? "TRUE", statements, ref main, out var count, continuingUsed: continuingUsed, names: outputNames);
                if (count == 0)
                    main = enable;
            }
            else
            {
                var kind = callType switch
                {
                    "FunctionBlock" => Kind.FunctionBlock,
                    "Program" or "Action" => Kind.Program,
                    "Method" => Kind.Method,
                    "Function" => Kind.Function,
                    _ => Kind.Operator,
                };
                var callee = kind == Kind.FunctionBlock
                    ? string.IsNullOrEmpty(instance) ? boxType : instance
                    : kind is Kind.Program or Kind.Method && !string.IsNullOrEmpty(instance) ? $"{instance}.{boxType}" : boxType;
                if (kind is Kind.Function or Kind.Operator && !string.IsNullOrEmpty(instance))
                    notes.Add($"(* box {boxType} names an instance {instance} *)");

                var outputs = List(Obj(box, "OutputItems"), "OutputItems").ToList();
                string Carry(int k, string? result)
                {
                    var name = outputNames[k];
                    if (name.Equals("ENO", StringComparison.OrdinalIgnoreCase))
                        return enable ?? "TRUE";
                    return kind switch
                    {
                        Kind.FunctionBlock => $"{callee}.{(name.Length == 0 ? $"out{k + 1}" : name)}",
                        Kind.Program => name.Length == 0 ? "(* no output value *)" : $"{callee}.{name}",
                        Kind.Operator when name.Length > 0 => $"{result} (* output {name} *)",
                        _ => name.Length == 0 ? result ?? "(* no output value *)" : $"_r{id}_{name}",
                    };
                }

                switch (kind)
                {
                    case Kind.FunctionBlock:
                        statements.Add($"{callee}({Named(args, inputNames, omitOpen: true)});{(callee == boxType ? "" : "  // " + boxType)}");
                        WriteOutputs(box, k => Carry(k, null), statements, ref main, out _, continuingUsed: continuingUsed, names: outputNames);
                        break;
                    case Kind.Program:
                        statements.Add($"{callee}({Named(args, inputNames, omitOpen: true)});");
                        WriteOutputs(box, k => Carry(k, null), statements, ref main, out _, continuingUsed: continuingUsed, names: outputNames);
                        break;
                    case Kind.Method or Kind.Function:
                    {
                        // Extra (named) outputs are bound in the call: straight to a plainly stored variable, or to
                        // a temporary _rN_name when the output continues the network or is stored with flags.
                        var bindings = new List<string>();
                        var bound = new HashSet<int>();
                        var resultUses = 0;
                        for (var k = 0; k < outputs.Count; k++)
                        {
                            var name = outputNames[k];
                            if (name.Length == 0)
                            {
                                resultUses++;
                                continue;
                            }
                            if (name.Equals("ENO", StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (outputs[k].Name == "o" && r.FlagsOf(outputs[k]) == 0 && r.Val(outputs[k], "Operand") is { Length: > 0 } variable)
                            {
                                bindings.Add($"{name} => {variable}");
                                bound.Add(k);
                            }
                            else
                            {
                                bindings.Add($"{name} => _r{id}_{name}");
                            }
                        }
                        var callArgs = string.Join(", ", new[] { Named(args, inputNames, omitOpen: false) }.Concat(bindings).Where(s => s.Length > 0));
                        var call = $"{callee}({callArgs})";
                        string? result;
                        if (kind == Kind.Method || bindings.Count > 0 || resultUses > 1)
                        {
                            statements.Add(resultUses > 0 ? $"_r{id} := {call};" : $"{call};");
                            result = resultUses > 0 ? $"_r{id}" : null;
                        }
                        else
                        {
                            result = call;
                        }
                        WriteOutputs(box, k => Carry(k, result), statements, ref main, out var count, bound, continuingUsed, outputNames);
                        if (count == 0 || (!continuingUsed && main is null))
                            main = result;
                        break;
                    }
                    default:
                    {
                        var value = OperatorExpr(callType, boxType, args.Select(a => a ?? Open).ToList());
                        WriteOutputs(box, k => Carry(k, value), statements, ref main, out var count, continuingUsed: continuingUsed, names: outputNames);
                        if (count == 0 || (!continuingUsed && main is null))
                            main = value;
                        break;
                    }
                }
            }

            pre.AddRange(notes);
            if (enable is not null && statements.Count > 0)
            {
                pre.Add($"IF {enable} THEN");
                pre.AddRange(statements.Select(s => "    " + s));
                pre.Add("END_IF");
            }
            else
            {
                pre.AddRange(statements);
                if (enable is not null && main is not null && main != enable)
                    main = $"{main} (* only when EN: {enable} *)";
            }

            // The box's own Flags (bit 1) negate the output that continues the network: a negated connection
            // between two boxes is stored on the inner box (a PLCopen export shows it as Out1 negated="true"),
            // not in the outer box's InputFlags.
            var boxFlags = r.FlagsOf(box);
            if (boxFlags != 0)
            {
                if (main is not null)
                    main = NwlFlags.Input(main, boxFlags, parenthesize: true);
                else
                    pre.Add($"(* box {boxType} has Flags {boxFlags} on an output that does not continue the network *)");
            }
            return main;
        }

        /// <summary>
        /// Box outputs: a null entry is the output that continues the network (the first one becomes the box's
        /// value); an operand entry stores that output in a variable. <paramref name="skip"/> lists outputs already
        /// bound inside the call.
        /// </summary>
        private void WriteOutputs(XElement box, Func<int, string> carry, List<string> statements,
            ref string? main, out int count, HashSet<int>? skip = null, bool continuingUsed = true, Names? names = null)
        {
            count = 0;
            var extraContinuing = new List<string>();
            foreach (var output in List(Obj(box, "OutputItems"), "OutputItems"))
            {
                var k = count++;
                if (skip?.Contains(k) == true)
                    continue;
                if (output.Name == "n")
                {
                    if (!continuingUsed)
                    {
                        names?.Touch(k);   // the output ends the network: nothing reads it
                        continue;
                    }
                    if (main is null) main = carry(k);
                    else extraContinuing.Add(carry(k));
                }
                else
                {
                    statements.Add(NwlFlags.Store(TargetName(output), r.FlagsOf(output), carry(k), coil: false));
                }
            }
            if (extraContinuing.Count > 0)
                statements.Add($"(* WARNING: more outputs of the box continue the network, the view follows the first: {string.Join(", ", extraContinuing)} *)");
        }

        private static string Named(List<string?> args, Names names, bool omitOpen) => string.Join(", ", args
            .Select((a, i) => (a, i))
            .Where(x => !(omitOpen && x.a is null && names.Touch(x.i)))
            .Select(x => names[x.i] is { Length: > 0 } name ? $"{name} := {x.a ?? Open}" : x.a ?? Open));

        /// <summary>Pin names of a box; a name is marked as read only when the view uses it.</summary>
        private sealed class Names(ArchiveReader r, IEnumerable<XElement> items)
        {
            private readonly List<XElement?> _items = items.Select(e => e.Name == "v" ? e : null).ToList();
            public int Count => _items.Count;
            public string Peek(int i) => i < _items.Count && _items[i] is { } v ? Unquote(v.Value) : "";
            public string this[int i]
            {
                get
                {
                    if (i < _items.Count) r.Mark(_items[i]);
                    return Peek(i);
                }
            }
            /// <summary>Marks the name of a pin with nothing connected (left out of the view on purpose); always true.</summary>
            public bool Touch(int i)
            {
                if (i < _items.Count) r.Mark(_items[i]);
                return true;
            }

            public void RemoveAt(int i)
            {
                r.Mark(_items[i]);
                _items.RemoveAt(i);
            }
        }

        // CallType names the operator of an operator box; BoxType is how the box is labelled.
        private static readonly Dictionary<string, (string Infix, string[] Names)> Infix = new(StringComparer.Ordinal)
        {
            ["And"] = (" AND ", ["AND"]), ["Or"] = (" OR ", ["OR"]), ["Xor"] = (" XOR ", ["XOR"]),
            ["Add"] = (" + ", ["ADD", "+"]), ["Plus"] = (" + ", ["ADD", "+"]),
            ["Sub"] = (" - ", ["SUB", "-"]), ["Minus"] = (" - ", ["SUB", "-"]),
            ["Mul"] = (" * ", ["MUL", "*"]), ["Times"] = (" * ", ["MUL", "*"]),
            ["Div"] = (" / ", ["DIV", "/"]), ["Divide"] = (" / ", ["DIV", "/"]), ["Mod"] = (" MOD ", ["MOD"]),
            ["Gt"] = (" > ", ["GT", ">"]), ["Greater"] = (" > ", ["GT", ">"]),
            ["Ge"] = (" >= ", ["GE", ">="]), ["GreaterEqual"] = (" >= ", ["GE", ">="]),
            ["Lt"] = (" < ", ["LT", "<"]), ["Less"] = (" < ", ["LT", "<"]),
            ["Le"] = (" <= ", ["LE", "<="]), ["LessEqual"] = (" <= ", ["LE", "<="]),
            ["Eq"] = (" = ", ["EQ", "="]), ["Equal"] = (" = ", ["EQ", "="]),
            ["Ne"] = (" <> ", ["NE", "<>"]), ["NotEqual"] = (" <> ", ["NE", "<>"]),
        };

        // Operator boxes written as a call: the box label is the function name.
        private static readonly HashSet<string> CallLike = new(StringComparer.Ordinal)
        {
            "Sel", "Mux", "Limit", "Max", "Min", "Abs", "Conversion", "None", "Sqrt", "Ln", "Log", "Exp", "Expt", "Sin", "Cos", "Tan",
            "Asin", "Acos", "Atan", "Shl", "Shr", "Rol", "Ror", "Trunc", "Adr", "AdrInst", "SizeOf", "BitAdr", "Ref", "Index",
        };

        private static string OperatorExpr(string callType, string boxType, List<string> args)
        {
            if (Infix.TryGetValue(callType, out var infix))
            {
                var label = infix.Names.Contains(boxType.ToUpperInvariant()) ? "" : $" (* box {boxType} *)";
                return args.Count switch
                {
                    0 => boxType,
                    1 => args[0] + label,
                    _ => "(" + string.Join(infix.Infix, args.Select(StAtom.Operand)) + ")" + label,
                };
            }
            if (callType == "Move" && args.Count == 1)
                return args[0] + (boxType.Equals("MOVE", StringComparison.OrdinalIgnoreCase) ? "" : $" (* box {boxType} *)");
            if (callType == "Not" && args.Count == 1)
                return $"NOT ({args[0]})" + (boxType.Equals("NOT", StringComparison.OrdinalIgnoreCase) ? "" : $" (* box {boxType} *)");
            var known = CallLike.Contains(callType) || callType is "Move" or "Not" || callType.Equals(boxType, StringComparison.OrdinalIgnoreCase);
            return $"{boxType}({string.Join(", ", args)})" + (known ? "" : $" (* CallType {callType} *)");
        }
    }

    // ---- CFC ---------------------------------------------------------------------------------------------

    private sealed class CfcWriter(StringBuilder output, ArchiveReader r)
    {
        private sealed record Pin(string Id, string Name, XElement Element, CfcElement Owner, int Index, bool Output, bool StoredName = false);

        private sealed class CfcElement(XElement x, string type, int order)
        {
            public XElement X { get; } = x;
            public string Type { get; } = type;
            public int Order { get; } = order;   // 0: not executed (inputs, comments)
            public string Id { get; } = Raw(x, "Id")?.TrimEnd('L') ?? "?";
            public List<Pin> Inputs { get; } = [];
            public List<Pin> Outputs { get; } = [];
            public string BoxType { get; set; } = "?";
            public string? Instance { get; set; }
            public string? Kind { get; set; }
            public bool Inline { get; set; }
        }

        private readonly Dictionary<string, Pin> _outputPins = [];
        private readonly Dictionary<string, Pin> _inputPins = [];
        private readonly Dictionary<string, string> _connections = [];   // destination pin id -> source pin id
        private readonly List<string> _markers = [];
        private bool _positionalPins;

        public bool UsedPositionalPins => _positionalPins;

        public void Write(XElement root)
        {
            var items = List(Obj(root, "Items"), "InnerList").Where(e => e.Name == "o").ToList();
            if (items.Count == 0)
            {
                output.AppendLine("(* empty CFC *)");
                return;
            }

            // Elements in stored order; the order number counts the elements that run (not inputs and comments).
            var elements = new List<CfcElement>();
            var order = 0;
            foreach (var item in items)
            {
                var type = TypeOf(item);
                if (type == "CFCConnection")
                    continue;
                var runs = type is not ("CFCInputElement" or "CFCComment" or "CFCCommentElement");
                var element = new CfcElement(item, type, runs ? ++order : 0);
                elements.Add(element);
                RegisterPins(element);
            }

            foreach (var connection in items.Where(i => TypeOf(i) == "CFCConnection"))
            {
                var source = r.Val(connection, "SourcePinId")?.TrimEnd('L');
                var dest = r.Val(connection, "DestPinId")?.TrimEnd('L');
                if (source is null || dest is null)
                    continue;
                if (!_connections.TryAdd(dest, source))
                    _markers.Add($"(* WARNING: DOUBLE CONNECTION to pin {dest}: the one from pin {source} is not shown *)");
            }

            // Instance-less boxes are written inline in their only consumer when that consumer runs later; with
            // several consumers, none, several outputs or a consumer that runs first they get a statement _bN.
            foreach (var box in elements.Where(e => e.Type == "CFCBoxElement" && e.Instance is null))
            {
                var consumers = _connections.Where(c => box.Outputs.Any(p => p.Id == c.Value))
                    .Select(c => _inputPins.GetValueOrDefault(c.Key)?.Owner).ToList();
                box.Inline = box.Outputs.Count == 1 && consumers.Count == 1 && consumers[0] is { } consumer && consumer.Order > box.Order;
            }

            foreach (var marker in _markers)
                output.AppendLine(marker);

            foreach (var element in elements)
                WriteElement(element);
        }

        private void RegisterPins(CfcElement element)
        {
            var x = element.X;
            if (element.Type == "CFCBoxElement")
            {
                var texts = List(Obj(x, "Texts"), "InnerList").Select(t => r.Val(t, "Text") ?? "").ToList();
                var inputs = List(Obj(x, "Inputs"), "InnerList").Where(e => e.Name == "o").ToList();
                var outputs = List(Obj(x, "Outputs"), "InnerList").Where(e => e.Name == "o").ToList();
                element.BoxType = texts.ElementAtOrDefault(inputs.Count + outputs.Count) is { Length: > 0 } t ? t : "?";
                element.Instance = texts.ElementAtOrDefault(inputs.Count + outputs.Count + 1) is { Length: > 0 } i ? i : null;
                element.Kind = r.Val(x, "KindOfCall");
                for (var k = 0; k < inputs.Count; k++)
                    Add(new Pin(PinId(inputs[k]), PinName(texts.ElementAtOrDefault(k), "in", k), inputs[k], element, k, false, !string.IsNullOrEmpty(texts.ElementAtOrDefault(k))));
                for (var k = 0; k < outputs.Count; k++)
                    Add(new Pin(PinId(outputs[k]), PinName(texts.ElementAtOrDefault(inputs.Count + k), "out", k), outputs[k], element, k, true, !string.IsNullOrEmpty(texts.ElementAtOrDefault(inputs.Count + k))));
                return;
            }

            // Other elements: their pins in document order (an input element has one output pin, an output or
            // return element one input pin; unknown kinds are handled the same way).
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

        private string PinName(string? stored, string prefix, int index)
        {
            if (!string.IsNullOrEmpty(stored))
                return stored;
            _positionalPins = true;
            return $"{prefix}{index + 1}";
        }

        private static string Suffix(CfcElement element, string? extra = null)
            => $"  // #{element.Order}{(extra is null ? "" : " " + extra)}";

        private string SetResetMarker(Pin pin)
        {
            var setReset = r.Val(pin.Element, "SetReset");
            return setReset is null or "None" ? "" : $" (* SetReset {setReset} *)";
        }

        private bool Negated(Pin pin) => r.Val(pin.Element, "Negated") == "true";

        /// <summary>The value at an input pin, through its connection; negation and set/reset of the input pin are not applied.</summary>
        private string Source(string destPin, HashSet<CfcElement> visiting)
        {
            if (!_connections.TryGetValue(destPin, out var sourceId))
                return "(* unconnected *)";
            if (!_outputPins.TryGetValue(sourceId, out var source))
                return $"(* dangling connection from pin {sourceId} *)";

            var owner = source.Owner;
            string value;
            switch (owner.Type)
            {
                case "CFCInputElement":
                    value = r.Val(Obj(owner.X, "Text"), "Text") is { Length: > 0 } text ? text : "?";
                    break;
                case "CFCBoxElement" when owner.Instance is not null:
                    value = $"{owner.Instance}.{source.Name}";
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
                    if (owner.Order >= 0 && visiting.Contains(owner))
                        value += " (* feedback, previous cycle *)";
                    break;
                default:
                    value = $"(* from {owner.Type} {owner.Id} *)";
                    break;
            }
            var shown = Negated(source) ? $"NOT ({value})" : value;
            return shown + SetResetMarker(source);
        }

        private static string TempName(CfcElement box, Pin output)
            => output.Index == 0 ? $"_b{box.Id}" : $"_b{box.Id}_{output.Name}";

        private string Argument(Pin input, HashSet<CfcElement> visiting)
        {
            var value = Source(input.Id, visiting);
            return (Negated(input) ? $"NOT ({value})" : value) + SetResetMarker(input);
        }

        /// <summary>An instance-less box as an expression; with <paramref name="bindOutputs"/> its extra outputs are bound to temporaries.</summary>
        private string BoxCall(CfcElement box, HashSet<CfcElement> visiting, bool bindOutputs)
        {
            var args = box.Inputs.Select(p => Argument(p, visiting)).ToList();
            // Pin names stored on an instance-less box are shown: the call is written with named inputs.
            var call = box.Inputs.Any(p => p.StoredName)
                ? $"{box.BoxType}({string.Join(", ", box.Inputs.Select((p, i) => $"{p.Name} := {args[i]}"))})"
                : OperatorLike(box.BoxType, args);
            if (bindOutputs && box.Outputs.Count > 1)
                call = $"{box.BoxType}({string.Join(", ", box.Inputs.Select((p, i) => p.StoredName ? $"{p.Name} := {args[i]}" : args[i]).Concat(box.Outputs.Skip(1).Select(o => $"{o.Name} => {TempName(box, o)}")))})";
            if (box.Outputs.FirstOrDefault() is { StoredName: true } first && !first.Name.Equals(box.BoxType, StringComparison.OrdinalIgnoreCase))
                call += $" (* output {first.Name} *)";
            return call;
        }

        private void WriteElement(CfcElement element)
        {
            var x = element.X;
            switch (element.Type)
            {
                case "CFCInputElement":
                    break;
                case "CFCBoxElement":
                {
                    var notes = "";
                    if (r.Val(x, "EnEno") is "true")
                        notes += " (* EN/ENO box: pin layout not verified *)";
                    var kindKnown = element.Kind switch
                    {
                        null or "FunctionBlock" or "Operator" => true,
                        "Function" => element.Instance is null,
                        _ => false,
                    };
                    if (!kindKnown)
                        notes += $" (* KindOfCall {element.Kind} *)";
                    var visiting = new HashSet<CfcElement> { element };
                    var outputMarks = string.Concat(element.Outputs.Select(p => SetResetMarker(p)));
                    if (element.Instance is not null)
                    {
                        // Unconnected inputs are left out of calls, as an FB keeps its previous input value.
                        var args = element.Inputs.Where(p => _connections.ContainsKey(p.Id)).Select(p => $"{p.Name} := {Argument(p, visiting)}");
                        output.AppendLine($"{element.Instance}({string.Join(", ", args)});{outputMarks}{notes}{Suffix(element, element.BoxType)}");
                    }
                    else if (!element.Inline)
                    {
                        output.AppendLine($"_b{element.Id} := {BoxCall(element, visiting, bindOutputs: true)};{outputMarks}{notes}{Suffix(element)}");
                    }
                    else if (notes.Length > 0 || outputMarks.Length > 0)
                    {
                        output.AppendLine($"(* box {element.BoxType} {element.Id}, written in its consumer:{outputMarks}{notes} *){Suffix(element)}");
                    }
                    break;
                }
                case "CFCOutputElement":
                {
                    var target = r.Val(Obj(x, "Text"), "Text") is { Length: > 0 } t ? t : "?";
                    if (element.Inputs.FirstOrDefault() is not { } pin)
                    {
                        output.AppendLine($"{target} := (* no input pin *);{Suffix(element)}");
                        break;
                    }
                    var value = Source(pin.Id, []);
                    if (Negated(pin))
                        value = $"NOT ({value})";
                    var setReset = r.Val(pin.Element, "SetReset");
                    var line = setReset switch
                    {
                        null or "None" => $"{target} := {value};",
                        "Set" => $"{target} S= {value};",
                        "Reset" => $"{target} R= {value};",
                        _ => $"{target} := {value}; (* SetReset {setReset} *)",
                    };
                    output.AppendLine(line + Suffix(element));
                    break;
                }
                case "CFCComment" or "CFCCommentElement":
                {
                    var textValue = x.Descendants("v").FirstOrDefault(v => (string?)v.Attribute("n") == "Text");
                    r.Mark(textValue);
                    Comment(output, "", textValue is null ? null : Unquote(textValue.Value));
                    break;
                }
                case "CFCReturnElement":
                {
                    var condition = element.Inputs.FirstOrDefault() is { } pin ? Argument(pin, []) : null;
                    output.AppendLine((condition is null or "(* unconnected *)" ? "RETURN;" : $"IF {condition} THEN RETURN; END_IF") + Suffix(element));
                    break;
                }
                case "CFCJumpElement":
                {
                    // Stored shape captured from XAE 3.1.4024.78 and 3.1.4026.27 (docs/GRAPHICAL_PROBES.md, section 6).
                    var label = r.Val(Obj(x, "Text"), "Text") is { Length: > 0 } l ? l : "?";
                    var condition = element.Inputs.FirstOrDefault() is { } pin ? Argument(pin, []) : null;
                    output.AppendLine((condition is null or "(* unconnected *)" ? $"JMP {label};" : $"IF {condition} THEN JMP {label}; END_IF") + Suffix(element));
                    break;
                }
                case "CFCLabelElement":
                {
                    var label = r.Val(Obj(x, "Text"), "Text") is { Length: > 0 } l ? l : "?";
                    output.AppendLine($"{label}:{Suffix(element)}");
                    break;
                }
                default:
                {
                    var text = r.Val(Obj(x, "Text"), "Text");
                    var inputs = element.Inputs.Select(p => Argument(p, [])).ToList();
                    output.AppendLine($"(* unrendered {element.Type}{(string.IsNullOrEmpty(text) ? "" : " " + text)}{(inputs.Count > 0 ? " from " + string.Join(", ", inputs) : "")} *){Suffix(element)}");
                    break;
                }
            }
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

    // ---- SFC ---------------------------------------------------------------------------------------------

    private sealed class SfcWriter(StringBuilder output, ArchiveReader r)
    {
        public void Write(XElement root)
        {
            var segment = Obj(root, "Root");
            if (segment is null)
            {
                output.AppendLine("(* no SFC root segment *)");
                return;
            }
            WriteSegment(segment, "");
        }

        private void WriteSegment(XElement segment, string indent)
        {
            foreach (var element in List(Obj(segment, "ElementList"), "InnerList").Where(e => e.Name == "o"))
            {
                var type = TypeOf(element);
                var name = Attribute(element, SfcName);
                var comment = Attribute(element, SfcComment);
                switch (type)
                {
                    case "SFCStep":
                        var initialValue = Attribute(element, SfcInitialStep);
                        var initial = initialValue == "TRUE";
                        if (initialValue is not (null or "TRUE" or "FALSE"))
                            output.AppendLine($"{indent}(* initial-step attribute {initialValue} *)");
                        var actions = new List<string>();
                        foreach (var a in Attributes(element))
                        {
                            if (Raw(a, "AttributeId") is not { } id || id.Trim('{', '}') is SfcName or SfcComment or SfcInitialStep)
                                continue;
                            // Attributes other than name, comment and initial flag: shown by their GUID until their meaning is known.
                            r.Val(a, "AttributeId");
                            actions.Add($"attr {id} = {r.Val(Obj(a, "Value"), "Value") ?? "null"}");
                        }
                        var embedded = new[] { "EmbeddedEntryAction", "EmbeddedMainAction", "EmbeddedExitAction" }
                            .Where(n => element.Elements().Any(e => (string?)e.Attribute("n") == n && e.Name != "n"))
                            .Select(n => n.Replace("Embedded", "").Replace("Action", "").ToLowerInvariant() + " (embedded)");
                        var all = actions.Concat(embedded).ToList();
                        output.AppendLine($"{indent}{(initial ? "INITIAL_STEP" : "STEP")} {name}{(all.Count > 0 ? ": " + string.Join(", ", all) : "")}");
                        break;
                    case "SFCTransition":
                        output.AppendLine($"{indent}  TRANSITION {name}");
                        break;
                    case "SFCJump":
                        output.AppendLine($"{indent}  JUMP {name}");
                        break;
                    default:
                        var branches = element.Descendants("o").Where(o => TypeOf(o) == "SFCSegment" && o.Parent?.Ancestors("o").FirstOrDefault() == element).ToList();
                        if (branches.Count > 0)
                        {
                            output.AppendLine($"{indent}{type.Replace("SFC", "").ToUpperInvariant()} {{");
                            var n = 0;
                            foreach (var branch in branches)
                            {
                                output.AppendLine($"{indent}  branch {++n}:");
                                WriteSegment(branch, indent + "    ");
                            }
                            output.AppendLine($"{indent}}}");
                        }
                        else
                        {
                            output.AppendLine($"{indent}(* unrendered {type}{(string.IsNullOrEmpty(name) ? "" : " " + name)} *)");
                        }
                        break;
                }
                Comment(output, indent + "  ", comment);
            }
        }

        private static IEnumerable<XElement> Attributes(XElement element)
            => element.Elements("l2").Where(l => (string?)l.Attribute("n") == "Attributes").Elements("o");

        private string? Attribute(XElement element, string guid)
        {
            var attribute = Attributes(element)
                .FirstOrDefault(a => Raw(a, "AttributeId")?.Trim('{', '}').Equals(guid, StringComparison.OrdinalIgnoreCase) == true);
            if (attribute is null)
                return null;
            r.Val(attribute, "AttributeId");
            return r.Val(Obj(attribute, "Value"), "Value");
        }
    }
}
