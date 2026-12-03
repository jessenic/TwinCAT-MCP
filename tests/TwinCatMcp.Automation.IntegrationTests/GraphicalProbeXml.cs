using System.Text;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// Builds NWL bodies in the shape XAE stores (field order, Ids, TypeList) and small PLCopen TC6 files, for the
/// graphical probes. Names are neutral; Ids are allocated in order.
/// </summary>
internal sealed class NwlBuilder
{
    private long _id;

    public NwlBuilder(long firstId = 10) => _id = firstId;

    public string NextId() => $"{_id++}L";

    public static string Flags(int value, bool @fixed = false) =>
        $"""<o n="Flags" t="Flags"><v n="Flags">{value}</v><v n="Fixed">{(@fixed ? "true" : "false")}</v><v n="Extensible">false</v></o>""";

    private static string FlagsItem(int value) =>
        $"""<o><v n="Flags">{value}</v><v n="Fixed">false</v><v n="Extensible">false</v></o>""";

    /// <summary>The fields of an Operand object (without the enclosing element).</summary>
    public string OperandFields(string? name, string type = "BOOL", int flags = 0, bool lvalue = false, bool isInstance = false) =>
        (name is null ? """<n n="Operand" />""" : $"""<v n="Operand">"{name}"</v>""") +
        $"""<v n="Type">"{type}"</v><v n="Comment">""</v><v n="SymbolComment">""</v><v n="Address">""</v>""" +
        Flags(flags) +
        $"""<v n="LValue">{B(lvalue)}</v><v n="Boolean">false</v><v n="IsInstance">{B(isInstance)}</v><v n="Id">{NextId()}</v>""";

    /// <summary>A BoxTreeOperand item: an input operand (contact in LD).</summary>
    public string Operand(string name, int flags = 0, string type = "BOOL") =>
        $"""<o t="BoxTreeOperand"><o n="Operand" t="Operand">{OperandFields(name, type, flags)}</o><v n="Id">{NextId()}</v></o>""";

    /// <summary>An operator box (AND, OR, ...) with one unnamed output that continues to the parent.</summary>
    public string Operator(string boxType, string callType, IReadOnlyList<string> inputs, IReadOnlyList<int>? inputFlags = null, int boxFlags = 0, int? inputFlagCount = null, string outputType = "BOOL") =>
        $"""<o t="BoxTreeBox"><v n="BoxType">"{boxType}"</v><o n="Instance" t="Operand">{OperandFields(null, "", isInstance: true)}</o>""" +
        """<o n="OutputItems" t="OutputItemList"><l2 n="OutputItems"><n /></l2></o>""" +
        Flags(boxFlags, @fixed: true) +
        InputFlagsList(inputFlags, inputFlagCount ?? inputs.Count) +
        $"""<l2 n="InputItems">{string.Concat(inputs)}</l2>""" +
        """<o n="InputParam" t="ParamList"><l2 n="Names" /><l2 n="Types" /></o>""" +
        $"""<o n="OutputParam" t="ParamList"><l2 n="Names" cet="String"><v></v></l2><l2 n="Types" cet="String"><v>{outputType}</v></l2></o>""" +
        $"""<v n="CallType" t="Operator">{callType}</v><v n="EN">false</v><v n="ENO">false</v><n n="STSnippet" /><v n="ContainsExtensibleInputs">true</v><v n="ProvidesSTSnippet">false</v><v n="Id">{NextId()}</v></o>""";

    /// <summary>A function block call box with named inputs and outputs; <paramref name="outputs"/> holds an operand or null per output (null = continues).</summary>
    public string FunctionBlock(string type, string instance, IReadOnlyList<(string Name, string Type)> inputPins, IReadOnlyList<string> inputs,
        IReadOnlyList<(string Name, string Type)> outputPins, IReadOnlyList<string?> outputs, IReadOnlyList<int>? inputFlags = null, int boxFlags = 0, bool en = false, bool eno = false) =>
        $"""<o t="BoxTreeBox"><v n="BoxType">"{type}"</v><o n="Instance" t="Operand">{OperandFields(instance, type, isInstance: true)}</o>""" +
        $"""<o n="OutputItems" t="OutputItemList"><l2 n="OutputItems"{(outputs.Any(o => o is not null) ? " cet=\"Operand\"" : "")}>{string.Concat(outputs.Select(o => o is null ? "<n />" : $"<o>{o}</o>"))}</l2></o>""" +
        Flags(boxFlags, @fixed: true) +
        InputFlagsList(inputFlags, inputs.Count) +
        $"""<l2 n="InputItems">{string.Concat(inputs)}</l2>""" +
        $"""<o n="InputParam" t="ParamList"><l2 n="Names" cet="String">{string.Concat(inputPins.Select(p => $"<v>{p.Name}</v>"))}</l2><l2 n="Types" cet="String">{string.Concat(inputPins.Select(p => $"<v>{p.Type}</v>"))}</l2></o>""" +
        $"""<o n="OutputParam" t="ParamList"><l2 n="Names" cet="String">{string.Concat(outputPins.Select(p => $"<v>{p.Name}</v>"))}</l2><l2 n="Types" cet="String">{string.Concat(outputPins.Select(p => $"<v>{p.Type}</v>"))}</l2></o>""" +
        $"""<v n="CallType" t="Operator">FunctionBlock</v><v n="EN">{B(en)}</v><v n="ENO">{B(eno)}</v><n n="STSnippet" /><v n="ContainsExtensibleInputs">false</v><v n="ProvidesSTSnippet">false</v><v n="Id">{NextId()}</v></o>""";

    /// <summary>The fields of an output operand inside an OutputItems list (a coil or an assignment target).</summary>
    public string Target(string name, int flags = 0, string type = "BOOL") => OperandFields(name, type, flags, lvalue: true);

    /// <summary>A BoxTreeAssign: targets (coils) fed by <paramref name="value"/>.</summary>
    public string Assign(IReadOnlyList<(string Name, int Flags)> targets, string value, int assignFlags = 0) =>
        Assign(targets.Select(t => (t.Name, t.Flags, "BOOL")).ToList(), value, assignFlags);

    public string Assign(IReadOnlyList<(string Name, int Flags, string Type)> targets, string value, int assignFlags = 0) =>
        $"""<o t="BoxTreeAssign"><o n="OutputItems" t="OutputItemList"><l2 n="OutputItems" cet="Operand">{string.Concat(targets.Select(t => $"<o>{Target(t.Name, t.Flags, t.Type)}</o>"))}</l2></o>""" +
        Flags(assignFlags) + value.Insert(2, " n=\"RValue\"") + $"""<v n="Id">{NextId()}</v></o>""";

    /// <summary>A shared rung condition: a direct network item that evaluates <paramref name="input"/> once as branch <paramref name="varId"/>.</summary>
    public string DemuxDefinition(int varId, string input) =>
        $"""<o t="BoxTreeDemux"><v n="VarId">{varId}</v>{input.Insert(2, " n=\"Input\"")}<v n="Id">{NextId()}</v></o>""";

    /// <summary>A later use of branch <paramref name="varId"/> (an input item).</summary>
    public string DemuxReference(int varId) =>
        $"""<o t="BoxTreeDemux"><v n="VarId">{varId}</v><n n="Input" /><v n="Id">{NextId()}</v></o>""";

    public const string DemuxType = "<Type n=\"BoxTreeDemux\">{b1d55618-017c-4bc5-990a-55c2f27d9d3a}</Type>";

    public string Network(string items, string label = "", string title = "", string comment = "", string? id = null) =>
        $"""<o><v n="ILActive">false</v><v n="FBDValid">false</v><v n="ILValid">false</v><l2 n="ILLines" /><v n="Comment">"{comment}"</v><v n="Title">"{title}"</v>""" +
        $"""<v n="Label">"{label}"</v><v n="OutCommented">false</v><l2 n="NetworkItems">{items}</l2><l2 n="Connectors" /><v n="Id">{id ?? NextId()}</v></o>""";

    public static string Body(string viewMode, IEnumerable<string> networks, int branchCounter = 1, bool validIds = true) =>
        $"""<NWL><XmlArchive><Data><o xml:space="preserve" t="NWLImplementationObject"><v n="NetworkListComment">""</v><v n="DefaultViewMode">"{viewMode}"</v>""" +
        $"""<l2 n="NetworkList" cet="Network">{string.Concat(networks)}</l2><v n="BranchCounter">{branchCounter}</v><v n="ValidIds">{B(validIds)}</v></o></Data>""" +
        TypeList + "</XmlArchive></NWL>";

    public const string TypeList =
        "<TypeList><Type n=\"Boolean\">System.Boolean</Type><Type n=\"BoxTreeAssign\">{9873c309-1f09-4ebf-9078-42d8057ef11b}</Type>" +
        "<Type n=\"BoxTreeBox\">{acfc6f68-8e3a-4af5-bf81-3dd512095a46}</Type><Type n=\"BoxTreeOperand\">{9de7f100-1b87-424c-a62e-45b0cfc85ed2}</Type>" +
        "<Type n=\"Flags\">{668066f2-6069-46b3-8962-8db8d13d7db2}</Type><Type n=\"Int32\">System.Int32</Type><Type n=\"Int64\">System.Int64</Type>" +
        "<Type n=\"Network\">{d9a99d73-b633-47db-b876-a752acb25871}</Type><Type n=\"NWLImplementationObject\">{25e509de-33d4-4447-93f8-c9e4ea381c8b}</Type>" +
        "<Type n=\"Operand\">{c9b2f165-48a2-4a45-8326-3952d8a3d708}</Type><Type n=\"Operator\">{bffb3c53-f105-4e85-aba2-e30df579d75f}</Type>" +
        "<Type n=\"OutputItemList\">{f40d3e09-c02c-4522-a88c-dac23558cfc4}</Type><Type n=\"ParamList\">{71496971-9e0c-4677-a832-b9583b571130}</Type>" +
        "<Type n=\"String\">System.String</Type></TypeList>";

    private static string InputFlagsList(IReadOnlyList<int>? flags, int count) =>
        flags is null && count == 0
            ? """<n n="InputFlags" />"""
            : $"""<l2 n="InputFlags" cet="Flags">{string.Concat(Enumerable.Range(0, count).Select(i => FlagsItem(flags is not null && i < flags.Count ? flags[i] : 0)))}</l2>""";

    private static string B(bool value) => value ? "true" : "false";
}

/// <summary>Minimal PLCopen TC6 0200 documents for import.</summary>
internal static class PlcOpen
{
    public static string Project(params string[] pous)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<project xmlns=\"http://www.plcopen.org/xml/tc6_0200\">\r\n");
        sb.Append("<fileHeader companyName=\"Probe\" productName=\"Probe\" productVersion=\"1.0\" creationDateTime=\"2026-01-01T00:00:00\" />\r\n");
        sb.Append("<contentHeader name=\"Probe\"><coordinateInfo><fbd><scaling x=\"1\" y=\"1\" /></fbd><ld><scaling x=\"1\" y=\"1\" /></ld><sfc><scaling x=\"1\" y=\"1\" /></sfc></coordinateInfo></contentHeader>\r\n");
        sb.Append("<types><dataTypes /><pous>\r\n");
        foreach (var pou in pous) sb.Append(pou).Append("\r\n");
        sb.Append("</pous></types><instances><configurations /></instances></project>\r\n");
        return sb.ToString();
    }

    /// <summary>A program with BOOL locals and the given body element (FBD, LD, SFC ...).</summary>
    public static string Program(string name, IEnumerable<string> boolVars, string body, string extraVars = "") =>
        $"<pou name=\"{name}\" pouType=\"program\"><interface><localVars>" +
        string.Concat(boolVars.Select(v => $"<variable name=\"{v}\"><type><BOOL /></type></variable>")) + extraVars +
        $"</localVars></interface><body>{body}</body></pou>";

    /// <summary>A local variable of a function block type (derived) or an elementary type such as TIME.</summary>
    public static string Var(string name, string type) =>
        type is "TIME" or "INT" or "BOOL" or "REAL"
            ? $"<variable name=\"{name}\"><type><{type} /></type></variable>"
            : $"<variable name=\"{name}\"><type><derived name=\"{type}\" /></type></variable>";

    public static string Pos(int x, int y) => $"<position x=\"{x}\" y=\"{y}\" />";
}
