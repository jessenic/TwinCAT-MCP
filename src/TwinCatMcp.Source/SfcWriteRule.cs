using System.Xml;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// What an SFC write may change (hardening plan, section 4.4). There are no structural SFC rules yet, so a write
/// must keep the chart's structure: the same steps, transitions, branches, jumps, actions, Ids and TypeList. Only the
/// values of attributes may change (a step name, a transition condition, a flag), and each change is listed. A body
/// that adds or removes anything is refused; change the structure of an SFC in XAE.
/// </summary>
public static class SfcWriteRule
{
    private const int MaxListed = 10;

    public static GraphicalWriteCheck Check(string? previous, string next)
    {
        XElement newRoot, oldRoot;
        try
        {
            newRoot = GraphicalXml.Parse(next);
            if (previous is null || GraphicalBody.RootTagOf(previous) != "SFC")
                return Refuse("there is no stored SFC body to compare with, and only attribute values of an existing chart can be changed.");
            oldRoot = GraphicalXml.Parse(previous);
        }
        catch (XmlException ex)
        {
            return Refuse($"the body is not well-formed XML ({ex.Message}).");
        }

        var oldValues = new List<(string Where, string Value)>();
        var newValues = new List<(string Where, string Value)>();
        var oldShape = Shape(oldRoot, oldValues);
        var newShape = Shape(newRoot, newValues);
        if (oldShape != newShape || oldValues.Count != newValues.Count)
            return Refuse("the new body changes the chart's structure (steps, transitions, branches, jumps, actions, Ids or the TypeList). " +
                          "Only attribute values (step names, transition conditions, flags) can be changed here; change the structure in XAE.");

        var changes = new List<string>();
        for (var i = 0; i < oldValues.Count; i++)
        {
            var (where, before) = oldValues[i];
            var after = newValues[i].Value;
            if (before == after)
                continue;
            if (HasForm('s', before) && !HasForm('s', after))
                return Refuse($"{where}: the value {after} is not a string in double quotes, as the stored value {before} is.");
            changes.Add($"{where}: {before} -> {after}");
        }
        var warnings = changes.Take(MaxListed).Select(c => "SFC attribute changed: " + c).ToList();
        if (changes.Count > MaxListed)
            warnings.Add($"(+{changes.Count - MaxListed} more SFC attribute changes)");
        return new GraphicalWriteCheck(next, null, warnings, [], [], 0);

        static GraphicalWriteCheck Refuse(string reason)
            => new(string.Empty, "SFC: " + reason, [], [], [], 0);
    }

    /// <summary>
    /// The canonical text of the body with every attribute value blanked; the values are collected in document order
    /// with where they are (the Id of the element that owns the attribute and the attribute's Id).
    /// </summary>
    private static string Shape(XElement root, List<(string Where, string Value)> values)
    {
        var copy = new XElement(root);
        GraphicalXml.StripLayout(copy);
        foreach (var value in copy.Descendants("v").Where(IsAttributeValue).ToList())
        {
            var attribute = value.Parent!.Parent!;
            var owner = FieldValue(attribute, "IdParent") ?? "?";
            values.Add(($"element {owner}, attribute {FieldValue(attribute, "Id") ?? "?"}", ValueOf(value)));
            value.Value = string.Empty;
        }
        return GraphicalBody.Canonical(copy);
    }

    /// <summary>The Value field of an attribute's value object (StringValue, BoolValue, EnumValue, ...).</summary>
    private static bool IsAttributeValue(XElement v)
        => (string?)v.Attribute("n") == "Value" &&
           v.Parent is { Name.LocalName: "o" } valueObject && (string?)valueObject.Attribute("n") == "Value" &&
           valueObject.Parent is { Name.LocalName: "o" } attribute && attribute.Parent is { Name.LocalName: "l2" } list &&
           (string?)list.Attribute("n") == "Attributes";
}
