namespace TwinCatMcp.Automation;

/// <summary>Optional settings for <see cref="XaeShellSession.CreatePlcObjectAsync(string, string, string, PlcObjectCreateOptions, string, CancellationToken)"/>.</summary>
/// <param name="PouType">For kind 'Pou' only: Program, Function or FunctionBlock.</param>
/// <param name="ReturnType">Function or method return type, property or interface property type.</param>
/// <param name="AccessModifier">Method, property or property accessor: PUBLIC, PRIVATE, PROTECTED or INTERNAL.</param>
/// <param name="Extends">Program, function block or interface to extend.</param>
/// <param name="Implements">Interface(s) a program or function block implements (comma-separated).</param>
/// <param name="BaseType">Alias only: the aliased type, e.g. INT or STRING(80).</param>
/// <param name="Declaration">DUT, GVL, alias or parameter list only: the complete declaration text.</param>
/// <param name="Accessors">Property only: GetSet (default), Get, Set or None.</param>
/// <param name="Language">Implementation language: ST (default), FBD, LD, SFC, CFC or IL.</param>
public sealed record PlcObjectCreateOptions(
    string? PouType = null,
    string? ReturnType = null,
    string? AccessModifier = null,
    string? Extends = null,
    string? Implements = null,
    string? BaseType = null,
    string? Declaration = null,
    string? Accessors = null,
    string? Language = null);

/// <summary>One CreateChild call: tree item subtype and its vInfo argument.</summary>
public sealed record PlcCreateCall(string Name, int SubType, object? VInfo);

/// <summary>
/// Maps object kinds to TwinCAT tree item types (ITcSmTreeItem.CreateChild's nSubType) and builds the vInfo
/// argument for each. The vInfo shapes are the ones verified against TwinCAT 3.1.4026 in both the 32-bit and
/// 64-bit XAE Shell; Beckhoff's "Creating PLC objects" page disagrees with itself in places (its method sample
/// passes [name, return type], which fails with "Language type not supported"). Findings:
/// - Program/FB: the IEC language as an int, or with EXTENDS/IMPLEMENTS a string array
///   ["1", "Extends", base, "Implements", interfaces].
/// - Method [language, return type or "", access], property [language, type, access]. A property is created
///   WITHOUT its Get/Set, so those are separate calls (no vInfo, or [language, access]).
/// - Enum, struct, union, GVL, parameter list and alias take their whole declaration as a plain string
///   (an array is rejected); an alias requires one. An interface takes its EXTENDS name as a plain string.
/// - Interface method [return type], interface property [type]; interface Get/Set take no vInfo.
/// </summary>
public static class PlcObjectKinds
{
    public const int Folder = 601;
    public const int Program = 602;
    public const int Function = 603;
    public const int FunctionBlock = 604;
    public const int Enum = 605;
    public const int Struct = 606;
    public const int Union = 607;
    public const int Action = 608;
    public const int Method = 609;
    public const int InterfaceMethod = 610;
    public const int Property = 611;
    public const int InterfaceProperty = 612;
    public const int PropertyGet = 613;
    public const int PropertySet = 614;
    public const int Gvl = 615;
    public const int Transition = 616;
    public const int Interface = 618;
    public const int Alias = 623;
    public const int ParameterList = 629;
    public const int InterfacePropertyGet = 654;
    public const int InterfacePropertySet = 655;

    /// <summary>IECLanguageTypes.IECLANGUAGE_ST: Structured Text is the only language this server writes.</summary>
    public const int StructuredText = 1;

    public static readonly IReadOnlyList<string> KindNames =
    [
        "Folder", "Program", "Function", "FunctionBlock", "Interface", "Struct", "Enum", "Union", "Alias", "Gvl", "ParameterList",
        "Action", "Method", "Property", "PropertyGet", "PropertySet", "Transition",
    ];

    private static readonly string[] AccessModifiers = ["PUBLIC", "PRIVATE", "PROTECTED", "INTERNAL"];

    /// <summary>
    /// Resolves a kind to a tree item type. Method, Property, PropertyGet and PropertySet resolve to their
    /// interface variants when the parent is an interface (or an interface property).
    /// </summary>
    public static int Resolve(string kind, string? pouType, int parentItemType)
    {
        var k = Normalize(kind);
        return k switch
        {
            "folder" => Folder,
            "pou" => Normalize(pouType ?? "Program") switch
            {
                "program" or "prg" => Program,
                "function" or "fun" => Function,
                "functionblock" or "fb" => FunctionBlock,
                _ => throw new ArgumentException($"Unknown POU type '{pouType}'. Expected Program, Function or FunctionBlock.", nameof(pouType)),
            },
            "program" or "prg" => Program,
            "function" or "fun" => Function,
            "functionblock" or "fb" => FunctionBlock,
            "interface" or "itf" => Interface,
            "dut" or "struct" or "structure" => Struct,
            "enum" or "enumeration" => Enum,
            "union" => Union,
            "alias" => Alias,
            "gvl" or "globalvariablelist" => Gvl,
            "parameterlist" or "paramlist" => ParameterList,
            "action" => Action,
            "method" => parentItemType == Interface ? InterfaceMethod : Method,
            "property" => parentItemType == Interface ? InterfaceProperty : Property,
            "propertyget" or "get" => parentItemType == InterfaceProperty ? InterfacePropertyGet : PropertyGet,
            "propertyset" or "set" => parentItemType == InterfaceProperty ? InterfacePropertySet : PropertySet,
            "transition" => Transition,
            _ => throw new ArgumentException($"Unknown object kind '{kind}'. Expected one of: {string.Join(", ", KindNames)} (or Pou with pouType).", nameof(kind)),
        };
    }

    /// <summary>The CreateChild calls for one object: the object itself, then any property Get/Set.</summary>
    public static IReadOnlyList<PlcCreateCall> Plan(int subType, string name, PlcObjectCreateOptions options)
    {
        var access = NormalizeAccess(options.AccessModifier);
        var calls = new List<PlcCreateCall> { new(name, subType, BuildVInfo(subType, name, options, access)) };

        if (subType is Property or InterfaceProperty)
        {
            var (get, set) = Normalize(options.Accessors ?? "GetSet") switch
            {
                "getset" or "both" => (true, true),
                "get" => (true, false),
                "set" => (false, true),
                "none" => (false, false),
                _ => throw new ArgumentException($"Unknown accessors '{options.Accessors}'. Expected GetSet, Get, Set or None.", nameof(options)),
            };

            // Accessors inherit the property's access unless told otherwise; the interface ones take no vInfo.
            if (get)
                calls.Add(new("Get", subType == Property ? PropertyGet : InterfacePropertyGet, null));
            if (set)
                calls.Add(new("Set", subType == Property ? PropertySet : InterfacePropertySet, null));
        }

        return calls;
    }

    /// <summary>IECLANGUAGETYPES value for a language name (Beckhoff Automation Interface enumeration).</summary>
    public static int ResolveLanguage(string? language) => Clean(language)?.ToUpperInvariant().Replace(" ", "") switch
    {
        null or "ST" or "STRUCTUREDTEXT" => StructuredText,
        "IL" or "INSTRUCTIONLIST" => 2,
        "SFC" or "SEQUENTIALFUNCTIONCHART" => 3,
        "FBD" or "FUNCTIONBLOCKDIAGRAM" => 4,
        "CFC" or "CONTINUOUSFUNCTIONCHART" => 5,
        "LD" or "LADDER" or "LADDERDIAGRAM" => 6,
        _ => throw new ArgumentException($"Unknown language '{language}'. Expected ST, FBD, LD, SFC, CFC or IL.", nameof(language)),
    };

    private static object? BuildVInfo(int subType, string name, PlcObjectCreateOptions o, string? access)
    {
        var lang = ResolveLanguage(o.Language);
        switch (subType)
        {
            case Program or FunctionBlock:
                var extends = Clean(o.Extends);
                var implements = Clean(o.Implements);
                if (extends is null && implements is null)
                    return lang;
                var parts = new List<object> { lang.ToString() };
                if (extends is not null) { parts.Add("Extends"); parts.Add(extends); }
                if (implements is not null) { parts.Add("Implements"); parts.Add(implements); }
                return parts.ToArray();

            case Function:
                return new object[] { lang, Clean(o.ReturnType) ?? "BOOL" };

            case Interface:
                return Clean(o.Extends);

            case Enum or Struct or Union or Gvl or ParameterList:
                return Clean(o.Declaration);

            case Alias:
                if (Clean(o.Declaration) is { } aliasDeclaration)
                    return aliasDeclaration;
                var baseType = Clean(o.BaseType)
                    ?? throw new ArgumentException("An alias needs baseType (e.g. INT or STRING(80)) or a full declaration.", nameof(o));
                return $"TYPE {name} : {baseType};\r\nEND_TYPE\r\n";

            case Action or Transition:
                return lang;

            case Method:
                var returnType = Clean(o.ReturnType);
                return returnType is null && access is null && lang == StructuredText
                    ? null
                    : new object[] { lang, returnType ?? "", access ?? "PUBLIC" };

            case Property:
                return new object[]
                {
                    lang,
                    Clean(o.ReturnType) ?? throw new ArgumentException("A property needs returnType (its data type, e.g. INT).", nameof(o)),
                    access ?? "PUBLIC",
                };

            case PropertyGet or PropertySet:
                return access is null
                    ? lang == StructuredText ? null : new object[] { lang }
                    : new object[] { lang, access };

            case InterfaceMethod:
                return Clean(o.ReturnType) is { } itfReturn ? new object[] { itfReturn } : null;

            case InterfaceProperty:
                return new object[] { Clean(o.ReturnType) ?? throw new ArgumentException("An interface property needs returnType (its data type).", nameof(o)) };

            default:
                return null;
        }
    }

    /// <summary>Human-readable kind of a tree item type, as reported by the tree browser.</summary>
    public static string Describe(int itemType) => itemType switch
    {
        600 => "PlcProject",
        Folder => "Folder",
        Program => "Program",
        Function => "Function",
        FunctionBlock => "FunctionBlock",
        Enum => "Enum",
        Struct => "Struct",
        Union => "Union",
        Action => "Action",
        Method => "Method",
        InterfaceMethod => "InterfaceMethod",
        Property => "Property",
        InterfaceProperty => "InterfaceProperty",
        PropertyGet => "PropertyGet",
        PropertySet => "PropertySet",
        Gvl => "Gvl",
        Transition => "Transition",
        617 => "LibraryManager",
        Interface => "Interface",
        619 => "Visualization",
        620 => "VisualizationManager",
        621 => "PlcTask",
        622 => "ProgramReference",
        Alias => "Alias",
        624 => "ExternalDataTypes",
        625 => "GlobalTextList",
        628 => "ImagePool",
        ParameterList => "ParameterList",
        631 => "UmlClassDiagram",
        // Seen in a 4024 project's tree (not in Beckhoff's CreateChild table): read-only infrastructure nodes.
        650 => "TaskProgramCall",
        651 => "ExternalType",
        652 => "ExternalTypes",
        656 => "LibraryReference",
        653 => "TmcFile",
        657 => "PlaceholderReference",
        InterfacePropertyGet => "InterfacePropertyGet",
        InterfacePropertySet => "InterfacePropertySet",
        0 => "Unknown",
        _ => $"Other({itemType})",
    };

    private static string? NormalizeAccess(string? access)
    {
        if (Clean(access) is not { } value)
            return null;
        var upper = value.ToUpperInvariant();
        return AccessModifiers.Contains(upper)
            ? upper
            : throw new ArgumentException($"Unknown access modifier '{access}'. Expected PUBLIC, PRIVATE, PROTECTED or INTERNAL.", nameof(access));
    }

    private static string Normalize(string value) => value.Trim().Replace("_", "").Replace(" ", "").ToLowerInvariant();

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
