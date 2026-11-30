using System.Text;

namespace TwinCatMcp.Hmi.Markup;

/// <summary>
/// Converts between the three spellings of a control attribute. The framework's Description.json and the designer's
/// property grid use the property name ("TextFontSize"), the markup uses the kebab-case HTML attribute
/// ("data-tchmi-text-font-size"), and people and agents often write the short form ("text-font-size"). Tools accept
/// all three, so lookups normalise to the full attribute name first.
/// </summary>
public static class HmiAttributeNames
{
    public const string Prefix = "data-tchmi-";
    public const string Type = "data-tchmi-type";
    public const string Trigger = "data-tchmi-trigger";
    public const string TargetAttribute = "data-tchmi-target-attribute";

    /// <summary>
    /// "Text", "text" or "data-tchmi-text" -> "data-tchmi-text"; "BackgroundColor" -> "data-tchmi-background-color";
    /// "id" stays "id" (the only plain HTML attribute the designer writes).
    /// </summary>
    public static string ToAttributeName(string name)
    {
        var key = name.Trim();
        if (key.Equals("id", StringComparison.OrdinalIgnoreCase))
            return "id";
        if (key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return key.ToLowerInvariant();
        return Prefix + ToKebab(key);
    }

    /// <summary>"TextFontSize" -> "text-font-size", "HTMLContent" -> "html-content", "Color1" -> "color1"; kebab input is only lower-cased.</summary>
    public static string ToKebab(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var previous = i > 0 ? name[i - 1] : '\0';
                var next = i + 1 < name.Length ? name[i + 1] : '\0';
                // A word starts at an upper-case letter after a lower-case letter or digit ("textFont"), or at the last
                // capital of an acronym that is followed by a lower-case letter ("HTMLContent" -> html-content).
                if (i > 0 && previous != '-' && (char.IsLower(previous) || char.IsDigit(previous) || (char.IsUpper(previous) && char.IsLower(next))))
                    builder.Append('-');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }

    /// <summary>"data-tchmi-text-font-size" or "text-font-size" -> "TextFontSize" (the Description.json property name).</summary>
    public static string ToPropertyName(string attributeName)
    {
        var key = attributeName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? attributeName[Prefix.Length..] : attributeName;
        var builder = new StringBuilder(key.Length);
        var upper = true;
        foreach (var c in key)
        {
            if (c == '-')
            {
                upper = true;
                continue;
            }
            builder.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        return builder.ToString();
    }

    /// <summary>"data-tchmi-text-font-size" -> "text-font-size"; other names are returned unchanged.</summary>
    public static string ToShortName(string attributeName)
        => attributeName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? attributeName[Prefix.Length..] : attributeName;
}
