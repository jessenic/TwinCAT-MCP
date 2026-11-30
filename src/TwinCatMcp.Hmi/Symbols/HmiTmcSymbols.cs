using System.Diagnostics;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Hmi.Symbols;

/// <summary>
/// A PLC variable from a TwinCAT .tmc file, named the way the HMI names it.
/// </summary>
/// <param name="Name">HMI-style name: the TMC's root namespace plus the PLC path ("PLC1.MAIN.bStart"). Mapping a symbol
/// in the IDE proposes this name, so it is what a binding will use once the symbol is mapped.</param>
/// <param name="PlcPath">The ADS path ("MAIN.bStart", "GVL.aRecipes[1].rValue"), as <see cref="HmiMappedSymbol.PlcPath"/> spells it.</param>
/// <param name="Type">The IEC type, e.g. "BOOL", "ST_Recipe", "ARRAY [0..9] OF INT" or "REFERENCE TO BOOL" (pointers and
/// references are shown as such and not expanded).</param>
/// <param name="Comment">The declaration comment, trimmed.</param>
/// <param name="Depth">0 for a top-level symbol, 1 for its members, and so on.</param>
/// <param name="HasMembers">True for structs and function blocks, also when <c>maxDepth</c> stopped the expansion.</param>
/// <param name="IsArray">Arrays are listed once, not per element; resolve an element with <see cref="HmiTmcSymbols.Resolve"/>.</param>
public sealed record HmiTmcSymbol(string Name, string PlcPath, string Type, string? Comment, int Depth, bool HasMembers, bool IsArray);

/// <summary>
/// The PLC symbols of one TwinCAT .tmc file (the module class description XAE writes when it builds a PLC project).
/// The HMI project lists its TMC files in the .hmiproj HmiTmcFiles property with a RootNamespace ("PLC1"); the
/// engineering server names the symbols it maps from them "&lt;RootNamespace&gt;.&lt;path&gt;".
///
/// The file has two halves: DataTypes (every struct, function block, enum, alias and array type with its SubItems)
/// and Modules/DataAreas/Symbols (the variables, per task area). Symbols are expanded through DataTypes down to
/// <c>maxDepth</c>; arrays are summarised as one entry because a 1000-element array would otherwise drown the list.
/// The file is streamed with an <see cref="XmlReader"/>, materialising one DataType or Symbol element at a time, so
/// a large TMC (tens of MB with libraries) loads without building the whole tree.
/// </summary>
public sealed class HmiTmcSymbols
{
    private readonly Dictionary<string, TmcType> _types;
    private readonly Dictionary<string, TmcVariable> _topLevel;
    private readonly Dictionary<string, HmiTmcSymbol> _byPath;
    private readonly Dictionary<TmcType, IReadOnlyList<TmcVariable>> _memberCache = new(ReferenceEqualityComparer.Instance);

    private HmiTmcSymbols(string tmcPath, string rootNamespace, Dictionary<string, TmcType> types, Dictionary<string, TmcVariable> topLevel)
    {
        TmcPath = tmcPath;
        RootNamespace = rootNamespace;
        _types = types;
        _topLevel = topLevel;
        _byPath = new(StringComparer.OrdinalIgnoreCase);
    }

    public string TmcPath { get; }
    public string RootNamespace { get; }

    /// <summary>Top-level symbols and their members to the requested depth, in file order, each PLC path once.</summary>
    public IReadOnlyList<HmiTmcSymbol> Symbols { get; private set; } = [];

    public int DataTypeCount { get; private set; }
    public int TopLevelCount => _topLevel.Count;

    /// <summary>How long parsing and expansion took; reported so slow TMCs show up in tool output.</summary>
    public TimeSpan LoadTime { get; private set; }

    public static HmiTmcSymbols Load(string tmcPath, string rootNamespace, int maxDepth = 3)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);
        var watch = Stopwatch.StartNew();
        var types = new Dictionary<string, TmcType>(StringComparer.OrdinalIgnoreCase);
        var topLevel = new Dictionary<string, TmcVariable>(StringComparer.OrdinalIgnoreCase);
        var dataTypeCount = 0;

        var settings = new XmlReaderSettings { IgnoreWhitespace = true, IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit };
        using (var reader = XmlReader.Create(tmcPath, settings))
        {
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    reader.Read();
                    continue;
                }
                switch (reader.LocalName)
                {
                    case "DataType":
                        var type = TmcType.Parse((XElement)XNode.ReadFrom(reader));
                        dataTypeCount++;
                        // A namespaced type is reachable both as "Tc2_Standard.TON" and as "TON"; the first plain name wins.
                        if (type.Namespace is { } ns) types.TryAdd(ns + "." + type.Name, type);
                        types.TryAdd(type.Name, type);
                        break;
                    case "Symbol":
                        var symbol = TmcVariable.Parse((XElement)XNode.ReadFrom(reader));
                        if (symbol is not null) topLevel.TryAdd(symbol.Name, symbol);
                        break;
                    default:
                        reader.Read();
                        break;
                }
            }
        }

        var result = new HmiTmcSymbols(tmcPath, rootNamespace, types, topLevel) { DataTypeCount = dataTypeCount };
        result.Expand(maxDepth);
        result.LoadTime = watch.Elapsed;
        return result;
    }

    /// <summary>A listed symbol by HMI name or PLC path, else <see cref="Resolve"/> for deeper members and array elements.</summary>
    public HmiTmcSymbol? Find(string nameOrPlcPath)
    {
        if (_byPath.TryGetValue(nameOrPlcPath, out var symbol)) return symbol;
        var prefix = RootNamespace + ".";
        if (nameOrPlcPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var path = nameOrPlcPath[prefix.Length..];
            if (_byPath.TryGetValue(path, out symbol) || (symbol = Resolve(path)) is not null) return symbol;
        }
        return Resolve(nameOrPlcPath);
    }

    /// <summary>
    /// Walks a PLC path of any depth through the data types: "GVL_IO.aMotors[0].rSpeed" resolves even though
    /// arrays are not expanded in <see cref="Symbols"/>. This is how a mapped symbol's ADS address is checked against the
    /// PLC. Null when a segment does not exist (a stale mapping after a PLC rename).
    /// </summary>
    public HmiTmcSymbol? Resolve(string plcPath) => Resolve(plcPath, zeroBasedIndices: false);

    /// <summary>
    /// Like <see cref="Resolve"/>, for a mapped symbol's <see cref="HmiMappedSymbol.PlcPath"/>: the HMI's ADS extension
    /// writes array indices in MAPPING as zero-based element offsets, so "Stations[0]" on an ARRAY [1..8] is the PLC's
    /// Stations[1]. The result's <see cref="HmiTmcSymbol.PlcPath"/> and Name carry the real PLC indices.
    /// </summary>
    public HmiTmcSymbol? ResolveMapping(string mappedPlcPath) => Resolve(mappedPlcPath, zeroBasedIndices: true);

    private HmiTmcSymbol? Resolve(string plcPath, bool zeroBasedIndices)
    {
        var segments = SplitPath(plcPath);
        if (segments is null || segments.Count == 0) return null;

        // Top-level symbol names contain dots ("GVL.var", "MAIN.fb.io"): try the longest prefix first.
        for (var take = segments.Count; take >= 1; take--)
        {
            if (segments.Take(take - 1).Any(s => s.Indices.Count > 0)) continue;
            var key = string.Join('.', segments.Take(take).Select(s => s.Name));
            if (!_topLevel.TryGetValue(key, out var top)) continue;

            var current = top.Type;
            var comment = top.Comment;
            var path = top.Name;
            var depth = 0;
            if (!ApplyIndices(ref current, ref path, segments[take - 1].Indices, zeroBasedIndices)) return null;
            foreach (var segment in segments.Skip(take))
            {
                var member = MembersOf(current)?.FirstOrDefault(m => string.Equals(m.Name, segment.Name, StringComparison.OrdinalIgnoreCase));
                if (member is null) return null;
                current = member.Type;
                comment = member.Comment;
                path += "." + member.Name;
                depth++;
                if (!ApplyIndices(ref current, ref path, segment.Indices, zeroBasedIndices)) return null;
            }
            return ToSymbol(path, current, comment, depth);
        }
        return null;
    }

    private void Expand(int maxDepth)
    {
        var list = new List<HmiTmcSymbol>(_topLevel.Count * 4);
        foreach (var top in _topLevel.Values)
            Add(top.Name, top.Type, top.Comment, 0);
        Symbols = list;

        void Add(string path, TmcTypeRef type, string? comment, int depth)
        {
            var symbol = ToSymbol(path, type, comment, depth);
            // IO-linked members of an FB instance appear again as their own Symbol in the task's input/output area.
            if (!_byPath.TryAdd(path, symbol)) return;
            list.Add(symbol);
            if (depth >= maxDepth || symbol.IsArray) return;
            foreach (var member in MembersOf(type) ?? [])
                Add(path + "." + member.Name, member.Type, member.Comment, depth + 1);
        }
    }

    private HmiTmcSymbol ToSymbol(string path, TmcTypeRef type, string? comment, int depth)
    {
        var isArray = type.Dimensions.Count > 0 || Lookup(type)?.Dimensions.Count > 0;
        var hasMembers = !isArray && MembersOf(type) is { Count: > 0 };
        return new HmiTmcSymbol(RootNamespace + "." + path, path, type.Display, comment, depth, hasMembers, isArray);
    }

    /// <summary>
    /// "[3]" or "[1,2]" on a path segment: steps from an array to its element type. With <paramref name="zeroBased"/>
    /// the indices are offsets from each dimension's lower bound (the HMI MAPPING spelling) and are converted.
    /// </summary>
    private bool ApplyIndices(ref TmcTypeRef type, ref string path, IReadOnlyList<int[]> indices, bool zeroBased)
    {
        foreach (var index in indices)
        {
            IReadOnlyList<TmcArrayDimension> dims;
            TmcTypeRef element;
            if (type.Dimensions.Count > 0)
            {
                dims = type.Dimensions;
                element = type with { Dimensions = [] };
            }
            else if (Lookup(type) is { Dimensions.Count: > 0, BaseType: { } baseType } arrayType)
            {
                dims = arrayType.Dimensions;
                element = baseType;
            }
            else return false;

            if (index.Length != dims.Count) return false;
            var plcIndex = new int[index.Length];
            for (var i = 0; i < index.Length; i++)
            {
                plcIndex[i] = zeroBased ? dims[i].LowerBound + index[i] : index[i];
                if (plcIndex[i] < dims[i].LowerBound || plcIndex[i] >= dims[i].LowerBound + dims[i].Elements) return false;
            }
            type = element;
            path += "[" + string.Join(',', plcIndex) + "]";
        }
        return true;
    }

    private TmcType? Lookup(TmcTypeRef type)
    {
        // A pointer or reference is an address, not the struct: ADS does not list members through it.
        if (type.Dimensions.Count > 0 || type.IsIndirect) return null;
        if (type.Namespace is { } ns && _types.TryGetValue(ns + "." + type.Name, out var namespaced)) return namespaced;
        return _types.GetValueOrDefault(type.Name);
    }

    /// <summary>The members of a struct or FB (inherited ones first), following type aliases; null for scalars and arrays.</summary>
    private IReadOnlyList<TmcVariable>? MembersOf(TmcTypeRef reference)
    {
        var type = Lookup(reference);
        for (var hops = 0; type is not null && hops < 8; hops++)
        {
            if (type.Members.Count > 0 || type.ExtendsType is not null) return AllMembers(type, 0);
            if (type.BaseType is null || type.BaseType.IsIndirect || type.Dimensions.Count > 0 || type.IsEnum) return null;
            type = Lookup(type.BaseType);
        }
        return null;
    }

    private IReadOnlyList<TmcVariable> AllMembers(TmcType type, int level)
    {
        if (_memberCache.TryGetValue(type, out var cached)) return cached;
        var members = new List<TmcVariable>();
        if (level < 16 && type.ExtendsType is { } extends && Lookup(extends) is { } baseType && !ReferenceEquals(baseType, type))
            members.AddRange(AllMembers(baseType, level + 1));
        foreach (var member in type.Members)
        {
            // An override re-declares nothing in TMC, but guard against duplicates so a name resolves once.
            if (members.Any(m => string.Equals(m.Name, member.Name, StringComparison.OrdinalIgnoreCase))) continue;
            members.Add(member);
        }
        _memberCache[type] = members;
        return members;
    }

    private sealed record PathSegment(string Name, IReadOnlyList<int[]> Indices);

    /// <summary>"A.b[1].c[2,3]" -> A, b[1], c[2,3]; null for malformed input.</summary>
    private static List<PathSegment>? SplitPath(string path)
    {
        var segments = new List<PathSegment>();
        var i = 0;
        while (i < path.Length)
        {
            var start = i;
            while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
            var name = path[start..i].Trim();
            if (name.Length == 0) return null;
            var indices = new List<int[]>();
            while (i < path.Length && path[i] == '[')
            {
                var close = path.IndexOf(']', i);
                if (close < 0) return null;
                var parts = path[(i + 1)..close].Split(',');
                var index = new int[parts.Length];
                for (var p = 0; p < parts.Length; p++)
                    if (!int.TryParse(parts[p].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index[p])) return null;
                indices.Add(index);
                i = close + 1;
            }
            segments.Add(new PathSegment(name, indices));
            if (i < path.Length)
            {
                if (path[i] != '.') return null;
                i++;
            }
        }
        return segments;
    }
}

internal sealed record TmcArrayDimension(int LowerBound, int Elements)
{
    public override string ToString() => $"{LowerBound}..{LowerBound + Elements - 1}";

    public static IReadOnlyList<TmcArrayDimension> Parse(XElement owner)
        => owner.Elements("ArrayInfo")
            .Select(a => new TmcArrayDimension((int?)a.Element("LBound") ?? 0, (int?)a.Element("Elements") ?? 0))
            .ToList();
}

/// <summary>
/// A type as a variable or member references it: the TMC puts array bounds on the reference, not the type, and marks
/// POINTER TO / REFERENCE TO with attributes (<c>&lt;Type PointerTo="1"&gt;BYTE&lt;/Type&gt;</c>,
/// <c>ReferenceTo="true"</c>) while the text is the target type.
/// </summary>
internal sealed record TmcTypeRef(string Name, string? Namespace, IReadOnlyList<TmcArrayDimension> Dimensions, int PointerDepth = 0, bool IsReference = false)
{
    public bool IsIndirect => PointerDepth > 0 || IsReference;

    public string Display
    {
        get
        {
            var target = string.Concat(Enumerable.Repeat("POINTER TO ", PointerDepth)) + Name;
            if (IsReference) target = "REFERENCE TO " + target;
            return Dimensions.Count == 0 ? target : $"ARRAY [{string.Join(", ", Dimensions)}] OF {target}";
        }
    }

    public static TmcTypeRef? Parse(XElement? type, XElement owner)
        => type is null || string.IsNullOrWhiteSpace(type.Value)
            ? null
            : FromElement(type, TmcArrayDimension.Parse(owner));

    public static TmcTypeRef FromElement(XElement type, IReadOnlyList<TmcArrayDimension> dimensions)
        => new(type.Value.Trim(), (string?)type.Attribute("Namespace"), dimensions,
            int.TryParse((string?)type.Attribute("PointerTo"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth) && depth > 0 ? depth : 0,
            string.Equals((string?)type.Attribute("ReferenceTo"), "true", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A top-level Symbol or a DataType's SubItem.</summary>
internal sealed record TmcVariable(string Name, TmcTypeRef Type, string? Comment)
{
    /// <summary>Null for entries without a type and for ones the PLC marks as not ADS-visible ('hide', 'tc_no_symbol').</summary>
    public static TmcVariable? Parse(XElement element)
    {
        var name = ((string?)element.Element("Name"))?.Trim();
        // Symbols carry BaseType, SubItems carry Type.
        var type = TmcTypeRef.Parse(element.Element("BaseType") ?? element.Element("Type"), element);
        if (string.IsNullOrEmpty(name) || type is null) return null;
        if (element.Element("Properties")?.Elements("Property").Any(p => (string?)p.Element("Name") is "hide" or "tc_no_symbol") == true) return null;
        return new TmcVariable(name, type, HmiMappedSymbol.Clean((string?)element.Element("Comment")));
    }
}

internal sealed class TmcType
{
    public required string Name { get; init; }
    public string? Namespace { get; init; }
    /// <summary>For aliases, enums and array types: the underlying type.</summary>
    public TmcTypeRef? BaseType { get; init; }
    public TmcTypeRef? ExtendsType { get; init; }
    public IReadOnlyList<TmcArrayDimension> Dimensions { get; init; } = [];
    public IReadOnlyList<TmcVariable> Members { get; init; } = [];
    public bool IsEnum { get; init; }

    public static TmcType Parse(XElement element)
    {
        var name = element.Element("Name");
        var baseType = element.Element("BaseType");
        var extends = element.Element("ExtendsType");
        return new TmcType
        {
            Name = name?.Value.Trim() ?? "",
            Namespace = (string?)name?.Attribute("Namespace"),
            BaseType = baseType is null || string.IsNullOrWhiteSpace(baseType.Value) ? null : TmcTypeRef.FromElement(baseType, []),
            ExtendsType = extends is null || string.IsNullOrWhiteSpace(extends.Value) ? null : new TmcTypeRef(extends.Value.Trim(), (string?)extends.Attribute("Namespace"), []),
            Dimensions = TmcArrayDimension.Parse(element),
            Members = element.Elements("SubItem").Select(TmcVariable.Parse).OfType<TmcVariable>().ToList(),
            IsEnum = element.Element("EnumInfo") is not null,
        };
    }
}
