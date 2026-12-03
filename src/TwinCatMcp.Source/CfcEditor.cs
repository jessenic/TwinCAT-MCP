using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// One semantic operation on a CFC body. Elements are named by their Id (from <see cref="CfcEditor.ListElements"/>),
/// or as "@n" for the element that operation n (1-based) of the same call added. Pins are named by their name
/// (IN, Q, EN) or their 1-based position among the element's inputs or outputs.
/// </summary>
public sealed record CfcElementOperation(
    [property: Description("cfc_add_box, cfc_add_input, cfc_add_output, cfc_connect, cfc_disconnect, cfc_delete_element, cfc_set_pin, cfc_set_text, cfc_move, " +
        "cfc_set_execution_order or cfc_clean.")]
    string Operation,
    [property: Description("The element's Id, or @n for the element operation n of this call added.")]
    string? ElementId = null,
    [property: Description("cfc_add_input: the variable or literal. cfc_add_output: the variable. cfc_set_text: the new text (for a box: the instance).")]
    string? Text = null,
    [property: Description("cfc_add_box: the type: an operator (AND, OR, XOR, NOT, ADD, SUB, MUL, DIV, GT, GE, EQ, NE, LE, LT, SEL, MUX, LIMIT, MOVE, MAX, MIN), " +
        "a function or function block of the project, a standard block (TON, TOF, TP, R_TRIG, F_TRIG, RS, SR, CTU, CTD, CTUD), or a library type with inputPins and outputPins.")]
    string? BoxType = null,
    [property: Description("cfc_add_box: the declared instance of a function block.")]
    string? Instance = null,
    [property: Description("cfc_add_box: the number of inputs of an extensible operator (AND, OR, XOR, ADD, MUL, MAX, MIN, MUX). Default 2 (MUX 3).")]
    int? InputCount = null,
    [property: Description("cfc_add_box for a library type the server cannot read: the input pin names in order. The result marks them unchecked.")]
    string[]? InputPins = null,
    [property: Description("cfc_add_box for a library type: the output pin names in order (a function's result first).")]
    string[]? OutputPins = null,
    [property: Description("cfc_add_box: give the box EN and ENO pins (first input and first output).")]
    bool? EnEno = null,
    [property: Description("cfc_set_pin: the pin, by name or 1-based number (EN counts).")]
    string? Pin = null,
    [property: Description("cfc_set_pin: true for an output pin. Default false (an input pin).")]
    bool? Output = null,
    [property: Description("cfc_connect, cfc_add_output: the element whose output feeds the connection.")]
    string? SourceElementId = null,
    [property: Description("cfc_connect, cfc_add_output: the output pin of the source, by name or 1-based number; may be left out when the element has one output.")]
    string? SourcePin = null,
    [property: Description("cfc_connect, cfc_add_input, cfc_disconnect: the element whose input takes the connection.")]
    string? DestElementId = null,
    [property: Description("cfc_connect, cfc_add_input, cfc_disconnect: the input pin of the destination, by name or 1-based number; may be left out when the element has one input.")]
    string? DestPin = null,
    [property: Description("cfc_disconnect: the connection's Id, instead of the destination.")]
    string? ConnectionId = null,
    [property: Description("cfc_set_pin, cfc_add_output: negate the pin.")]
    bool? Negated = null,
    [property: Description("cfc_set_pin, cfc_add_output: none, set or reset (output elements only).")]
    string? SetReset = null,
    [property: Description("cfc_move, and optionally the add operations: the position (grid units).")]
    int? X = null,
    [property: Description("cfc_move, and optionally the add operations: the position (grid units).")]
    int? Y = null,
    [property: Description("cfc_set_execution_order: the 1-based execution number the element gets.")]
    int? Order = null,
    [property: Description("cfc_set_execution_order: order every running element by data flow (a source before the elements it feeds); labels, jumps and returns stay where they are.")]
    bool? ByDataFlow = null,
    [property: Description("cfc_clean: must be true; cfc_clean removes every connection whose pins do not exist, and must be the only operation of its call.")]
    bool? Confirm = null);

/// <summary>What the CFC editor did.</summary>
/// <param name="Body">The new body, with the validator's TypeList repair.</param>
/// <param name="Notes">One line per change, with the Ids and execution numbers of new elements.</param>
/// <param name="Unchecked">Pins the server took from the caller without a declaration to check them against.</param>
/// <param name="Warnings">Validator warnings the edit introduces, and rule violations the stored body already has.</param>
/// <param name="Repairs">What the validator repaired (the TypeList).</param>
/// <param name="Removed">What the operations removed on purpose (elements and connections), one line each.</param>
/// <param name="RemovalCount">The number the removal guard counts; pass it as allowRemoval to the write.</param>
/// <param name="NewElementIds">The Ids of the elements the operations added, in order.</param>
public sealed record CfcEditResult(string Body, IReadOnlyList<string> Notes, IReadOnlyList<string> Unchecked, IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Repairs, IReadOnlyList<string> Removed, int RemovalCount, IReadOnlyList<long> NewElementIds);

/// <summary>An element of a CFC body as the read lists it for the operations.</summary>
/// <param name="Order">The execution number; 0 for inputs and comments, which do not run.</param>
/// <param name="Pins">Each pin: direction, name, Id, modifiers and where it is connected.</param>
public sealed record CfcElementInfo(long Id, string Kind, int Order, string Text, string? Instance, int? X, int? Y, IReadOnlyList<string> Pins);

/// <summary>
/// Semantic edits of a CFC body (hardening plan, section 6). The caller names elements and pins; the server allocates
/// Ids (one above the largest, in the one Id space of elements, pins, texts and connections) and positions (inputs
/// left of a box at the pin's row, outputs to its right, new boxes below the lowest occupied row, never on an occupied
/// position), builds the parts in XAE's lexical forms and keeps the execution order (the position in the element list).
/// After the operations the new body is checked against the stored one with <see cref="CfcValidator"/>: what the edit
/// introduces against the rules of section 4.3 is refused, what the stored body already had is reported. Removals
/// are counted by the removal guard; elements and connections the operations remove on purpose are listed.
///
/// The positions follow the corpus grid (inputs share the box's x, the box's first pin is two rows below its
/// top). Whether XAE lays them out the same way is not measured yet.
/// </summary>
public static class CfcEditor
{
    public static readonly IReadOnlyList<string> Operations =
    [
        "cfc_add_box", "cfc_add_input", "cfc_add_output", "cfc_connect", "cfc_disconnect", "cfc_delete_element", "cfc_set_pin", "cfc_set_text",
        "cfc_move", "cfc_set_execution_order", "cfc_clean",
    ];

    /// <summary>Operators the server builds without a declaration: inputs (default count) and whether more can be added.</summary>
    private static readonly Dictionary<string, (int Inputs, bool Extensible)> Operators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AND"] = (2, true), ["OR"] = (2, true), ["XOR"] = (2, true), ["ADD"] = (2, true), ["MUL"] = (2, true), ["MAX"] = (2, true), ["MIN"] = (2, true),
        ["MUX"] = (3, true), ["NOT"] = (1, false), ["SUB"] = (2, false), ["DIV"] = (2, false), ["MOD"] = (2, false),
        ["GT"] = (2, false), ["GE"] = (2, false), ["EQ"] = (2, false), ["NE"] = (2, false), ["LE"] = (2, false), ["LT"] = (2, false),
        ["SEL"] = (3, false), ["LIMIT"] = (3, false), ["MOVE"] = (1, false),
    };

    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>Rows between a box's top and its first pin, as stored in the corpus.</summary>
    private const int PinRowOffset = 2;

    /// <summary>Checks the arguments of the operations before anything is read.</summary>
    public static IReadOnlyList<CfcElementOperation> Normalize(IReadOnlyList<CfcElementOperation>? operations)
    {
        if (operations is null || operations.Count == 0)
            throw new ArgumentException("operations is empty.");
        if (operations.Count > 50)
            throw new ArgumentException("At most 50 operations go in one edit.");
        var result = new List<CfcElementOperation>();
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            var name = op.Operation?.Trim().ToLowerInvariant() ?? "";
            if (!name.StartsWith("cfc_", StringComparison.Ordinal) && Operations.Contains("cfc_" + name))
                name = "cfc_" + name;
            var where = $"operations[{i}] ({name})";
            if (!Operations.Contains(name))
                throw new ArgumentException($"operations[{i}]: operation must be one of {string.Join(", ", Operations)}.");
            switch (name)
            {
                case "cfc_add_box":
                    Need(op.BoxType, "boxType");
                    if (op.InputCount is < 1 or > 32)
                        throw new ArgumentException($"{where}: inputCount must be 1 to 32.");
                    break;
                case "cfc_add_input":
                    Need(op.Text, "text (the variable or literal)");
                    break;
                case "cfc_add_output":
                    Need(op.Text, "text (the variable)");
                    if (op.SetReset is not null)
                        _ = ParseSetReset(op.SetReset, where);
                    break;
                case "cfc_connect":
                    Need(op.SourceElementId, "sourceElementId");
                    Need(op.DestElementId, "destElementId");
                    break;
                case "cfc_disconnect":
                    if (string.IsNullOrWhiteSpace(op.ConnectionId) && string.IsNullOrWhiteSpace(op.DestElementId))
                        throw new ArgumentException($"{where}: give connectionId, or destElementId (and destPin).");
                    break;
                case "cfc_delete_element":
                    Need(op.ElementId, "elementId");
                    break;
                case "cfc_set_pin":
                    Need(op.ElementId, "elementId");
                    if (op.Negated is null && op.SetReset is null)
                        throw new ArgumentException($"{where}: give negated, setReset or both.");
                    if (op.SetReset is not null)
                        _ = ParseSetReset(op.SetReset, where);
                    break;
                case "cfc_set_text":
                    Need(op.ElementId, "elementId");
                    if (op.Text is null)
                        throw new ArgumentException($"{where}: needs text.");
                    break;
                case "cfc_move":
                    Need(op.ElementId, "elementId");
                    if (op.X is null || op.Y is null)
                        throw new ArgumentException($"{where}: needs x and y.");
                    break;
                case "cfc_set_execution_order":
                    if (op.ByDataFlow == true)
                    {
                        if (op.Order is not null)
                            throw new ArgumentException($"{where}: give order (with elementId) or byDataFlow, not both.");
                    }
                    else
                    {
                        Need(op.ElementId, "elementId");
                        if (op.Order is null or < 1)
                            throw new ArgumentException($"{where}: needs order (1-based), or byDataFlow=true.");
                    }
                    break;
                case "cfc_clean":
                    if (operations.Count > 1)
                        throw new ArgumentException($"{where}: cfc_clean removes connections and must be the only operation of its call.");
                    break;
            }
            result.Add(op with { Operation = name });

            void Need(string? value, string what)
            {
                if (string.IsNullOrWhiteSpace(value))
                    throw new ArgumentException($"{where}: needs {what}.");
            }
        }
        return result;
    }

    /// <summary>
    /// Applies the operations in order and checks the result against the stored body (<see cref="CfcValidator"/>,
    /// differential, and the removal guard). Throws <see cref="ArgumentException"/> when an operation cannot be done
    /// or the result breaks a rule the stored body does not break.
    /// </summary>
    /// <param name="declaration">The POU's declaration, for the instance check of the validator.</param>
    public static CfcEditResult Apply(string body, IReadOnlyList<CfcElementOperation> operations, PlcSymbolContext? symbols = null, string? declaration = null)
    {
        var ops = Normalize(operations);
        var state = new State(CfcDocument.Parse(body), symbols ?? PlcSymbolContext.Empty);
        for (var i = 0; i < ops.Count; i++)
        {
            state.Where = $"operations[{i}] ({ops[i].Operation})";
            state.Run(ops[i]);
            state.Doc.Refresh();
            state.Added.Add(state.LastAdded);
            state.LastAdded = null;
        }

        var newBody = state.Doc.Serialize();
        var check = CfcValidator.Check(body, newBody, null, declaration);
        if (check.Removal.Blocked && state.Removed.Count > 0)
            check = CfcValidator.Check(body, newBody, check.Removal.Count, declaration);
        var problems = check.Refused.Select(v => v.Text).ToList();
        if (check.Removal.Blocked)
            problems.Add(check.Removal.Message ?? "the edit removes elements or connections it did not name");
        if (problems.Count > 0)
            throw new ArgumentException("The edited body breaks rules the stored body does not break: " + string.Join(" | ", problems.Take(10)) +
                                        (problems.Count > 10 ? $" (+{problems.Count - 10} more)" : "") + ". Nothing was changed.");

        var warnings = check.Warnings.Select(v => v.Text).Concat(check.Existing.Select(v => "Already in the stored body: " + v.Text)).ToList();
        return new CfcEditResult(check.Body, state.Notes, state.Unchecked, warnings, check.Repairs, state.Removed, check.Removal.Count,
            state.Added.Where(id => id is not null).Select(id => id!.Value).ToList());
    }

    /// <summary>The elements with their pins, connections and execution numbers, for the read that precedes an edit.</summary>
    public static IReadOnlyList<CfcElementInfo> ListElements(string body)
    {
        var doc = CfcDocument.Parse(body);
        var result = new List<CfcElementInfo>();
        foreach (var e in doc.Elements)
        {
            var pins = new List<string>();
            foreach (var pin in e.Pins)
            {
                var modifiers = (pin.Negated ? " negated" : "") + (pin.SetReset is { } sr and not "None" ? " " + sr.ToLowerInvariant() : "");
                var from = doc.ConnectionsTo(pin.Id).Select(c => doc.Pins.TryGetValue(c.SourcePinId, out var s) ? $"from {s.Owner.Id} {s.Label}" : $"from missing pin {c.SourcePinId}");
                var to = doc.ConnectionsFrom(pin.Id).Select(c => doc.Pins.TryGetValue(c.DestPinId, out var d) ? $"to {d.Owner.Id} {d.Label}" : $"to missing pin {c.DestPinId}");
                var links = pin.IsInOut ? from.Concat(to) : pin.IsInput ? from : to;
                var linked = string.Join(", ", links);
                var side = pin.IsInOut ? "inout" : pin.IsInput ? "in" : "out";
                pins.Add($"{side} {pin.Label} (pin {pin.Id}){modifiers}{(linked.Length > 0 ? ": " + linked : pin.IsInput ? ": open" : "")}");
            }
            result.Add(new CfcElementInfo(e.Id, e.Kind.ToString().ToLowerInvariant(), e.Order, e.Text, e.Kind == CfcElementKind.Box && e.Instance.Length > 0 ? e.Instance : null,
                e.Bounds?.X, e.Bounds?.Y, pins));
        }
        return result;
    }

    internal static string ParseSetReset(string value, string where) => value.Trim().ToLowerInvariant() switch
    {
        "none" or "" => "None",
        "set" or "s" => "Set",
        "reset" or "r" => "Reset",
        _ => throw new ArgumentException($"{where}: setReset must be none, set or reset."),
    };

    // ---- the operations -----------------------------------------------------------------------------------

    private sealed class State(CfcDocument doc, PlcSymbolContext symbols)
    {
        public CfcDocument Doc { get; } = doc;
        public PlcSymbolContext Symbols { get; } = symbols;
        public List<string> Notes { get; } = [];
        public List<string> Unchecked { get; } = [];
        public List<string> Removed { get; } = [];
        public List<long?> Added { get; } = [];
        public long? LastAdded { get; set; }
        public string Where { get; set; } = "";
        private CfcDocument.Shape? _shape;
        private CfcDocument.Shape Shape => _shape ??= Doc.DetectShape();

        public ArgumentException Error(string message) => new($"{Where}: {message}");

        public void Run(CfcElementOperation op)
        {
            switch (op.Operation)
            {
                case "cfc_add_box": AddBox(op); break;
                case "cfc_add_input": AddInput(op); break;
                case "cfc_add_output": AddOutput(op); break;
                case "cfc_connect": Connect(op); break;
                case "cfc_disconnect": Disconnect(op); break;
                case "cfc_delete_element": Delete(op); break;
                case "cfc_set_pin": SetPin(op); break;
                case "cfc_set_text": SetText(op); break;
                case "cfc_move": Move(op); break;
                case "cfc_set_execution_order": SetOrder(op); break;
                case "cfc_clean": Clean(op); break;
                default: throw Error("unknown operation.");
            }
        }

        // ---- addressing ----

        public CfcElement Element(string? reference, string what = "elementId")
        {
            var text = reference?.Trim() ?? "";
            long id;
            if (text.StartsWith('@'))
            {
                if (!int.TryParse(text[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > Added.Count || Added[n - 1] is not { } added)
                    throw Error($"{what} {text}: operation {text[1..]} of this call did not add an element (only earlier operations can be named).");
                id = added;
            }
            else
            {
                id = CfcDocument.ParseId(text.EndsWith('L') ? text : text + "L");
                if (id < 0)
                    throw Error($"{what} '{text}' is not an element Id.");
            }
            var matches = Doc.Elements.Where(e => e.Id == id).ToList();
            if (matches.Count == 0)
                throw Error($"no element has Id {id}{(Doc.Pins.ContainsKey(id) ? $" (it is a pin of {Doc.Pins[id].Owner.Describe()} {Doc.Pins[id].Owner.Id})" : "")}.");
            if (matches.Count > 1)
                throw Error($"{matches.Count} elements have Id {id}; the body has duplicate Ids, edit it as XML.");
            return matches[0];
        }

        public CfcPin PinOf(CfcElement element, string? pin, bool input)
        {
            var pins = input ? element.Inputs : element.Outputs;
            var side = input ? "input" : "output";
            if (pins.Count == 0)
                throw Error($"{element.Describe()} ({element.Id}) has no {side} pin.");
            if (string.IsNullOrWhiteSpace(pin))
            {
                var data = element.EnEno && pins.Count > 1 ? pins.Skip(1).ToList() : pins;
                if (data.Count == 1)
                    return data[0];
                throw Error($"{element.Describe()} ({element.Id}) has {pins.Count} {side} pins ({string.Join(", ", pins.Select(p => p.Label))}); name one.");
            }
            var t = pin.Trim();
            if (int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return number >= 1 && number <= pins.Count ? pins[number - 1] : throw Error($"{element.Describe()} ({element.Id}) has {pins.Count} {side} pin(s); {side} {number} does not exist.");
            return pins.FirstOrDefault(p => string.Equals(p.Name, t, StringComparison.OrdinalIgnoreCase))
                   ?? throw Error($"{element.Describe()} ({element.Id}) has no {side} pin {t} (it has {string.Join(", ", pins.Select(p => p.Label))}).");
        }

        // ---- layout ----

        /// <summary>
        /// The area an element takes: a box (composer, selector) its rectangle from the stored position, a comment its
        /// stored size, any other element its position only. Inputs and outputs are stored at the point where they
        /// touch the box (the corpus: 694 of 700 inputs share the box's x), so a point on a box's edge is free.
        /// </summary>
        private static (int X, int Y, int Width, int Height)? Area(CfcElement e)
        {
            if (e.Bounds is not { } b)
                return null;
            if (e.Kind is CfcElementKind.Box or CfcElementKind.Composer or CfcElementKind.Selector)
                return (b.X, b.Y, Width(e), Height(e));
            return (b.X, b.Y, Math.Max(0, b.Width), Math.Max(0, b.Height));
        }

        /// <summary>Whether a new element at <paramref name="x"/>, <paramref name="y"/> (with a size for a box) overlaps an existing one.</summary>
        private static bool Taken(List<(int X, int Y, int Width, int Height)> areas, int x, int y, int width, int height)
        {
            foreach (var a in areas)
            {
                if (a.X == x && a.Y == y)
                    return true;
                // A point inside a rectangle (its edges are where pins and their inputs and outputs sit).
                if (width == 0 && a.Width > 0 && x > a.X && x < a.X + a.Width && y >= a.Y && y < a.Y + Math.Max(1, a.Height))
                    return true;
                // A rectangle that meets another rectangle or holds a point.
                if (width > 0 && x <= a.X + a.Width && a.X <= x + width && y <= a.Y + Math.Max(0, a.Height) && a.Y <= y + height)
                    return true;
            }
            return false;
        }

        private (int X, int Y) Free(int x, int y, int dx, int dy, int width = 0, int height = 0)
        {
            var areas = Doc.Elements.Select(Area).OfType<(int, int, int, int)>().ToList();
            for (var i = 0; i < 10_000 && Taken(areas, x, y, width, height); i++)
            {
                x += dx;
                y += dy;
            }
            return (x, y);
        }

        private static int Height(CfcElement e)
        {
            if (e.Kind is CfcElementKind.Box or CfcElementKind.Composer or CfcElementKind.Selector)
                return PinRowOffset + Math.Max(1, Math.Max(e.Inputs.Count, e.Outputs.Count)) + 1;
            return e.Bounds is { Height: > 0 } b ? b.Height : 1;
        }

        private static int BoxHeight(int inputs, int outputs) => PinRowOffset + Math.Max(1, Math.Max(inputs, outputs)) + 1;

        private static int BoxWidth(string type, string instance, IReadOnlyList<string> inputs, IReadOnlyList<string> outputs)
        {
            var maxIn = inputs.Select(p => p.Length).DefaultIfEmpty(0).Max();
            var maxOut = outputs.Select(p => p.Length).DefaultIfEmpty(0).Max();
            return Math.Max(12, Math.Max(4 + maxIn + maxOut, 4 + Math.Max(type.Length, instance.Length)));
        }

        private static int Width(CfcElement box)
            => BoxWidth(box.Text, box.Instance, box.Inputs.Select(p => p.Name).ToList(), box.Outputs.Select(p => p.Name).ToList());

        /// <summary>The first free row below every element.</summary>
        private int BelowAll()
            => Doc.Elements.Where(e => e.Bounds is not null).Select(e => e.Bounds!.Value.Y + Height(e)).DefaultIfEmpty(-2).Max() + 2;

        private int BoxColumn()
            => Doc.Elements.Where(e => e.Kind == CfcElementKind.Box && e.Bounds is not null).Select(e => e.Bounds!.Value.X).DefaultIfEmpty(10).Min();

        /// <summary>Where an input element goes that feeds <paramref name="pin"/>.</summary>
        private (int X, int Y) InputSpot(CfcPin? pin)
        {
            if (pin?.Owner.Bounds is not { } b)
                return Free(0, BelowAll(), 0, 1);
            return pin.Owner.Kind == CfcElementKind.Box
                ? Free(b.X, b.Y + PinRowOffset + pin.Index, -1, 0)
                : Free(b.X - 10, b.Y, -1, 0);
        }

        /// <summary>Where an output element goes that <paramref name="pin"/> feeds.</summary>
        private (int X, int Y) OutputSpot(CfcPin? pin)
        {
            if (pin?.Owner.Bounds is not { } b)
                return Free(30, BelowAll(), 0, 1);
            return pin.Owner.Kind == CfcElementKind.Box
                ? Free(b.X + Width(pin.Owner), b.Y + PinRowOffset + pin.Index, 1, 0)
                : Free(b.X + 10, b.Y, 1, 0);
        }

        // ---- list placement ----

        /// <summary>The element's item and the connections stored right after it (the corpus keeps them together).</summary>
        private static XElement LastOfGroup(CfcElement element)
        {
            var last = element.X;
            while (last.ElementsAfterSelf().FirstOrDefault() is { } next && TypeOf(next) == "CFCConnection")
                last = next;
            return last;
        }

        private void AddConnection(CfcPin source, CfcPin dest)
        {
            if (!source.IsSource)
                throw Error($"the source {source.Label} of {source.Owner.Describe()} ({source.Owner.Id}) is an input pin.");
            if (!dest.IsInput)
                throw Error($"the destination {dest.Label} of {dest.Owner.Describe()} ({dest.Owner.Id}) is an output pin.");
            if (Doc.ConnectionsTo(dest.Id).FirstOrDefault() is { } existing)
                throw Error($"{dest.Label} of {dest.Owner.Describe()} ({dest.Owner.Id}) is already connected ({Doc.DescribeConnection(existing)}); an input takes one connection. Disconnect it first.");
            var connection = Doc.NewConnection(source.Id, dest.Id);
            LastOfGroup(dest.Owner).AddAfterSelf(connection);
            var backward = source.Owner.Runs && dest.Owner.Runs && source.Owner.Order >= dest.Owner.Order;
            Notes.Add($"connected {source.Label} of {source.Owner.Describe()} ({source.Owner.Id}) to {dest.Label} of {dest.Owner.Describe()} ({dest.Owner.Id}): " +
                      $"connection {CfcDocument.ParseId(FieldValue(connection, "Id"))}{(backward ? "; it runs backward in the execution order (feedback: the value comes from the previous cycle)" : "")}.");
        }

        private string OrderText(long id)
        {
            Doc.Refresh();
            var element = Doc.Find(id);
            return element is { Runs: true } ? $"execution #{element.Order}" : "does not run";
        }

        // ---- cfc_add_box ----

        private void AddBox(CfcElementOperation op)
        {
            var boxType = op.BoxType!.Trim();
            var instance = op.Instance?.Trim() ?? "";
            List<string> inputs, outputs;
            string kindOfCall;
            bool modifiable;
            string source;

            if (Operators.TryGetValue(boxType, out var oper) && op.InputPins is null && op.OutputPins is null)
            {
                if (instance.Length > 0)
                    throw Error($"{boxType} is an operator; it takes no instance.");
                var count = op.InputCount ?? oper.Inputs;
                if (!oper.Extensible && op.InputCount is not null && op.InputCount != oper.Inputs)
                    throw Error($"{boxType} has {oper.Inputs} input(s); inputCount works only for AND, OR, XOR, ADD, MUL, MAX, MIN and MUX.");
                if (boxType.Equals("MUX", StringComparison.OrdinalIgnoreCase) && count < 3)
                    throw Error("MUX needs at least 3 inputs (K and two values).");
                if (oper.Extensible && count < 2 && !boxType.Equals("MUX", StringComparison.OrdinalIgnoreCase))
                    throw Error($"{boxType} needs at least 2 inputs.");
                boxType = boxType.ToUpperInvariant();
                // Operator boxes store no pin names (the corpus: 200 of 201 boxes).
                inputs = Enumerable.Repeat("", count).ToList();
                outputs = [""];
                kindOfCall = "Operator";
                modifiable = false;
                source = "the built-in operator table";
            }
            else
            {
                if (op.InputCount is not null)
                    throw Error("inputCount works only for extensible operators.");
                PlcFbInterface? fb, function;
                try
                {
                    fb = Symbols.FunctionBlock(boxType);
                    function = fb is null ? Symbols.Function(boxType) : null;
                }
                catch (ArgumentException ex)
                {
                    throw Error(ex.Message);
                }

                var known = fb ?? function;
                PlcFbInterface pins;
                if (op.InputPins is not null || op.OutputPins is not null)
                {
                    var given = new PlcFbInterface(boxType, Names(op.InputPins, "VAR_INPUT"), Names(op.OutputPins, "VAR_OUTPUT"), false, "the caller (unchecked)");
                    if (known is not null)
                    {
                        var same = given.Inputs.Select(p => p.Name).SequenceEqual(known.Inputs.Select(p => p.Name), StringComparer.OrdinalIgnoreCase) &&
                                   given.Outputs.Select(p => p.Name).SequenceEqual(known.Outputs.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
                        if (!same)
                            throw Error($"the pins given for {boxType} differ from its declaration ({known.Source}): inputs {string.Join(", ", known.Inputs.Select(p => p.Name))}, " +
                                        $"outputs {string.Join(", ", known.Outputs.Select(p => p.Name))}. Leave inputPins and outputPins out.");
                        pins = known;
                    }
                    else
                    {
                        pins = given;
                        Unchecked.Add($"{boxType}: pins from the caller, not checked against a declaration (inputs {string.Join(", ", given.Inputs.Select(p => p.Name))}; " +
                                      $"outputs {string.Join(", ", given.Outputs.Select(p => p.Name))}).");
                    }
                }
                else
                {
                    pins = known ?? throw Error($"the pins of {boxType} are not known: it is not an operator of the built-in table, not declared in the project and not a standard block. " +
                                                "For a library type pass inputPins and outputPins (in declaration order; a function's result first); the result marks them unchecked.");
                }

                var isFb = fb is not null || (known is null && instance.Length > 0);
                if (isFb)
                {
                    if (instance.Length == 0)
                        throw Error($"{boxType} is a function block; give the instance.");
                    CheckInstance(instance, boxType, pins.Checked);
                    kindOfCall = "FunctionBlock";
                    modifiable = true;
                }
                else
                {
                    if (instance.Length > 0)
                        throw Error($"{boxType} is a function; it takes no instance.");
                    if (pins.Outputs.Count == 0)
                        throw Error($"function {boxType} needs at least its result as an output pin.");
                    kindOfCall = "Function";
                    modifiable = false;
                }
                inputs = pins.Inputs.Select(p => p.Name).ToList();
                outputs = pins.Outputs.Select(p => p.Name).ToList();
                source = pins.Source;
            }

            if (op.EnEno == true)
            {
                inputs.Insert(0, "EN");
                outputs.Insert(0, "ENO");
            }
            var (x, y) = op.X is not null && op.Y is not null
                ? (op.X.Value, op.Y.Value)
                : Free(BoxColumn(), BelowAll(), 0, 1, BoxWidth(boxType, instance, inputs, outputs), BoxHeight(inputs.Count, outputs.Count));
            var box = Doc.NewBox(boxType, instance, inputs, outputs, kindOfCall, op.EnEno == true, modifiable, x, y, Shape);
            Doc.ItemList.Add(box);
            var id = CfcDocument.ParseId(FieldValue(box, "Id"));
            LastAdded = id;
            Doc.Refresh();
            var element = Doc.Find(id)!;
            Notes.Add($"added box {boxType}{(instance.Length > 0 ? " " + instance : "")} with Id {id} at {x}, {y}, {OrderText(id)}; pins from {source}: " +
                      $"inputs {Pins(element.Inputs)}; outputs {Pins(element.Outputs)}.");
        }

        private static string Pins(IEnumerable<CfcPin> pins)
        {
            var text = string.Join(", ", pins.Select(p => $"{p.Label} ({p.Id})"));
            return text.Length > 0 ? text : "none";
        }

        private List<PlcVariable> Names(string[]? pins, string section)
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

        private void CheckInstance(string instance, string boxType, bool typeChecked)
        {
            if (!Identifier.IsMatch(instance))
                throw Error($"instance '{instance}' is not an identifier.");
            if (!Symbols.HasLocalDeclaration)
            {
                Notes.Add($"the declaration was not available, so '{instance}' was not checked to be a {boxType}.");
                return;
            }
            var variable = Symbols.LocalVariable(instance)
                           ?? throw Error($"'{instance}' is not declared in the object. Declare '{instance} : {boxType};' first (edit_plc_object takes the declaration and these operations in one transaction).");
            static string Short(string t) => t.Contains('.') ? t[(t.LastIndexOf('.') + 1)..] : t;
            var declared = variable.Type.Trim();
            if (!string.Equals(declared, boxType, StringComparison.OrdinalIgnoreCase) && !string.Equals(Short(declared), Short(boxType), StringComparison.OrdinalIgnoreCase))
                throw Error($"'{instance}' is declared as {declared}, not {boxType}.");
            _ = typeChecked;
        }

        // ---- cfc_add_input / cfc_add_output ----

        private void AddInput(CfcElementOperation op)
        {
            var text = op.Text!.Trim();
            CfcPin? dest = null;
            if (!string.IsNullOrWhiteSpace(op.DestElementId))
            {
                dest = PinOf(Element(op.DestElementId, "destElementId"), op.DestPin, input: true);
                if (Doc.ConnectionsTo(dest.Id).FirstOrDefault() is { } existing)
                    throw Error($"{dest.Label} of {dest.Owner.Describe()} ({dest.Owner.Id}) is already connected ({Doc.DescribeConnection(existing)}). Disconnect it first.");
            }
            var (x, y) = op.X is not null && op.Y is not null ? (op.X.Value, op.Y.Value) : InputSpot(dest);
            var input = Doc.NewInputElement(text, x, y);
            // Inputs do not run, so their place in the list changes no execution number: next to what they feed.
            if (dest is not null)
                dest.Owner.X.AddBeforeSelf(input);
            else
                Doc.ItemList.Add(input);
            var id = CfcDocument.ParseId(FieldValue(input, "Id"));
            LastAdded = id;
            Notes.Add($"added input {text} with Id {id} at {x}, {y}.");
            if (dest is not null)
            {
                Doc.Refresh();
                var element = Doc.Find(id)!;
                var target = Doc.Find(dest.Owner.Id)!;
                AddConnection(element.Outputs[0], PinOf(target, (dest.Index + 1).ToString(CultureInfo.InvariantCulture), input: true));
            }
        }

        private void AddOutput(CfcElementOperation op)
        {
            var text = op.Text!.Trim();
            CfcPin? source = null;
            if (!string.IsNullOrWhiteSpace(op.SourceElementId))
                source = PinOf(Element(op.SourceElementId, "sourceElementId"), op.SourcePin, input: false);
            var (x, y) = op.X is not null && op.Y is not null ? (op.X.Value, op.Y.Value) : OutputSpot(source);
            var output = Doc.NewOutputElement(text, x, y, Shape);
            // An output runs: right after its source when the source runs, otherwise last.
            if (source is { Owner.Runs: true })
                LastOfGroup(source.Owner).AddAfterSelf(output);
            else
                Doc.ItemList.Add(output);
            var id = CfcDocument.ParseId(FieldValue(output, "Id"));
            LastAdded = id;
            var pin = Field(output, "Input")!;
            var modifiers = new List<string>();
            if (op.Negated == true)
            {
                CfcDocument.SetValue(pin, "Negated", "true");
                modifiers.Add("negated");
            }
            if (op.SetReset is not null && ParseSetReset(op.SetReset, Where) is var setReset and not "None")
            {
                CheckSetResetShape(pin);
                CfcDocument.SetValue(pin, "SetReset", setReset);
                modifiers.Add(setReset.ToLowerInvariant());
            }
            Notes.Add($"added output {text}{(modifiers.Count > 0 ? $" ({string.Join(", ", modifiers)})" : "")} with Id {id} at {x}, {y}, {OrderText(id)}.");
            if (source is not null)
            {
                var element = Doc.Find(id)!;
                var from = Doc.Find(source.Owner.Id)!;
                AddConnection(PinOf(from, (source.Index + 1).ToString(CultureInfo.InvariantCulture), input: false), element.Inputs[0]);
            }
        }

        private void CheckSetResetShape(XElement pin)
        {
            // 3.1.4024.78 stores an output element's pin as CFCInputPin. XAE stored a set written there, built, and
            // exported a plain assignment (docs/GRAPHICAL_PROBES.md, section 11): other logic, so it is refused.
            if (TypeOf(pin) != "CFCInputPinWithSetReset")
                throw Error("set and reset need an output element whose pin is CFCInputPinWithSetReset. This pin is CFCInputPin " +
                            "(the 3.1.4024.78 shape, and the shape the server uses when the body does not show its build), and XAE 3.1.4024.78 " +
                            "builds a set or reset written there as a plain assignment. Make the output set or reset in XAE.");
        }

        // ---- connections ----

        private void Connect(CfcElementOperation op)
        {
            var source = PinOf(Element(op.SourceElementId, "sourceElementId"), op.SourcePin, input: false);
            var dest = PinOf(Element(op.DestElementId, "destElementId"), op.DestPin, input: true);
            AddConnection(source, dest);
        }

        private void Disconnect(CfcElementOperation op)
        {
            List<CfcConnection> remove;
            if (!string.IsNullOrWhiteSpace(op.ConnectionId))
            {
                var id = CfcDocument.ParseId(op.ConnectionId.Trim().EndsWith('L') ? op.ConnectionId.Trim() : op.ConnectionId.Trim() + "L");
                remove = Doc.Connections.Where(c => c.Id == id && id >= 0).ToList();
                if (remove.Count == 0)
                    throw Error($"no connection has Id {op.ConnectionId}.");
            }
            else
            {
                var dest = PinOf(Element(op.DestElementId, "destElementId"), op.DestPin, input: true);
                remove = Doc.ConnectionsTo(dest.Id).ToList();
                if (remove.Count == 0)
                    throw Error($"{dest.Label} of {dest.Owner.Describe()} ({dest.Owner.Id}) has no connection.");
            }
            foreach (var connection in remove)
            {
                var text = Doc.DescribeConnection(connection);
                connection.X.Remove();
                Removed.Add(text);
                Notes.Add("removed " + text + ".");
            }
        }

        private void Delete(CfcElementOperation op)
        {
            var element = Element(op.ElementId);
            if (element.Kind == CfcElementKind.Label &&
                Doc.Elements.Where(e => e.Kind == CfcElementKind.Jump && string.Equals(e.Text, element.Text, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } jumps)
                throw Error($"jump(s) {string.Join(", ", jumps.Select(j => j.Id))} go to label {element.Text}; delete or retarget them first.");
            var pinIds = element.Pins.Select(p => p.Id).ToHashSet();
            var connections = Doc.Connections.Where(c => pinIds.Contains(c.SourcePinId) || pinIds.Contains(c.DestPinId)).ToList();
            var listed = connections.Select(Doc.DescribeConnection).ToList();
            foreach (var connection in connections)
                connection.X.Remove();
            var described = $"{element.Describe()} ({element.Id})";
            element.X.Remove();
            Removed.Add(described);
            Removed.AddRange(listed);
            Notes.Add($"deleted {described}{(listed.Count > 0 ? $" with {listed.Count} connection(s): {string.Join("; ", listed)}" : "")}.");
        }

        private void Clean(CfcElementOperation op)
        {
            var dangling = Doc.Connections.Where(Doc.Dangles).ToList();
            if (dangling.Count == 0)
            {
                Notes.Add("no dangling connections; nothing removed.");
                return;
            }
            var listed = dangling.Select(Doc.DescribeConnection).ToList();
            if (op.Confirm != true)
                throw Error($"would remove {dangling.Count} connection(s) whose pins do not exist: {string.Join("; ", listed.Take(20))}{(listed.Count > 20 ? $" (+{listed.Count - 20} more)" : "")}. " +
                            "Pass confirm=true to remove them.");
            foreach (var connection in dangling)
                connection.X.Remove();
            Removed.AddRange(listed);
            Notes.Add($"removed {dangling.Count} dangling connection(s).");
        }

        // ---- pins, texts, position ----

        private void SetPin(CfcElementOperation op)
        {
            var element = Element(op.ElementId);
            var pin = PinOf(element, op.Pin, input: op.Output != true);
            var changes = new List<string>();
            if (op.Negated is { } negated)
            {
                if (Field(pin.X, "Negated") is null)
                    throw Error($"the pin {pin.Label} has no Negated field.");
                CfcDocument.SetValue(pin.X, "Negated", negated ? "true" : "false");
                changes.Add(negated ? "negated" : "not negated");
            }
            if (op.SetReset is not null)
            {
                var setReset = ParseSetReset(op.SetReset, Where);
                if (setReset != "None" && element.Kind != CfcElementKind.Output)
                    throw Error("set and reset are stored on the input of an output element only.");
                if (Field(pin.X, "SetReset") is null)
                    throw Error($"the pin {pin.Label} has no SetReset field.");
                if (setReset != "None")
                    CheckSetResetShape(pin.X);
                CfcDocument.SetValue(pin.X, "SetReset", setReset);
                changes.Add(setReset == "None" ? "no set/reset" : setReset.ToLowerInvariant());
            }
            Notes.Add($"{pin.Label} of {element.Describe()} ({element.Id}): {string.Join(", ", changes)}.");
        }

        private void SetText(CfcElementOperation op)
        {
            var element = Element(op.ElementId);
            var text = op.Text!.Trim();
            switch (element.Kind)
            {
                case CfcElementKind.Box:
                    if (element.KindOfCall != "FunctionBlock" || element.InstanceElement is null)
                        throw Error($"the text of a box is its instance; {element.Describe()} ({element.Id}) has none. To change a box's type, delete it and add a new box.");
                    if (text.Length == 0)
                        throw Error("a function block box needs an instance.");
                    CheckInstance(text, element.Text, true);
                    CfcDocument.SetValue(element.InstanceElement, "Text", CfcDocument.Quote(text));
                    Notes.Add($"instance of box {element.Text} ({element.Id}): {element.Instance} -> {text}.");
                    return;
                case CfcElementKind.Return:
                    throw Error("a return has no text to set.");
                case CfcElementKind.Composer or CfcElementKind.Selector:
                    throw Error($"the texts of a {element.Kind.ToString().ToLowerInvariant()} are its structure type and member names; change them in XAE.");
            }
            if (element.TextElement is null)
                throw Error($"{element.Describe()} ({element.Id}) has no text.");
            if (text.Length == 0 && element.Kind is CfcElementKind.Input or CfcElementKind.Output or CfcElementKind.Jump or CfcElementKind.Label)
                throw Error("the text must not be empty.");
            var old = element.Text;
            CfcDocument.SetValue(element.TextElement, "Text", CfcDocument.Quote(element.Kind == CfcElementKind.Comment ? op.Text! : text));
            Notes.Add($"text of {element.Describe()} ({element.Id}): {old} -> {text}.");
            if (element.Kind == CfcElementKind.Label &&
                Doc.Elements.Where(e => e.Kind == CfcElementKind.Jump && string.Equals(e.Text, old, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } jumps)
                Notes.Add($"jump(s) {string.Join(", ", jumps.Select(j => j.Id))} still go to {old}; set their text too.");
        }

        private void Move(CfcElementOperation op)
        {
            var element = Element(op.ElementId);
            var bounds = element.Bounds ?? throw Error($"{element.Describe()} ({element.Id}) has no Bounds in the stored form.");
            CfcDocument.SetValue(element.X, "Bounds", CfcDocument.BoundsValue(op.X!.Value, op.Y!.Value, bounds.Width, bounds.Height));
            Notes.Add($"moved {element.Describe()} ({element.Id}) from {bounds.X}, {bounds.Y} to {op.X}, {op.Y}.");
        }

        // ---- execution order ----

        private void SetOrder(CfcElementOperation op)
        {
            var running = Doc.Elements.Where(e => e.Runs).ToList();
            List<CfcElement> ordered;
            if (op.ByDataFlow == true)
            {
                ordered = ByDataFlow(running);
                if (ordered.SequenceEqual(running))
                {
                    Notes.Add("the execution order already follows the data flow; nothing changed.");
                    return;
                }
            }
            else
            {
                var element = Element(op.ElementId);
                if (!element.Runs)
                    throw Error($"{element.Describe()} ({element.Id}) does not run (inputs and comments have no execution number).");
                if (op.Order > running.Count)
                    throw Error($"the body has {running.Count} running element(s); order must be 1 to {running.Count}.");
                ordered = running.Where(e => e != element).ToList();
                ordered.Insert(op.Order!.Value - 1, element);
                if (ordered.SequenceEqual(running))
                {
                    Notes.Add($"{element.Describe()} ({element.Id}) already has execution #{op.Order}.");
                    return;
                }
            }

            // The running elements take each other's places in the list; inputs, comments and connections stay.
            var slots = running.Select(e => e.X).ToList();
            var placeholders = slots.Select(slot =>
            {
                var marker = new XElement("slot");
                slot.AddBeforeSelf(marker);
                return marker;
            }).ToList();
            foreach (var slot in slots)
                slot.Remove();
            for (var i = 0; i < placeholders.Count; i++)
                placeholders[i].ReplaceWith(ordered[i].X);
            var changed = ordered.Select((e, i) => (e, i)).Where(t => running[t.i] != t.e)
                .Select(t => $"{t.e.Describe()} ({t.e.Id}) #{t.e.Order} -> #{t.i + 1}").ToList();
            Notes.Add($"execution order{(op.ByDataFlow == true ? " by data flow" : "")}: {string.Join(", ", changed)}.");
        }

        /// <summary>
        /// A stable topological order of the running elements: an element comes after the elements that feed it, and
        /// otherwise keeps its place. Labels, jumps and returns stay where they are and split the order into segments
        /// that are sorted on their own; a cycle (feedback) is broken at the element that comes first now.
        /// </summary>
        private List<CfcElement> ByDataFlow(List<CfcElement> running)
        {
            var feeds = new Dictionary<CfcElement, HashSet<CfcElement>>();
            foreach (var e in running)
                feeds[e] = [];
            foreach (var c in Doc.Connections)
            {
                if (Doc.Pins.TryGetValue(c.SourcePinId, out var s) && Doc.Pins.TryGetValue(c.DestPinId, out var d) &&
                    s.Owner != d.Owner && feeds.ContainsKey(s.Owner) && feeds.ContainsKey(d.Owner))
                    feeds[d.Owner].Add(s.Owner);
            }
            // A sink mark is fed by the source marks of the same name.
            foreach (var sink in running.Where(e => e.Kind == CfcElementKind.ConnectionMark && e.Outputs.Count > 0))
            {
                foreach (var markSource in running.Where(e => e.Kind == CfcElementKind.ConnectionMark && e.Outputs.Count == 0 && e != sink &&
                                                             string.Equals(e.Text, sink.Text, StringComparison.OrdinalIgnoreCase)))
                    feeds[sink].Add(markSource);
            }

            var result = new List<CfcElement>();
            var segment = new List<CfcElement>();
            void Flush()
            {
                var remaining = new List<CfcElement>(segment);
                var waiting = segment.ToHashSet();
                while (remaining.Count > 0)
                {
                    var next = remaining.FirstOrDefault(e => !feeds[e].Any(waiting.Contains)) ?? remaining[0];
                    result.Add(next);
                    remaining.Remove(next);
                    waiting.Remove(next);
                }
                segment.Clear();
            }
            foreach (var e in running)
            {
                if (e.Kind is CfcElementKind.Label or CfcElementKind.Jump or CfcElementKind.Return)
                {
                    Flush();
                    result.Add(e);
                }
                else
                {
                    segment.Add(e);
                }
            }
            Flush();
            return result;
        }
    }
}
