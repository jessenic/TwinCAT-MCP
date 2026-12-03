using System.Globalization;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Source;

/// <summary>The pins of a function block as a box shows them.</summary>
/// <param name="Name">The type name as the box shows it (BoxType).</param>
/// <param name="Checked">True when the pins come from a declaration (project or built-in table); false when the caller gave them.</param>
/// <param name="Source">Where the pins came from, for the result.</param>
public sealed record PlcFbInterface(string Name, IReadOnlyList<PlcVariable> Inputs, IReadOnlyList<PlcVariable> Outputs, bool Checked, string Source);

/// <summary>
/// What the editor knows about the names around a body: the declarations of the object (and of the POU that owns
/// it, for an action or method), and a lookup of other declarations (POUs, DUTs, GVLs) by name. It answers the
/// type of an operand text and the pins of a function block. Everything it cannot tell is null.
/// </summary>
public sealed class PlcSymbolContext
{
    private readonly IReadOnlyList<PlcDeclarationInfo> _local;
    private readonly Func<string, string?>? _findDeclaration;
    private readonly Func<IEnumerable<(string Name, string Declaration)>>? _globalLists;
    private List<(string Name, PlcDeclarationInfo Info)>? _globals;

    /// <param name="localDeclarations">The object's declaration first, then the owning POU's.</param>
    /// <param name="findDeclaration">The declaration of a POU or DUT by name (null when unknown).</param>
    /// <param name="globalLists">The global variable lists: name and declaration.</param>
    public PlcSymbolContext(IEnumerable<string?> localDeclarations, Func<string, string?>? findDeclaration = null,
        Func<IEnumerable<(string Name, string Declaration)>>? globalLists = null)
    {
        _local = localDeclarations.Where(d => !string.IsNullOrWhiteSpace(d)).Select(PlcDeclarationParser.Parse).ToList();
        _findDeclaration = findDeclaration;
        _globalLists = globalLists;
    }

    /// <summary>A context that knows nothing: every type is unknown, only the built-in function blocks are found.</summary>
    public static PlcSymbolContext Empty { get; } = new([]);

    /// <summary>True when the object's own declaration (or its owner's) is known.</summary>
    public bool HasLocalDeclaration => _local.Count > 0;

    /// <summary>The variable declared in the object or its owner, or null.</summary>
    public PlcVariable? LocalVariable(string name)
        => _local.Select(d => d.Find(name)).FirstOrDefault(v => v is not null);

    /// <summary>
    /// The type of an operand text as TwinCAT caches it in Operand.Type: a variable path (local, global, program
    /// variable, member of a function block or structure, array element), or a literal (TRUE, T#1S, 5, 0.5).
    /// Null when the server cannot tell.
    /// </summary>
    public string? TypeOf(string? text)
    {
        var t = text?.Trim() ?? "";
        if (t.Length == 0)
            return null;
        if (Literal(t) is { } literal)
            return literal;
        var segments = SplitPath(t);
        if (segments is null)
            return null;

        string? type = null;
        var start = 1;
        var (first, firstIndexed) = segments[0];
        if (LocalVariable(first) is { } local)
        {
            type = local.Type;
        }
        else if (segments.Count > 1 && Globals().FirstOrDefault(g => Same(g.Name, first)) is { Info: not null } list &&
                 list.Info.Find(segments[1].Name) is { } qualified)
        {
            // GVL_Name.variable
            type = qualified.Type;
            (first, firstIndexed) = segments[1];
            start = 2;
        }
        else if (segments.Count > 1 && Declaration(first) is { Kind: "PROGRAM" } program && program.Find(segments[1].Name) is { } programVariable)
        {
            type = programVariable.Type;
            (first, firstIndexed) = segments[1];
            start = 2;
        }
        else
        {
            var matches = Globals().Select(g => g.Info.Find(first)).Where(v => v is not null).ToList();
            if (matches.Count == 1)
                type = matches[0]!.Type;
        }
        if (type is null)
            return null;
        if (firstIndexed)
            type = PlcDeclarationParser.BaseType(type);

        for (var i = start; i < segments.Count; i++)
        {
            var member = Member(PlcDeclarationParser.BaseType(type), segments[i].Name, depth: 0);
            if (member is null)
                return null;
            type = segments[i].Indexed ? PlcDeclarationParser.BaseType(member.Type) : member.Type;
        }
        return type;
    }

    /// <summary>
    /// The pins of a function block: from its declaration in the project, else from the built-in table of the
    /// standard library (TON, TOF, TP, R_TRIG, F_TRIG, RS, SR, CTU, CTD, CTUD). Null when neither knows it.
    /// </summary>
    public PlcFbInterface? FunctionBlock(string type)
    {
        var name = type.Trim();
        if (Declaration(name) is { Kind: "FUNCTION_BLOCK" } fb)
        {
            var inputs = new List<PlcVariable>();
            var outputs = new List<PlcVariable>();
            var inOuts = new List<PlcVariable>();
            Collect(fb, inputs, outputs, inOuts, 0);
            if (inOuts.Count > 0)
                throw new ArgumentException($"Function block {name} has VAR_IN_OUT pins ({string.Join(", ", inOuts.Select(v => v.Name))}); boxes with in-out pins are not built by the server yet.");
            return new PlcFbInterface(name, inputs, outputs, true, $"declaration of {name} in the project");
        }
        var shortName = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
        if (StandardBlocks.TryGetValue(shortName, out var pins))
            return new PlcFbInterface(name, pins.Inputs, pins.Outputs, true, "built-in table of the standard library (Tc2_Standard)");
        return null;

        void Collect(PlcDeclarationInfo info, List<PlcVariable> ins, List<PlcVariable> outs, List<PlcVariable> inouts, int depth)
        {
            // A derived block shows the base block's pins first.
            if (depth < 8 && info.Extends is { } baseName && Declaration(baseName) is { Kind: "FUNCTION_BLOCK" } baseFb)
                Collect(baseFb, ins, outs, inouts, depth + 1);
            ins.AddRange(info.Inputs);
            outs.AddRange(info.Outputs);
            inouts.AddRange(info.InOuts);
        }
    }

    /// <summary>
    /// The pins of a function declared in the project, as a CFC box shows them: the inputs, then the result (named
    /// after the function) and any VAR_OUTPUT. Null when the project has no function of that name.
    /// </summary>
    public PlcFbInterface? Function(string name)
    {
        var trimmed = name.Trim();
        if (Declaration(trimmed) is not { Kind: "FUNCTION" } function)
            return null;
        if (function.InOuts.Any())
            throw new ArgumentException($"Function {trimmed} has VAR_IN_OUT pins ({string.Join(", ", function.InOuts.Select(v => v.Name))}); boxes with in-out pins are not built by the server yet.");
        var outputs = new List<PlcVariable> { new(trimmed, function.ReturnType ?? "", "RETURN") };
        outputs.AddRange(function.Outputs);
        return new PlcFbInterface(trimmed, function.Inputs.ToList(), outputs, true, $"declaration of {trimmed} in the project");
    }

    private PlcVariable? Member(string type, string name, int depth)
    {
        if (depth > 8)
            return null;
        var shortName = type.Contains('.') ? type[(type.LastIndexOf('.') + 1)..] : type;
        if (StandardBlocks.TryGetValue(shortName, out var pins))
            return pins.Inputs.Concat(pins.Outputs).FirstOrDefault(v => Same(v.Name, name));
        var info = Declaration(type) ?? (shortName != type ? Declaration(shortName) : null);
        if (info is null)
            return null;
        return info.Find(name) ?? (info.Extends is { } baseName ? Member(baseName, name, depth + 1) : null);
    }

    private readonly Dictionary<string, PlcDeclarationInfo?> _declarations = new(StringComparer.OrdinalIgnoreCase);

    private PlcDeclarationInfo? Declaration(string name)
    {
        if (_findDeclaration is null)
            return null;
        if (!_declarations.TryGetValue(name, out var info))
        {
            string? text = null;
            try { text = _findDeclaration(name); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException) { }
            _declarations[name] = info = text is null ? null : PlcDeclarationParser.Parse(text);
        }
        return info;
    }

    private List<(string Name, PlcDeclarationInfo Info)> Globals()
    {
        if (_globals is null)
        {
            _globals = [];
            if (_globalLists is not null)
            {
                try
                {
                    foreach (var (name, declaration) in _globalLists())
                        _globals.Add((name, PlcDeclarationParser.Parse(declaration)));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException) { }
            }
        }
        return _globals;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static readonly Regex Segment = new(@"^([A-Za-z_][A-Za-z0-9_]*)(\[[^\]]*\])*$", RegexOptions.CultureInvariant);

    /// <summary>The segments of a variable path (a.b[1].c), or null when the text is not one.</summary>
    internal static List<(string Name, bool Indexed)>? SplitPath(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[') depth++;
            else if (text[i] == ']') depth--;
            else if (text[i] == '.' && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        var result = new List<(string, bool)>();
        foreach (var part in parts)
        {
            var m = Segment.Match(part.Trim());
            if (!m.Success)
                return null;
            result.Add((m.Groups[1].Value, m.Groups[2].Success));
        }
        return result;
    }

    /// <summary>The type TwinCAT caches for a literal: TRUE/FALSE BOOL, T# TIME, an integer INT (DINT beyond), a real LREAL.</summary>
    internal static string? Literal(string text)
    {
        var t = text.Trim();
        if (Same(t, "TRUE") || Same(t, "FALSE"))
            return "BOOL";
        if (Regex.IsMatch(t, "^(T|TIME)#", RegexOptions.IgnoreCase))
            return "TIME";
        if (Regex.IsMatch(t, "^(LTIME)#", RegexOptions.IgnoreCase))
            return "LTIME";
        if (long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
            return n is >= short.MinValue and <= short.MaxValue ? "INT" : n is >= int.MinValue and <= int.MaxValue ? "DINT" : "LINT";
        if (Regex.IsMatch(t, @"^-?\d+\.\d+([eE][-+]?\d+)?$"))
            return "LREAL";
        return null;
    }

    private static PlcVariable In(string name, string type) => new(name, type, "VAR_INPUT");
    private static PlcVariable Out(string name, string type) => new(name, type, "VAR_OUTPUT");

    /// <summary>The standard function blocks of Tc2_Standard, with the pins in declaration order.</summary>
    private static readonly Dictionary<string, (IReadOnlyList<PlcVariable> Inputs, IReadOnlyList<PlcVariable> Outputs)> StandardBlocks =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["TON"] = ([In("IN", "BOOL"), In("PT", "TIME")], [Out("Q", "BOOL"), Out("ET", "TIME")]),
            ["TOF"] = ([In("IN", "BOOL"), In("PT", "TIME")], [Out("Q", "BOOL"), Out("ET", "TIME")]),
            ["TP"] = ([In("IN", "BOOL"), In("PT", "TIME")], [Out("Q", "BOOL"), Out("ET", "TIME")]),
            ["R_TRIG"] = ([In("CLK", "BOOL")], [Out("Q", "BOOL")]),
            ["F_TRIG"] = ([In("CLK", "BOOL")], [Out("Q", "BOOL")]),
            ["RS"] = ([In("SET", "BOOL"), In("RESET1", "BOOL")], [Out("Q1", "BOOL")]),
            ["SR"] = ([In("SET1", "BOOL"), In("RESET", "BOOL")], [Out("Q1", "BOOL")]),
            ["CTU"] = ([In("CU", "BOOL"), In("RESET", "BOOL"), In("PV", "WORD")], [Out("Q", "BOOL"), Out("CV", "WORD")]),
            ["CTD"] = ([In("CD", "BOOL"), In("LOAD", "BOOL"), In("PV", "WORD")], [Out("Q", "BOOL"), Out("CV", "WORD")]),
            ["CTUD"] = ([In("CU", "BOOL"), In("CD", "BOOL"), In("RESET", "BOOL"), In("LOAD", "BOOL"), In("PV", "WORD")],
                [Out("QU", "BOOL"), Out("QD", "BOOL"), Out("CV", "WORD")]),
        };
}
