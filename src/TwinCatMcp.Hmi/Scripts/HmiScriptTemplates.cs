using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Scripts;

/// <summary>How a project's scripts are written and loaded, from tsconfig's compilerOptions.module.</summary>
public enum HmiScriptStyle
{
    /// <summary>module none (or unset): namespace scripts ("module TcHmi { export module Functions { … } }") loaded as dependency type JavaScript.</summary>
    Namespace,

    /// <summary>module ES20xx: ES modules that import from Beckhoff.TwinCAT.HMI.Framework, loaded as dependency type EsModule.</summary>
    EsModule,
}

public enum HmiScriptKind
{
    /// <summary>A function for %f% bindings and Function trigger actions: script plus .function.json.</summary>
    Function,

    /// <summary>Code-behind: a script that runs once at load (EventProvider.register('onInitialized', …)), no .function.json.</summary>
    CodeBehind,
}

/// <summary>One function argument; <see cref="Type"/> is a tchmi type ref or a short name (Number, String, Boolean, INT …).</summary>
public sealed record HmiFunctionArgumentSpec(string Name, string Type, string? Description = null);

/// <summary>What to generate.</summary>
/// <param name="Name">The function or file name (file stem), a JavaScript identifier.</param>
/// <param name="Language">"ts" or "js".</param>
/// <param name="Namespace">The part after TcHmi.Functions ("HMI" gives TcHmi.Functions.HMI).</param>
/// <param name="ReturnType">tchmi type ref or short name; null or "None" for no return value.</param>
/// <param name="Body">The function body (or the code-behind's onInitialized code), without the enclosing braces.</param>
/// <param name="FrameworkRuntimePath">The Framework runtime folder relative to the script's folder ("../Packages/…/runtimes/native1.12-tchmi"), for $schema and the JavaScript IntelliSense reference.</param>
public sealed record HmiScriptSpec(
    HmiScriptKind Kind,
    string Name,
    string Language,
    HmiScriptStyle Style,
    string Namespace,
    IReadOnlyList<HmiFunctionArgumentSpec> Arguments,
    string? ReturnType,
    string? Body,
    string? Description = null,
    string? FrameworkRuntimePath = null);

/// <summary>The generated files of one script.</summary>
/// <param name="FullNamespace">"TcHmi.Functions.HMI".</param>
/// <param name="DependencyType">"JavaScript" (namespace projects) or "EsModule".</param>
/// <param name="FunctionJson">The .function.json text; null for code-behind.</param>
public sealed record HmiGeneratedScript(string Script, string? FunctionJson, string FullNamespace, string DependencyType);

/// <summary>
/// The script and .function.json create_hmi_function writes, in the style the project compiles:
/// <list type="bullet">
/// <item>ES module projects (tsconfig module ES20xx): TE2000 14.x's item templates (Templates\ItemTemplates\TwinCAT HMI\
/// Functions\FunctionTs_Hmi, Code Behind\CodeBehind_Ts) as they are, with the name, namespace, arguments and body filled in;
/// dependency type EsModule.</item>
/// <item>module none projects: the namespace form the 1.12-generation template wrote and existing projects use
/// ("module TcHmi { export module Functions { export module HMI { export function … } } }" followed by
/// TcHmi.Functions.registerFunctionEx), tab-indented; dependency type JavaScript. The 14.x template's ESM import
/// compiles there but fails at load.</item>
/// <item>JavaScript: TE2000's FunctionJs_Hmi / CodeBehind_Js templates (plain scripts, which load in either style).</item>
/// <item>.function.json: the FunctionTs_Hmi template's layout (version block, dependencyFiles, the function under
/// "function", arguments with required as a boolean), which FunctionDescription.Schema.json requires.</item>
/// </list>
/// </summary>
public static partial class HmiScriptTemplates
{
    public const string FunctionsPrefix = "TcHmi.Functions.";
    private const string GeneralTypes = "tchmi:general#/definitions/";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        IndentSize = 2,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static HmiScriptStyle StyleOf(string? tsconfigModule)
        => tsconfigModule is null || tsconfigModule.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? HmiScriptStyle.Namespace : HmiScriptStyle.EsModule;

    public static string DependencyTypeOf(HmiScriptStyle style) => style == HmiScriptStyle.Namespace ? "JavaScript" : "EsModule";

    /// <summary>A JavaScript identifier usable as a function, argument or namespace segment name.</summary>
    public static bool IsIdentifier(string name) => Identifier().IsMatch(name) && !Reserved.Contains(name);

    /// <summary>
    /// The namespace below TcHmi.Functions: "HMI" from "HMI", "TcHmi.Functions.HMI" or null (then the project name,
    /// which is what TE2000's $default_namespace$ fills in), each segment an identifier.
    /// </summary>
    public static string NormalizeNamespace(string? requested, string projectName)
    {
        var ns = string.IsNullOrWhiteSpace(requested) ? projectName : requested.Trim();
        if (ns.StartsWith(FunctionsPrefix, StringComparison.Ordinal))
            ns = ns[FunctionsPrefix.Length..];
        if (string.IsNullOrWhiteSpace(requested))
        {
            // A project name like "My-HMI" is not an identifier: keep its letters and digits.
            ns = Regex.Replace(ns, "[^A-Za-z0-9_$]", "");
            if (ns.Length == 0 || char.IsDigit(ns[0]))
                ns = "Project" + ns;
        }
        foreach (var segment in ns.Split('.'))
            if (!IsIdentifier(segment))
                throw new ArgumentException($"namespace '{requested}' is not usable: each part after TcHmi.Functions must be an identifier (letters, digits, '_' or '$', not starting with a digit).");
        return ns;
    }

    /// <summary>"Number" -> "tchmi:general#/definitions/Number"; a tchmi ref is kept; null or "None" stays null (no return value).</summary>
    public static string? NormalizeType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
            return null;
        var t = type.Trim();
        if (t.Equals("None", StringComparison.OrdinalIgnoreCase) || t.Equals("void", StringComparison.OrdinalIgnoreCase))
            return null;
        if (t.StartsWith("tchmi:", StringComparison.Ordinal))
            return t;
        // Exact spelling first (BOOL and Boolean are different types), then the TypeScript names, then any case.
        if (ShortTypes.FirstOrDefault(s => s.Equals(t, StringComparison.Ordinal)) is { } exact)
            return GeneralTypes + exact;
        if (t is "bool" or "boolean")
            return GeneralTypes + "Boolean";
        if (t is "number" or "string")
            return GeneralTypes + char.ToUpperInvariant(t[0]) + t[1..];
        if (ShortTypes.FirstOrDefault(s => s.Equals(t, StringComparison.OrdinalIgnoreCase)) is { } known)
            return GeneralTypes + known;
        throw new ArgumentException($"type '{type}' is not a tchmi type: pass a short name ({string.Join(", ", ShortTypes.Take(12))} …) or a ref such as tchmi:general#/definitions/Number.");
    }

    private static readonly string[] ShortTypes =
    [
        "Number", "String", "Boolean", "Object", "Array", "Any",
        "BOOL", "BYTE", "WORD", "DWORD", "LWORD", "SINT", "USINT", "INT", "UINT", "DINT", "UDINT", "LINT", "ULINT",
        "REAL", "LREAL", "STRING", "WSTRING", "TIME", "LTIME", "DATE", "DATE_AND_TIME", "TIME_OF_DAY",
    ];

    private static readonly HashSet<string> NumberTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Number", "BYTE", "WORD", "DWORD", "LWORD", "SINT", "USINT", "INT", "UINT", "DINT", "UDINT", "LINT", "ULINT", "REAL", "LREAL",
    };

    /// <summary>The TypeScript annotation for a tchmi type ref: number, string, boolean, object, any[] or any.</summary>
    public static string TsType(string? typeRef)
    {
        if (typeRef is null)
            return "void";
        var name = typeRef.StartsWith(GeneralTypes, StringComparison.Ordinal) ? typeRef[GeneralTypes.Length..] : null;
        return name switch
        {
            null => "any",
            _ when NumberTypes.Contains(name) => "number",
            "String" or "STRING" or "WSTRING" => "string",
            "Boolean" or "BOOL" => "boolean",
            "Object" => "object",
            "Array" => "any[]",
            _ => "any",
        };
    }

    /// <summary>Generates the script (and for a function its .function.json) with <paramref name="newLine"/> line breaks.</summary>
    public static HmiGeneratedScript Generate(HmiScriptSpec spec, string newLine = "\r\n")
    {
        if (!IsIdentifier(spec.Name))
            throw new ArgumentException($"'{spec.Name}' is not usable as a function name: use letters, digits, '_' or '$', not starting with a digit, and not a JavaScript keyword.");
        var language = spec.Language.Trim().ToLowerInvariant();
        if (language is not ("ts" or "js"))
            throw new ArgumentException("language must be 'ts' or 'js'.");
        foreach (var argument in spec.Arguments)
            if (!IsIdentifier(argument.Name))
                throw new ArgumentException($"argument '{argument.Name}' is not an identifier.");
        var duplicate = spec.Arguments.GroupBy(a => a.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"argument '{duplicate.Key}' is listed twice.");

        var ns = spec.Namespace;
        var fullNamespace = FunctionsPrefix + ns;
        var dependencyType = DependencyTypeOf(spec.Style);
        var script = spec.Kind == HmiScriptKind.CodeBehind
            ? CodeBehind(spec, language)
            : language == "js" ? JsFunction(spec, fullNamespace) : spec.Style == HmiScriptStyle.Namespace ? NamespaceFunction(spec, ns) : EsmFunction(spec, fullNamespace);
        script = NormalizeNewLines(script, newLine);
        var json = spec.Kind == HmiScriptKind.Function ? FunctionJson(spec, fullNamespace, dependencyType, newLine) : null;
        return new HmiGeneratedScript(script, json, fullNamespace, dependencyType);
    }

    // --- functions ---------------------------------------------------------------------------------------------

    private static string NamespaceFunction(HmiScriptSpec spec, string ns)
    {
        var returnType = NormalizeType(spec.ReturnType);
        var parameters = string.Join(", ", spec.Arguments.Select(a => $"{a.Name}: {TsType(NormalizeType(a.Type))}"));
        var signature = returnType is null ? "" : ": " + TsType(returnType);
        var b = new StringBuilder();
        b.Append("module TcHmi {\n");
        b.Append("\texport module Functions {\n");
        b.Append("\t\texport module ").Append(ns).Append(" {\n");
        b.Append("\t\t\texport function ").Append(spec.Name).Append('(').Append(parameters).Append(')').Append(signature).Append(" {\n");
        b.Append(Indent(spec.Body ?? "// Function implementation goes here", "\t\t\t\t"));
        b.Append("\t\t\t}\n");
        b.Append("\t\t}\n");
        b.Append("\t}\n");
        b.Append("}\n");
        b.Append("TcHmi.Functions.registerFunctionEx('").Append(spec.Name).Append("', '").Append(FunctionsPrefix).Append(ns).Append("', TcHmi.Functions.")
            .Append(ns).Append('.').Append(spec.Name).Append(");\n");
        return b.ToString();
    }

    private static string EsmFunction(HmiScriptSpec spec, string fullNamespace)
    {
        var returnType = NormalizeType(spec.ReturnType);
        var parameters = string.Join(", ", spec.Arguments.Select(a => $"{a.Name}: {TsType(NormalizeType(a.Type))}"));
        var signature = returnType is null ? "" : ": " + TsType(returnType);
        var b = new StringBuilder();
        b.Append("// \"Beckhoff.TwinCAT.HMI.Framework/*\" is mapped to the correct folder in runtime and in tsconfig.json\n");
        b.Append("import {\n");
        b.Append("  // Full es module version of TcHmi.Functions\n");
        b.Append("  Functions,\n");
        b.Append("} from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js';\n");
        b.Append('\n');
        b.Append("function ").Append(spec.Name).Append('(').Append(parameters).Append(')').Append(signature).Append(" {\n");
        b.Append(Indent(spec.Body ?? "// Function implementation goes here", "  "));
        b.Append("}\n");
        b.Append("Functions.registerFunctionEx(\n");
        b.Append("  '").Append(spec.Name).Append("',\n");
        b.Append("  '").Append(fullNamespace).Append("',\n");
        b.Append("  ").Append(spec.Name).Append(",\n");
        b.Append(");\n");
        return b.ToString();
    }

    private static string JsFunction(HmiScriptSpec spec, string fullNamespace)
    {
        var b = new StringBuilder();
        AppendJsReference(b, spec);
        b.Append("function ").Append(spec.Name).Append('(').Append(string.Join(", ", spec.Arguments.Select(a => a.Name))).Append(") {\n");
        b.Append(Indent(spec.Body ?? "// Function implementation goes here", "  "));
        b.Append("}\n");
        b.Append("TcHmi.Functions.registerFunctionEx(\n");
        b.Append("  '").Append(spec.Name).Append("',\n");
        b.Append("  '").Append(fullNamespace).Append("',\n");
        b.Append("  ").Append(spec.Name).Append(",\n");
        b.Append(");\n");
        return b.ToString();
    }

    private static void AppendJsReference(StringBuilder b, HmiScriptSpec spec)
    {
        if (spec.FrameworkRuntimePath is not { } runtime)
            return;
        b.Append("// Keep these lines for a best effort IntelliSense in the editor.\n");
        b.Append("// When this file is migrated to TypeScript in the future this line must be removed.\n");
        b.Append("/// <reference path=\"").Append(runtime).Append("/TcHmi.d.ts\" />\n");
        b.Append('\n');
    }

    // --- code-behind -------------------------------------------------------------------------------------------

    private const string RegisterComment = "// If you want to unregister an event outside the event code you need to use the return value of the method register()\n";
    private const string DestroyComment =
        "// This event will be raised only once, so we can free resources.\n" +
        "// It's best practice to use destroy function of the event object within the callback function to avoid conflicts.\n";
    private const string PlaceholderBody = "// ----------------------\n// Place your code here!\n// ----------------------";

    private static string CodeBehind(HmiScriptSpec spec, string language)
    {
        var body = spec.Body ?? PlaceholderBody;
        var provider = spec.Style == HmiScriptStyle.EsModule && language == "ts" ? "EventProvider" : "TcHmi.EventProvider";
        var registration = new StringBuilder();
        registration.Append(RegisterComment);
        registration.Append("let destroyOnInitialized = ").Append(provider).Append(".register(\n");
        registration.Append("  'onInitialized',\n");
        registration.Append("  (e, data) => {\n");
        registration.Append(Indent(DestroyComment, "    "));
        registration.Append("    e.destroy();\n");
        registration.Append(Indent(body, "    "));
        registration.Append("  },\n");
        registration.Append(");\n");

        var b = new StringBuilder();
        if (spec.Style == HmiScriptStyle.EsModule && language == "ts")
        {
            // TE2000 14.x CodeBehind_Ts, as it is.
            b.Append("// \"Beckhoff.TwinCAT.HMI.Framework/*\" is mapped to the correct folder in runtime and in tsconfig.json\n");
            b.Append("import {\n");
            b.Append("  // Full es module version of TcHmi.EventProvider\n");
            b.Append("  EventProvider,\n");
            b.Append("} from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js';\n");
            b.Append('\n');
            b.Append(registration);
        }
        else if (spec.Style == HmiScriptStyle.EsModule)
        {
            // CodeBehind_Js, loaded as an ES module (its top-level names stay in the module).
            AppendJsReference(b, spec);
            b.Append(registration);
        }
        else if (language == "ts")
        {
            // module none: every script shares the global scope, so the template's top-level "let" would collide
            // with the next code-behind file; the namespace keeps it local (the 1.12 layout).
            b.Append("module TcHmi {\n");
            b.Append(Indent(registration.ToString(), "\t"));
            b.Append("}\n");
        }
        else
        {
            AppendJsReference(b, spec);
            b.Append("(function () {\n");
            b.Append(Indent(registration.ToString(), "  "));
            b.Append("})();\n");
        }
        return b.ToString();
    }

    // --- function.json -----------------------------------------------------------------------------------------

    private static string FunctionJson(HmiScriptSpec spec, string fullNamespace, string dependencyType, string newLine)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, WriterOptions with { NewLine = newLine }))
        {
            w.WriteStartObject();
            if (spec.FrameworkRuntimePath is { } runtime)
                w.WriteString("$schema", runtime + "/Schema/" + HmiFrameworkSchemas.FunctionDescription);
            w.WriteNumber("apiVersion", 1);
            w.WriteStartObject("version");
            w.WriteString("full", "0.0.0.0");
            w.WriteNumber("major", 0);
            w.WriteNumber("minor", 0);
            w.WriteNumber("revision", 0);
            w.WriteNumber("build", 0);
            w.WriteEndObject();
            w.WriteStartArray("dependencyFiles");
            w.WriteStartObject();
            w.WriteString("name", spec.Name + ".js");
            w.WriteString("type", dependencyType);
            w.WriteString("description", "");
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteStartObject("function");
            w.WriteString("name", spec.Name);
            w.WriteString("namespace", fullNamespace);
            w.WriteString("displayName", spec.Name);
            w.WriteString("description", spec.Description ?? "");
            w.WriteString("waitMode", "Synchronous");
            w.WriteString("category", "");
            if (NormalizeType(spec.ReturnType) is { } returnType)
            {
                w.WriteStartObject("returnValue");
                w.WriteString("type", returnType);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("returnValue");
            }
            w.WriteStartArray("arguments");
            foreach (var argument in spec.Arguments)
            {
                w.WriteStartObject();
                w.WriteString("name", argument.Name);
                w.WriteString("displayName", argument.Name);
                w.WriteString("type", NormalizeType(argument.Type) ?? throw new ArgumentException($"argument '{argument.Name}' needs a type."));
                w.WriteString("description", argument.Description ?? "");
                w.WriteNull("defaultValue");
                w.WriteBoolean("required", true);
                w.WriteBoolean("bindable", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // --- helpers -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Each line of <paramref name="text"/> with <paramref name="indent"/> in front (blank lines stay empty), ending with
    /// a line break. Lines that continue a multi-line template literal are part of a string value and are kept exactly
    /// as given (no indent, no trimming); a line that ends inside one keeps its trailing blanks.
    /// </summary>
    internal static string Indent(string text, string indent)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n').Split('\n');
        var inString = TemplateLiteralLines(lines);
        // A body pasted with its own common indentation is re-indented, not indented twice.
        var common = lines.Where((l, i) => !inString[i].Starts && l.Trim().Length > 0).Select(l => l.Length - l.TrimStart(' ', '\t').Length).DefaultIfEmpty(0).Min();
        var b = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (inString[i].Starts)
                b.Append(inString[i].Ends ? line : line.TrimEnd()).Append('\n');
            else if (line.Trim().Length == 0 && !inString[i].Ends)
                b.Append('\n');
            else
            {
                var code = line[Math.Min(common, line.Length)..];
                b.Append(indent).Append(inString[i].Ends ? code : code.TrimEnd()).Append('\n');
            }
        }
        return b.ToString();
    }

    /// <summary>
    /// For each line: whether it starts inside a template literal (`…`) and whether it ends inside one. A small
    /// lexer that knows strings, comments and ${…} nesting; regular expression literals are not recognised.
    /// </summary>
    internal static (bool Starts, bool Ends)[] TemplateLiteralLines(IReadOnlyList<string> lines)
    {
        var result = new (bool, bool)[lines.Count];
        var substitutions = new Stack<int>(); // brace depth outside each ${ we are inside
        var inTemplate = false;
        var inBlockComment = false;
        var braces = 0;
        for (var li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            var starts = inTemplate;
            var quote = '\0';
            for (var k = 0; k < line.Length; k++)
            {
                var c = line[k];
                var next = k + 1 < line.Length ? line[k + 1] : '\0';
                if (inBlockComment)
                {
                    if (c == '*' && next == '/') { inBlockComment = false; k++; }
                    continue;
                }
                if (inTemplate)
                {
                    if (c == '\\') k++;
                    else if (c == '`') inTemplate = false;
                    else if (c == '$' && next == '{') { substitutions.Push(braces); braces = 0; inTemplate = false; k++; }
                    continue;
                }
                if (quote != '\0')
                {
                    if (c == '\\') k++;
                    else if (c == quote) quote = '\0';
                    continue;
                }
                if (c == '/' && next == '/')
                    break;
                if (c == '/' && next == '*') { inBlockComment = true; k++; }
                else if (c is '\'' or '"') quote = c;
                else if (c == '`') inTemplate = true;
                else if (c == '{') braces++;
                else if (c == '}')
                {
                    if (braces == 0 && substitutions.Count > 0) { braces = substitutions.Pop(); inTemplate = true; }
                    else braces--;
                }
            }
            result[li] = (starts, inTemplate);
        }
        return result;
    }

    private static string NormalizeNewLines(string text, string newLine)
        => newLine == "\n" ? text : text.Replace("\n", newLine, StringComparison.Ordinal);

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum", "export", "extends",
        "false", "finally", "for", "function", "if", "import", "in", "instanceof", "new", "null", "return", "super", "switch", "this",
        "throw", "true", "try", "typeof", "var", "void", "while", "with", "let", "static", "yield", "await", "implements", "interface",
        "package", "private", "protected", "public", "module", "namespace",
    };

    [GeneratedRegex(@"^[A-Za-z_$][A-Za-z0-9_$]*$")]
    private static partial Regex Identifier();
}
