using System.Text;
using System.Xml.Linq;
using static TwinCatMcp.Source.ArchiveReader;

namespace TwinCatMcp.Source;

/// <summary>
/// The SFC view (hardening plan, section 5, item 17): an outline of the chart in stored order.
/// <list type="bullet">
/// <item>Every segment below every element is walked, whatever list it sits in, so branch content never
/// disappears (XAE keeps a branch's segments in ElementList/InnerList; other shapes are walked the same way).</item>
/// <item>Known attributes are shown by meaning: initial step, step times, entry/main/exit actions, action
/// associations with qualifier and time, exclusion, symbol access, transition monitoring. An attribute the server
/// does not know is printed as <c>attr {guid} = value</c>.</item>
/// <item>Embedded bodies are rendered with their own language's renderer (a nested NWL, CFC or SFC archive), or as
/// text (ST) as stored.</item>
/// <item>Chart rule violations (<see cref="SfcValidator"/>) are marked under the element they belong to.</item>
/// <item>Values that are not shown are listed in the NOT RENDERED footer (<see cref="GraphicalCoverage"/>).</item>
/// </list>
/// </summary>
internal sealed class SfcRenderer(StringBuilder output, ArchiveReader r)
{
    // The attribute dictionaries and the ImplId: bookkeeping that names the attribute kinds, not the chart.
    private static readonly HashSet<string> Bookkeeping = new(StringComparer.Ordinal) { "Categories", "Attributes", "EnumTemplates" };

    private static readonly string[] TextFields = ["Text", "TextDocument", "Implementation", "ImplementationText", "Code", "Body"];

    private Dictionary<XElement, List<SfcFinding>> _findings = [];

    public void Write(XElement data)
    {
        foreach (var dictionary in data.Elements("d2").Where(d => Bookkeeping.Contains((string?)d.Attribute("n") ?? "")))
        {
            foreach (var v in dictionary.Descendants("v"))
                r.Mark(v);
        }
        r.Mark(data.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == "ImplId"));
        foreach (var parent in data.Descendants("v").Where(v => (string?)v.Attribute("n") == "IdParent"))
            r.Mark(parent);

        var main = SfcDocument.ReadMain(data);
        if (main is null)
        {
            output.AppendLine("(* no SFC root segment *)");
            return;
        }
        _findings = SfcValidator.ChartFindings(main, data).GroupBy(f => f.Owner).ToDictionary(g => g.Key, g => g.ToList());
        Findings(main.Element, "");
        // XAE gives the root segment Name, Comment and Exclude after some reloads (all empty or FALSE in the live runs).
        var chart = new List<string>();
        if (Read(main, SfcAttributeIds.Name) is { Length: > 0 } chartName)
            chart.Add("name " + chartName);
        if (Read(main, SfcAttributeIds.Comment) is { Length: > 0 } chartComment)
            chart.Add("comment " + chartComment.Replace("\r", "").Replace("\n", " / ").Replace("*)", "* )"));
        if (Read(main, SfcAttributeIds.Exclude) is { } chartExclude && chartExclude != "FALSE")
            chart.Add("Exclude = " + chartExclude);
        if (chart.Count > 0)
            output.AppendLine("(* chart: " + string.Join(", ", chart) + " *)");
        var rootLine = AttributesLine(main, ["Name", "Comment", "Exclude"]);
        if (rootLine.Length > 0)
            output.AppendLine("(* chart: " + rootLine + " *)");
        WriteSegment(main, "");
    }

    /// <summary>Where a value sits, for the footer: the SFC element that holds it.</summary>
    public static string? ElementOf(XElement value)
        => value.Ancestors("o").FirstOrDefault(SfcDocument.IsNode) is { } node ? SfcValidator.DescribeElement(node) : null;

    private void WriteSegment(SfcSegment segment, string indent)
    {
        foreach (var node in segment.Elements)
        {
            switch (node)
            {
                case SfcStep step:
                    WriteStep(step, indent);
                    break;
                case SfcTransition transition:
                    WriteTransition(transition, indent);
                    break;
                case SfcJump jump:
                    Read(jump, SfcAttributeIds.Name);
                    output.AppendLine($"{indent}  JUMP {jump.Target}{Markers(jump)}");
                    Tail(jump, indent + "  ", ["Name"]);
                    break;
                case SfcBranch branch:
                    WriteBranch(branch, indent);
                    break;
                default:
                    WriteUnknown(node, indent);
                    break;
            }
        }
    }

    private void WriteStep(SfcStep step, string indent)
    {
        Read(step, SfcAttributeIds.Name);
        var initial = Read(step, SfcAttributeIds.InitStep);
        var marker = initial is null or "TRUE" or "FALSE" ? "" : $" (* InitStep = {initial} *)";
        output.AppendLine($"{indent}{(step.IsInitial ? "INITIAL_STEP" : "STEP")} {step.Name}{marker}{Markers(step)}");

        var inner = indent + "    ";
        foreach (var (guid, keyword) in new[]
                 {
                     (SfcAttributeIds.EntryAction, "ENTRY_ACTION"), (SfcAttributeIds.MainAction, "MAIN_ACTION"), (SfcAttributeIds.ExitAction, "EXIT_ACTION"),
                     (SfcAttributeIds.MinTime, "MIN_TIME"), (SfcAttributeIds.MaxTime, "MAX_TIME"),
                 })
        {
            if (Read(step, guid) is { Length: > 0 } value)
                output.AppendLine($"{inner}{keyword} {value}");
        }
        foreach (var action in step.Actions)
        {
            if (action is not SfcActionAssociation association)
            {
                WriteUnknown(action, inner);
                continue;
            }
            Read(association, SfcAttributeIds.Name);
            Read(association, SfcAttributeIds.Qualifier);
            var time = association.Time is null ? "" : " " + association.Time;
            output.AppendLine($"{inner}ACTION {association.Qualifier}{time} {association.Action}{Markers(association)}");
            Tail(association, inner + "  ", ["Name", "Qualifier"]);
        }
        foreach (var embedded in step.Embedded)
            WriteEmbedded(embedded, inner);
        Tail(step, indent + "  ", ["Name", "InitStep", "EntryAction", "MainAction", "ExitAction", "MinTime", "MaxTime"]);
    }

    private void WriteTransition(SfcTransition transition, string indent)
    {
        Read(transition, SfcAttributeIds.Name);
        output.AppendLine($"{indent}  TRANSITION {transition.Condition}{Markers(transition)}".TrimEnd());
        foreach (var embedded in transition.Embedded)
            WriteEmbedded(embedded, indent + "    ");
        Tail(transition, indent + "  ", ["Name"]);
    }

    private void WriteBranch(SfcBranch branch, string indent)
    {
        var stored = Read(branch, SfcAttributeIds.Parallel);
        if (stored is null && GraphicalRules.Field(branch.Element, "Parallel") is { Name.LocalName: "v" } field)
        {
            r.Mark(field);
            stored = Unquote(field.Value);
        }
        var keyword = stored is null || stored.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || stored.Equals("FALSE", StringComparison.OrdinalIgnoreCase)
            ? branch.Parallel ? "PARALLEL_BRANCH" : "ALTERNATIVE_BRANCH"
            : $"BRANCH (* Parallel = {stored} *)";
        var name = Read(branch, SfcAttributeIds.Name);
        output.AppendLine($"{indent}{keyword}{(string.IsNullOrEmpty(name) ? "" : " " + name)} {{{Markers(branch)}");
        Tail(branch, indent + "  ", ["Parallel", "Name"]);
        foreach (var segment in branch.Segments)
            WriteBranchSegment(segment, indent);
        output.AppendLine($"{indent}}}");
    }

    private void WriteBranchSegment(SfcSegment segment, string indent)
    {
        var name = Read(segment, SfcAttributeIds.Name);
        output.AppendLine($"{indent}  branch {segment.Number}:{(string.IsNullOrEmpty(name) ? "" : " " + name)}{Markers(segment)}");
        Tail(segment, indent + "    ", ["Name"]);
        WriteSegment(segment, indent + "    ");
    }

    private void WriteUnknown(SfcNode node, string indent)
    {
        output.AppendLine($"{indent}(* unrendered {node.Type}{(node.Name.Length > 0 ? " " + node.Name : "")} *){Markers(node)}");
        Read(node, SfcAttributeIds.Name);
        Tail(node, indent + "  ", ["Name"]);
        foreach (var segment in node.Segments)
            WriteBranchSegment(segment, indent);
    }

    // ---- attributes ---------------------------------------------------------------------------------------------

    /// <summary>Reads an attribute's value and marks it and its bookkeeping (default value, enum template) as shown.</summary>
    private string? Read(SfcNode node, string guid) => node.Attribute(guid) is { } attribute ? Read(attribute) : null;

    private string? Read(SfcAttribute attribute)
    {
        r.Mark(attribute.AttributeIdElement);
        r.Mark(attribute.ValueElement);
        if (attribute.ValueObject is { } value)
        {
            foreach (var v in value.Elements("v").Where(v => (string?)v.Attribute("n") is "DefaultValue" or "TemplateGuid"))
                r.Mark(v);
        }
        return attribute.Value;
    }

    /// <summary>Markers on the element's line: excluded, symbol access, duplication, transition monitoring.</summary>
    private string Markers(SfcNode node)
    {
        var markers = new StringBuilder();
        var exclude = Read(node, SfcAttributeIds.Exclude);
        if (exclude is "TRUE")
            markers.Append(" (* EXCLUDED from build *)");
        else if (exclude is not (null or "FALSE"))
            markers.Append($" (* Exclude = {exclude} *)");
        if (Read(node, SfcAttributeIds.Symbol) is { } symbol && symbol != "0")
            markers.Append($" (* symbol access {Enum(symbol, SfcAttributeIds.SymbolValues)} *)");
        if (Read(node, SfcAttributeIds.Duplication) is { } duplication && duplication != "FALSE")
            markers.Append($" (* Duplication = {duplication} *)");
        if (Read(node, SfcAttributeIds.Monitoring) is { } monitoring && monitoring != "0")
            markers.Append($" (* monitoring {Enum(monitoring, SfcAttributeIds.MonitoringValues)} *)");
        return markers.ToString();
    }

    private static string Enum(string value, IReadOnlyList<string> names)
        => int.TryParse(value, out var i) && i >= 0 && i < names.Count ? names[i] : value;

    /// <summary>
    /// After an element's line: its comment, the attributes this view does not know (as attr {guid} = value) and the
    /// chart rule violations that belong to it. <paramref name="shown"/> lists the known attributes the caller prints.
    /// </summary>
    private void Tail(SfcNode node, string indent, IReadOnlyCollection<string> shown)
    {
        if (Read(node, SfcAttributeIds.Comment) is { Length: > 0 } comment)
        {
            foreach (var line in comment.Replace("\r", "").Split('\n'))
                output.AppendLine($"{indent}// {line}");
        }
        var extra = AttributesLine(node, ["Comment", "Exclude", "Symbol", "Duplication", "Monitoring", .. shown]);
        if (extra.Length > 0)
            output.AppendLine($"{indent}{extra}");
        Findings(node.Element, indent);
    }

    /// <summary>The attributes of <paramref name="node"/> other than <paramref name="skip"/>, as attr lines joined by ", "; marks them.</summary>
    private string AttributesLine(SfcNode node, IReadOnlyCollection<string> skip)
    {
        var parts = new List<string>();
        foreach (var attribute in node.Attributes)
        {
            if (attribute.Identifier is { } known && skip.Contains(known))
                continue;
            var value = Read(attribute);
            var name = attribute.Identifier ?? "{" + attribute.Guid + "}";
            parts.Add($"attr {name} = {(attribute.RawValue ?? "null")}{(attribute.ValueType is null or "StringValue" or "BoolValue" or "EnumValue" ? "" : " (" + attribute.ValueType + ")")}");
            _ = value;
        }
        return parts.Count == 0 ? "" : "(* " + string.Join(", ", parts) + " *)";
    }

    private void Findings(XElement owner, string indent)
    {
        if (!_findings.TryGetValue(owner, out var findings))
            return;
        foreach (var finding in findings)
            output.AppendLine($"{indent}(* {(finding.Action == GraphicalRuleAction.Enforce ? "VIOLATION" : "WARNING")}: {finding.Message} *)");
    }

    // ---- embedded bodies ----------------------------------------------------------------------------------------

    private void WriteEmbedded(SfcEmbedded embedded, string indent)
    {
        var field = embedded.Element;
        var label = embedded.Field.Replace("Embedded", "");

        if (embedded.Field == "VariableName" && field.Name.LocalName == "v")
        {
            r.Mark(field);
            output.AppendLine($"{indent}(* condition variable {Unquote(field.Value)} *)");
            return;
        }
        if (field.Name.LocalName is "l2" or "l")
        {
            output.AppendLine($"{indent}(* {label}: {field.Elements().Count()} entries, listed in the footer *)");
            return;
        }

        // A nested archive (an NWL, CFC or SFC element) or a nested implementation object.
        var nested = field.Descendants().FirstOrDefault(e => GraphicalBody.StorageFormats.Contains(e.Name.LocalName, StringComparer.Ordinal));
        XElement? body = nested;
        if (body is null && field.DescendantsAndSelf("o").FirstOrDefault(o => GraphicalRules.TypeOf(o) is "NWLImplementationObject" or "CFCImplementationObject" or "SFCImplementationObject") is { } implementation)
        {
            var tag = GraphicalRules.TypeOf(implementation)![..3];
            body = new XElement(tag, new XElement("XmlArchive", new XElement("Data", new XElement(implementation)), new XElement("TypeList")));
        }
        if (body is not null)
        {
            var text = GraphicalXml.Serialize(body);
            var view = GraphicalCodeRenderer.RenderView(text);
            output.AppendLine($"{indent}{label} (embedded {GraphicalCodeRenderer.LanguageOf(text) ?? body.Name.LocalName}):");
            foreach (var line in (view?.Text ?? "").Replace("\r", "").TrimEnd().Split('\n'))
                output.AppendLine($"{indent}  {line}");
            foreach (var v in (nested ?? field).Descendants("v"))
                r.Mark(v);
            return;
        }

        // Text (ST) as stored.
        var textValue = field.DescendantsAndSelf("v").FirstOrDefault(v => TextFields.Contains((string?)v.Attribute("n") ?? "", StringComparer.Ordinal));
        if (textValue is not null)
        {
            r.Mark(textValue);
            output.AppendLine($"{indent}{label} (embedded ST):");
            foreach (var line in Unquote(textValue.Value).Replace("\r", "").Split('\n'))
                output.AppendLine($"{indent}  {line}");
            return;
        }

        output.AppendLine($"{indent}{label} (embedded, {GraphicalRules.TypeOf(field) ?? field.Name.LocalName}): stored in a form the server does not know; its values are listed in the footer.");
    }
}
