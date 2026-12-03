using System.Xml;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>How SFC whole-body writes are checked.</summary>
public enum SfcWriteMode
{
    /// <summary>The default: <see cref="SfcValidator"/> on the old and new body, differential, with the removal guard.
    /// A write may make the structural changes XAE was shown to build (<see cref="SfcValidator.UnprovenChanges"/>)
    /// when the chart stays valid.</summary>
    Validated,

    /// <summary>The earlier rule, kept as a fallback in case XAE rejects structure the server generates: the chart's
    /// structure must stay as stored and only attribute values may change.</summary>
    AttributeValuesOnly,
}

/// <summary>
/// What an SFC write may change (hardening plan, section 4.4). By default (<see cref="SfcWriteMode.Validated"/>) a
/// write goes through <see cref="SfcValidator"/> like an FBD/LD or CFC write. <see cref="Mode"/> switches back to the
/// earlier rule (<see cref="CheckAttributeValuesOnly"/>): the same steps, transitions, branches, jumps, actions, Ids
/// and TypeList, and only the values of attributes may change. The environment variable
/// <see cref="ModeVariable"/>=attribute-values selects it at start.
/// </summary>
public static class SfcWriteRule
{
    private const int MaxListed = 10;

    /// <summary>Set to "attribute-values" to allow only attribute value changes in SFC writes.</summary>
    public const string ModeVariable = "TWINCATMCP_SFC_WRITE_RULE";

    /// <summary>The rule SFC writes use; read from <see cref="ModeVariable"/> at start.</summary>
    public static SfcWriteMode Mode { get; set; } = ParseMode(Environment.GetEnvironmentVariable(ModeVariable));

    /// <summary>The mode a setting names: "attribute-values" (or "AttributeValuesOnly") for the earlier rule, anything else validated.</summary>
    public static SfcWriteMode ParseMode(string? setting)
        => setting?.Trim().Replace("-", "").Replace("_", "").ToLowerInvariant() is "attributevalues" or "attributevaluesonly"
            ? SfcWriteMode.AttributeValuesOnly
            : SfcWriteMode.Validated;

    /// <summary>
    /// The attribute values a write changes, one line each ("element 4L, attribute 5L: "Init" -> "Start""), when the
    /// chart's structure is the same; null when the structure differs or a body cannot be read.
    /// </summary>
    public static IReadOnlyList<string>? AttributeChanges(string? previous, string next)
    {
        try
        {
            if (previous is null || GraphicalBody.RootTagOf(previous) != "SFC")
                return null;
            var oldValues = new List<(string Where, string Value)>();
            var newValues = new List<(string Where, string Value)>();
            if (Shape(GraphicalXml.Parse(previous), oldValues) != Shape(GraphicalXml.Parse(next), newValues) || oldValues.Count != newValues.Count)
                return null;
            return oldValues.Select((o, i) => (o.Where, Before: o.Value, After: newValues[i].Value))
                .Where(c => c.Before != c.After)
                .Select(c => $"{c.Where}: {c.Before} -> {c.After}")
                .ToList();
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>The earlier rule: only attribute values of the stored chart may change.</summary>
    public static GraphicalWriteCheck CheckAttributeValuesOnly(string? previous, string next)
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
