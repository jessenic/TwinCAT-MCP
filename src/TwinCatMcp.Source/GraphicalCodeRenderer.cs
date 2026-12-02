using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>
/// Renders graphical PLC bodies as readable, ST-like text so an agent can follow the logic. TwinCAT stores
/// FBD and LD (both "NWL", told apart by DefaultViewMode), SFC and CFC as a serialized object archive:
/// &lt;o&gt; objects with n (field name) and t (type), &lt;v&gt; values (strings quoted), &lt;l2&gt; lists whose cet names the
/// element type, &lt;n/&gt; for null. The rendering is for reading only; the XML stays the source of truth.
///
/// Formats were taken from real projects: FBD/LD box trees (BoxTreeAssign/Box/Operand/Parallel/Demux), CFC
/// item lists (boxes, input/output elements, pin connections) and SFC segments (steps, transitions, jumps, with
/// GUID-keyed attributes). Anything not recognised is rendered as a marked placeholder, never dropped silently.
/// </summary>
public static class GraphicalCodeRenderer
{
    // SFC element attributes (AttributeId GUIDs): the element's text (step name, transition condition, jump
    // target), its comment, and whether a step is the initial step.
    private const string SfcName = "38391c6d-6d4a-42f8-8ee7-9f45e5adafa8";
    private const string SfcComment = "7d894980-aeea-405c-a0f6-e2b26429c58f";
    private const string SfcInitialStep = "6844a48e-46c2-4cc8-a185-a478f3b99cc0";

    /// <summary>
    /// The language of a graphical body: "FBD" or "LD" (NWL), "SFC", "CFC", or the root tag for anything else;
    /// null for Structured Text (or empty).
    /// </summary>
    public static string? LanguageOf(string? implementation)
    {
        var root = RootTag(implementation);
        if (root is null)
            return null;
        if (!root.Equals("NWL", StringComparison.OrdinalIgnoreCase))
            return root.ToUpperInvariant();

        var view = implementation!.IndexOf("\"DefaultViewMode\">\"", StringComparison.Ordinal) is var i and >= 0
            ? implementation.Substring(i + 19, Math.Min(3, implementation.Length - i - 19))
            : "";
        return view.StartsWith("Ld", StringComparison.OrdinalIgnoreCase) ? "LD" : "FBD";
    }

    /// <summary>The XML root tag of a graphical body (NWL, SFC, CFC, ...), or null for Structured Text.</summary>
    public static string? RootTag(string? implementation)
    {
        if (string.IsNullOrEmpty(implementation))
            return null;
        var text = implementation.TrimStart();
        if (!text.StartsWith('<') || text.StartsWith("<!", StringComparison.Ordinal) || text.StartsWith("<?", StringComparison.Ordinal))
            return null;
        var end = 1;
        while (end < text.Length && char.IsLetterOrDigit(text[end]))
            end++;
        return end > 1 ? text[1..end] : null;
    }

    /// <summary>Readable text for a graphical body, or null when it isn't one (or can't be parsed).</summary>
    public static string? Render(string? implementation) => Render(implementation, firstNetworkNumber: 1);

    /// <summary>The same, with the number the first FBD/LD network gets in its header (for a single network of a larger body).</summary>
    public static string? Render(string? implementation, int firstNetworkNumber)
    {
        var root = RootTag(implementation);
        if (root is null)
            return null;

        XElement data;
        try
        {
            data = XElement.Parse(implementation!.Trim()).Element("XmlArchive")?.Element("Data")?.Element("o")
                ?? throw new FormatException("No XmlArchive data object.");
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException)
        {
            return $"(* {root} body could not be parsed: {ex.Message} *)";
        }

        var output = new StringBuilder();
        switch (root.ToUpperInvariant())
        {
            case "NWL": new NwlWriter(output).Write(data, firstNetworkNumber); break;
            case "CFC":
                var cfc = new CfcWriter(output);
                cfc.Write(data);
                if (cfc.UsedPositionalPins)
                    output.AppendLine("// inN/outN: pins with the block's default names, which the project does not store; numbered by position.");
                break;
            case "SFC": WriteSfc(output, data); break;
            default: output.AppendLine($"(* {root} bodies are not rendered; read the XML. *)"); break;
        }
        return output.ToString().TrimEnd() + Environment.NewLine;
    }

    // ---- archive helpers -------------------------------------------------------------------------------

    private static XElement? Obj(XElement? o, string name) => o?.Elements("o").FirstOrDefault(e => (string?)e.Attribute("n") == name);

    private static IEnumerable<XElement> List(XElement? o, string name)
        => o?.Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == name)?.Elements() ?? [];

    private static string? Val(XElement? o, string name)
    {
        var v = o?.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == name);
        return v is null ? null : Unquote(v.Value);
    }

    private static string Unquote(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1].Replace("\"\"", "\"") : value;

    /// <summary>An element's archive type: its own t, or the cet of the list holding it.</summary>
    private static string TypeOf(XElement e)
        => (string?)e.Attribute("t") ?? (string?)e.Parent?.Attribute("cet") ?? e.Name.LocalName;

    private static int FlagsOf(XElement? o)
        => int.TryParse(Val(Obj(o, "Flags"), "Flags"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;

    private static void Comment(StringBuilder output, string indent, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        foreach (var line in text.Replace("\r", "").Split('\n'))
            output.AppendLine($"{indent}// {line}");
    }

    // ---- FBD / LD ----------------------------------------------------------------------------------------

    private sealed class NwlWriter(StringBuilder output)
    {
        private readonly Dictionary<string, string> _demux = [];
        private readonly List<string> _notes = [];

        public void Write(XElement root, int firstNumber = 1)
        {
            Comment(output, "", Val(root, "NetworkListComment"));
            var number = firstNumber - 1;
            var any = false;
            foreach (var network in List(root, "NetworkList").Where(e => e.Name == "o"))
            {
                number++;
                any = true;
                var title = Val(network, "Title");
                var label = Val(network, "Label");
                var header = new StringBuilder($"// ---- Network {number}");
                if (!string.IsNullOrEmpty(title)) header.Append(": ").Append(title);
                if (!string.IsNullOrEmpty(label)) header.Append($"  [label {label}]");
                if (Val(network, "OutCommented") == "true") header.Append("  (commented out)");
                output.AppendLine(header.ToString());
                Comment(output, "", Val(network, "Comment"));

                _demux.Clear();
                foreach (var item in List(network, "NetworkItems").Where(e => e.Name == "o"))
                    WriteItem(item);
                foreach (var note in _notes)
                    output.AppendLine(note);
                _notes.Clear();
            }

            if (!any)
                output.AppendLine("(* no networks *)");
        }

        private void WriteItem(XElement item)
        {
            var type = TypeOf(item);
            var pre = new List<string>();
            switch (type)
            {
                case "BoxTreeAssign":
                {
                    var value = Expr(Obj(item, "RValue"), pre);
                    var targets = List(Obj(item, "OutputItems"), "OutputItems").Where(e => e.Name == "o").ToList();
                    foreach (var line in pre)
                        output.AppendLine(line);
                    foreach (var target in targets)
                    {
                        var name = Val(target, "Operand");
                        if (string.IsNullOrEmpty(name) || value is null)
                            continue;
                        // Coil flags: 1 negated, 2 set, 3 (set + 1) reset — checked against PLCopen exports,
                        // which show the same coils as storage="set" / storage="reset".
                        output.AppendLine(Store(name, FlagsOf(target), value));
                    }
                    if (targets.Count == 0 && value is not null && pre.Count == 0)
                        output.AppendLine($"(* result not assigned: {value} *)");
                    break;
                }
                case "BoxTreeDemux":
                    // A shared rung condition: evaluated once, reused by the following assignments.
                    if (Val(item, "VarId") is { } id && Obj(item, "Input") is { } input)
                    {
                        _demux[id] = Expr(input, pre) ?? "?";
                        foreach (var line in pre)
                            output.AppendLine(line);
                    }
                    break;
                case "BoxTreeBox":
                {
                    // A box on its own: usually a function block, program or action call without an assignment.
                    var value = Expr(item, pre);
                    foreach (var line in pre)
                        output.AppendLine(line);
                    if (value is not null && pre.Count == 0)
                        output.AppendLine($"{value};");  // a function or operator whose result is not used
                    break;
                }
                case "BoxTreeTerminator":
                    break;
                default:
                    var detail = Val(item, "Label") ?? Val(item, "Operand") ?? Val(item, "BoxType");
                    output.AppendLine($"(* {type}{(detail is null ? "" : " " + detail)} *)");
                    break;
            }
        }

        private string? Expr(XElement? node, List<string> pre)
        {
            if (node is null || node.Name == "n")
                return null;

            switch (TypeOf(node))
            {
                case "BoxTreeOperand":
                    return Operand(Obj(node, "Operand"));
                case "Operand":
                    return Operand(node);
                case "BoxTreeParallel":
                    var branches = List(node, "Trees").Select(t => Expr(t, pre)).Where(e => !string.IsNullOrEmpty(e)).ToList();
                    return branches.Count switch { 0 => null, 1 => branches[0], _ => "(" + string.Join(" OR ", branches) + ")" };
                case "BoxTreeDemux":
                    if (Obj(node, "Input") is { } input)
                        return Expr(input, pre);
                    return Val(node, "VarId") is { } id && _demux.TryGetValue(id, out var shared) ? shared : "(* rung condition *)";
                case "BoxTreeBox":
                    return Box(node, pre);
                case "BoxTreeAssign":
                {
                    // An assignment in the middle of a network: store the value, then pass it on.
                    var value = Expr(Obj(node, "RValue"), pre);
                    if (value is null)
                        return null;
                    foreach (var target in List(Obj(node, "OutputItems"), "OutputItems").Where(e => e.Name == "o"))
                    {
                        if (Val(target, "Operand") is { Length: > 0 } name)
                            pre.Add(Store(name, FlagsOf(target), value));
                    }
                    return value;
                }
                case "BoxTreeTerminator":
                    return null;
                default:
                    return $"(* {TypeOf(node)} *)";
            }
        }

        /// <summary>
        /// A value stored in a variable (a coil, an assignment in the middle of a network, a box output written to
        /// a variable). Flags: 1 negated, 2 set, 3 (set + 1) reset; checked against PLCopen exports, which show
        /// the same coils as storage="set" / storage="reset".
        /// </summary>
        private static string Store(string name, int flags, string value)
            => (flags & 2) != 0
                ? (flags & 1) != 0 ? $"{name} R= {value};" : $"{name} S= {value};"
                : (flags & 1) != 0 ? $"{name} := NOT ({value});"
                : $"{name} := {value};";

        private static string? Operand(XElement? operand)
        {
            var name = Val(operand, "Operand");
            if (string.IsNullOrEmpty(name))
                return null;
            return (FlagsOf(operand) & 1) != 0 ? $"NOT {name}" : name;
        }

        private string? Box(XElement box, List<string> pre)
        {
            var boxType = Val(box, "BoxType") ?? "?";
            var callType = Val(box, "CallType") ?? "";
            var instance = Val(Obj(box, "Instance"), "Operand");
            var inputNames = List(Obj(box, "InputParam"), "Names").Select(e => e.Value).ToList();
            var outputNames = List(Obj(box, "OutputParam"), "Names").Select(e => e.Value).ToList();
            // Per-input negations: a list parallel to InputItems (null when no input of the box is negated that way;
            // a negated plain operand carries the bit on the operand itself).
            var inputFlags = List(box, "InputFlags").Select(f => int.TryParse(Val(f, "Flags"), out var v) ? v : 0).ToList();
            // An InputFlags list that is there (even an empty one) must have one entry per input; null is "no negations".
            var hasFlagList = box.Elements("l2").Any(e => (string?)e.Attribute("n") == "InputFlags");

            var args = new List<string?>();
            var index = 0;
            foreach (var input in List(box, "InputItems"))
            {
                var value = Expr(input, pre);
                if (value is not null && index < inputFlags.Count && (inputFlags[index] & 1) != 0)
                    value = $"NOT ({value})";
                args.Add(value);
                index++;
            }
            if (hasFlagList && inputFlags.Count != index)
                _notes.Add($"(* WARNING: box {boxType} has {index} input(s) but {inputFlags.Count} InputFlags entries; the negations shown may not match the diagram *)");

            // EN boxes: the first input is the enable condition (named EN), and ENO is the first output.
            string? enable = null;
            if (Val(box, "EN") == "true" && args.Count > 0)
            {
                enable = args[0];
                args.RemoveAt(0);
                if (inputNames.Count > 0) inputNames.RemoveAt(0);
            }

            string Named() => string.Join(", ", args
                .Select((a, i) => (a, i))
                .Where(x => x.a is not null)
                .Select(x => x.i < inputNames.Count && !string.IsNullOrEmpty(inputNames[x.i]) ? $"{inputNames[x.i]} := {x.a}" : x.a));

            var statements = new List<string>();
            string? main;

            if (Val(box, "ProvidesSTSnippet") == "true")
            {
                // EXECUTE box: embedded ST lines, run while the enable is true.
                statements.AddRange((Obj(box, "STSnippet")?.Descendants("v") ?? [])
                    .Where(v => (string?)v.Attribute("n") == "Text")
                    .Select(v => Unquote(v.Value)));
                main = enable;
            }
            else
            {
                string? value;
                string? target = null;
                switch (callType)
                {
                    case "FunctionBlock":
                        target = string.IsNullOrEmpty(instance) ? boxType : instance;
                        statements.Add($"{target}({Named()});");
                        value = null;
                        break;
                    case "Program" or "Action" or "Method":
                        statements.Add($"{(string.IsNullOrEmpty(instance) ? boxType : instance + "." + boxType)}({Named()});");
                        value = null;
                        break;
                    case "Function":
                        value = $"{boxType}({Named()})";
                        break;
                    default:
                        // CallType holds the operator itself for operator boxes (And, Or, Gt, Move, None for conversions).
                        value = OperatorExpr(boxType, args.Where(a => a is not null).Cast<string>().ToList());
                        break;
                }

                // Box outputs: a null entry is the output that continues the network; an operand entry stores
                // that output in a variable directly.
                main = null;
                var k = 0;
                foreach (var output in List(Obj(box, "OutputItems"), "OutputItems"))
                {
                    var outName = k < outputNames.Count ? outputNames[k] : "";
                    var carries = outName.Equals("ENO", StringComparison.OrdinalIgnoreCase) ? enable ?? "TRUE"
                        : target is not null ? $"{target}.{(string.IsNullOrEmpty(outName) ? $"out{k + 1}" : outName)}"
                        : value;
                    if (output.Name == "n")
                        main ??= carries;
                    else if (Val(output, "Operand") is { Length: > 0 } variable && carries is not null)
                        statements.Add(Store(variable, FlagsOf(output), carries));
                    k++;
                }
                if (main is null && k == 0)
                    main = value;
            }

            if (enable is not null && statements.Count > 0)
            {
                pre.Add($"IF {enable} THEN");
                pre.AddRange(statements.Select(s => "    " + s));
                pre.Add("END_IF");
            }
            else
            {
                pre.AddRange(statements);
            }

            // The box's own Flags bit 1 negates the output that continues the network: a negated connection
            // between two boxes is stored on the inner box (a PLCopen export shows it as Out1 negated="true"),
            // not in the outer box's InputFlags.
            if (main is not null && (FlagsOf(box) & 1) != 0)
                main = $"NOT ({main})";
            return main;
        }

        private static string OperatorExpr(string boxType, List<string> args)
        {
            var infix = boxType.ToUpperInvariant() switch
            {
                "AND" => " AND ", "OR" => " OR ", "XOR" => " XOR ",
                "ADD" => " + ", "SUB" => " - ", "MUL" => " * ", "DIV" => " / ", "MOD" => " MOD ",
                "GT" => " > ", "GE" => " >= ", "LT" => " < ", "LE" => " <= ", "EQ" => " = ", "NE" => " <> ",
                _ => null,
            };

            if (boxType.Equals("MOVE", StringComparison.OrdinalIgnoreCase) && args.Count == 1)
                return args[0];
            if (boxType.Equals("NOT", StringComparison.OrdinalIgnoreCase) && args.Count == 1)
                return $"NOT ({args[0]})";
            if (infix is null)
                return $"{boxType}({string.Join(", ", args)})";
            return args.Count switch
            {
                0 => boxType,
                1 => args[0],
                _ => "(" + string.Join(infix, args.Select(a => a.Contains(' ') && !a.StartsWith('(') && !a.StartsWith("NOT ", StringComparison.Ordinal) ? $"({a})" : a)) + ")",
            };
        }
    }

    // ---- CFC ---------------------------------------------------------------------------------------------

    private sealed class CfcWriter(StringBuilder output)
    {
        private readonly Dictionary<string, string> _pinSource = [];   // output pin id -> expression it carries
        private readonly Dictionary<string, string> _connections = [];  // destination pin id -> source pin id
        private readonly Dictionary<string, bool> _negatedInputs = [];

        public void Write(XElement root)
        {
            var items = List(Obj(root, "Items"), "InnerList").Where(e => e.Name == "o").ToList();
            if (items.Count == 0)
            {
                output.AppendLine("(* empty CFC *)");
                return;
            }

            foreach (var connection in items.Where(i => TypeOf(i) == "CFCConnection"))
            {
                if (Val(connection, "DestPinId") is { } dest && Val(connection, "SourcePinId") is { } source)
                    _connections[dest.TrimEnd('L')] = source.TrimEnd('L');
            }

            // Pass 1: what every output pin carries (input elements give a variable, boxes their outputs).
            var boxes = new List<(XElement Box, string Type, string? Instance, List<(string Id, string Name, bool Negated)> Inputs)>();
            foreach (var item in items)
            {
                switch (TypeOf(item))
                {
                    case "CFCInputElement":
                        var text = Val(Obj(item, "Text"), "Text") ?? "?";
                        foreach (var pin in Pins(item))
                            _pinSource[pin.Id] = pin.Negated ? $"NOT {text}" : text;
                        break;
                    case "CFCBoxElement":
                    {
                        var texts = List(Obj(item, "Texts"), "InnerList").Select(t => Val(t, "Text") ?? "").ToList();
                        var inputs = List(Obj(item, "Inputs"), "InnerList").ToList();
                        var outputs = List(Obj(item, "Outputs"), "InnerList").ToList();
                        var inputNames = texts.Take(inputs.Count).ToList();
                        var outputNames = texts.Skip(inputs.Count).Take(outputs.Count).ToList();
                        var type = texts.ElementAtOrDefault(inputs.Count + outputs.Count) ?? "?";
                        var instance = texts.ElementAtOrDefault(inputs.Count + outputs.Count + 1);
                        if (string.IsNullOrEmpty(instance)) instance = null;

                        // Pin names equal to the block's defaults are stored as "": the real names live in the block's
                        // type, not in this POU. Those pins are numbered by position (in1, out1) instead of guessed.
                        var inputPins = inputs.Select((p, i) => (Val(p, "Id")?.TrimEnd('L') ?? "", PinName(inputNames.ElementAtOrDefault(i), "in", i), Val(p, "Negated") == "true")).ToList();
                        boxes.Add((item, type, instance, inputPins));
                        for (var k = 0; k < outputs.Count; k++)
                        {
                            var id = Val(outputs[k], "Id")?.TrimEnd('L') ?? "";
                            var outName = PinName(outputNames.ElementAtOrDefault(k), "out", k);
                            _pinSource[id] = instance is not null ? $"{instance}.{outName}" : $"@box:{boxes.Count - 1}:{k}";
                        }
                        break;
                    }
                }
            }

            // Pass 2: function-block calls in item order, then the assignments of the output elements.
            string Source(string destPin, int depth)
            {
                if (depth > 30 || !_connections.TryGetValue(destPin, out var source) || !_pinSource.TryGetValue(source.TrimEnd('L'), out var expr))
                    return "(* unconnected *)";
                if (expr.StartsWith("@box:", StringComparison.Ordinal))
                {
                    var index = int.Parse(expr.Split(':')[1], CultureInfo.InvariantCulture);
                    var (_, type, _, inputs) = boxes[index];
                    var args = inputs.Select(p => Neg(Source(p.Id, depth + 1), p.Negated)).ToList();
                    return OperatorLike(type, args);
                }
                return expr;
            }

            // Unconnected inputs are left out of calls, as an FB keeps its previous input value.
            foreach (var (_, type, instance, inputs) in boxes.Where(b => b.Instance is not null))
                output.AppendLine($"{instance}({string.Join(", ", inputs.Where(p => _connections.ContainsKey(p.Id)).Select(p => $"{p.Name} := {Neg(Source(p.Id, 0), p.Negated)}"))});  // {type}");

            foreach (var item in items)
            {
                switch (TypeOf(item))
                {
                    case "CFCOutputElement":
                        var target = Val(Obj(item, "Text"), "Text") ?? "?";
                        var pin = Obj(item, "Input");
                        var id = Val(pin, "Id")?.TrimEnd('L') ?? "";
                        output.AppendLine($"{target} := {Neg(Source(id, 0), Val(pin, "Negated") == "true")};");
                        break;
                    case "CFCComment" or "CFCCommentElement":
                        var textValue = item.Descendants("v").FirstOrDefault(v => (string?)v.Attribute("n") == "Text");
                        Comment(output, "", textValue is null ? null : Unquote(textValue.Value));
                        break;
                    case "CFCReturnElement":
                        var condition = Obj(item, "Input") is { } returnPin && Val(returnPin, "Id") is { } returnId ? Source(returnId.TrimEnd('L'), 0) : null;
                        output.AppendLine(condition is null or "(* unconnected *)" ? "RETURN;" : $"IF {condition} THEN RETURN; END_IF");
                        break;
                    case "CFCInputElement" or "CFCBoxElement" or "CFCConnection":
                        break;
                    default:
                        output.AppendLine($"(* {TypeOf(item)} *)");
                        break;
                }
            }
        }

        private bool _positionalPins;

        private string PinName(string? stored, string prefix, int index)
        {
            if (!string.IsNullOrEmpty(stored))
                return stored;
            _positionalPins = true;
            return $"{prefix}{index + 1}";
        }

        public bool UsedPositionalPins => _positionalPins;

        private static IEnumerable<(string Id, bool Negated)> Pins(XElement element)
            => element.Descendants("o")
                .Where(o => TypeOf(o).EndsWith("OutputPin", StringComparison.Ordinal))
                .Select(o => (Val(o, "Id")?.TrimEnd('L') ?? "", Val(o, "Negated") == "true"));

        private static string Neg(string value, bool negated) => negated ? $"NOT ({value})" : value;

        private static string OperatorLike(string type, List<string> args) => type.ToUpperInvariant() switch
        {
            "AND" => "(" + string.Join(" AND ", args) + ")",
            "OR" => "(" + string.Join(" OR ", args) + ")",
            "XOR" => "(" + string.Join(" XOR ", args) + ")",
            "ADD" => "(" + string.Join(" + ", args) + ")",
            "MUL" => "(" + string.Join(" * ", args) + ")",
            "MOVE" when args.Count == 1 => args[0],
            "NOT" when args.Count == 1 => $"NOT ({args[0]})",
            _ => $"{type}({string.Join(", ", args)})",
        };
    }

    // ---- SFC ---------------------------------------------------------------------------------------------

    private static void WriteSfc(StringBuilder output, XElement root)
    {
        var segment = Obj(root, "Root");
        if (segment is null)
        {
            output.AppendLine("(* no SFC root segment *)");
            return;
        }
        WriteSfcSegment(output, segment, "");
    }

    private static void WriteSfcSegment(StringBuilder output, XElement segment, string indent)
    {
        foreach (var element in List(Obj(segment, "ElementList"), "InnerList").Where(e => e.Name == "o"))
        {
            var type = TypeOf(element);
            var name = SfcAttribute(element, SfcName);
            var comment = SfcAttribute(element, SfcComment);
            switch (type)
            {
                case "SFCStep":
                    var initial = SfcAttribute(element, SfcInitialStep) == "TRUE";
                    var actions = element.Elements("l2").Where(l => (string?)l.Attribute("n") == "Attributes").Elements("o")
                        .Where(a => Val(a, "AttributeId") is { } id && id.Trim('{', '}') is not SfcName and not SfcComment)
                        .Select(a => Val(Obj(a, "Value"), "Value"))
                        .Where(v => !string.IsNullOrEmpty(v) && v is not "TRUE" and not "FALSE" && !int.TryParse(v, out _))
                        .ToList();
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
                            WriteSfcSegment(output, branch, indent + "    ");
                        }
                        output.AppendLine($"{indent}}}");
                    }
                    else
                    {
                        output.AppendLine($"{indent}(* {type}{(string.IsNullOrEmpty(name) ? "" : " " + name)} *)");
                    }
                    break;
            }
            Comment(output, indent + "  ", comment);
        }
    }

    private static string? SfcAttribute(XElement element, string guid)
        => element.Elements("l2").Where(l => (string?)l.Attribute("n") == "Attributes").Elements("o")
            .FirstOrDefault(a => Val(a, "AttributeId")?.Trim('{', '}').Equals(guid, StringComparison.OrdinalIgnoreCase) == true)
            is { } attribute ? Val(Obj(attribute, "Value"), "Value") : null;
}
