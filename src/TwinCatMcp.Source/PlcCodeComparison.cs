using System.Security.Cryptography;
using System.Text;

namespace TwinCatMcp.Source;

/// <summary>What a PLC object holds after a write, compared with what was written.</summary>
/// <param name="Matches">The stored text is the written text (after the normalisation the IDE is known to apply).</param>
/// <param name="State">"match", "empty", "unchanged" (still the text from before the write) or "different".</param>
/// <param name="StoredLength">Characters stored now.</param>
/// <param name="Detail">For a mismatch: a sentence saying what is stored now.</param>
public sealed record PlcTextCheck(bool Matches, string State, int StoredLength, string? Detail);

/// <summary>
/// Compares PLC source text that was written with the text read back. Only what TwinCAT is known to change is
/// ignored: line ends (CRLF/LF) and line breaks at the very end for text; for graphical XML the canonical form of
/// <see cref="GraphicalBody"/> (layout whitespace, field order, list typing, TypeList order, line ends in values).
/// <see cref="GraphicalBody.StrictDifferences"/> lists what that hides. Everything else is a difference.
/// </summary>
public static class PlcCodeComparison
{
    public static string NormalizeText(string? text)
        => (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');

    /// <summary>Whether two texts are the same code; graphical bodies are compared as models.</summary>
    public static bool Same(string? left, string? right)
    {
        var graphical = GraphicalCodeRenderer.RootTag(left) is not null && GraphicalCodeRenderer.RootTag(right) is not null;
        return graphical
            ? GraphicalXml.SameModel(left!, right!)
            : string.Equals(NormalizeText(left), NormalizeText(right), StringComparison.Ordinal);
    }

    /// <summary>
    /// Describes <paramref name="stored"/> against <paramref name="written"/>; <paramref name="previous"/> (the
    /// text before the write) tells "the write did not land" apart from "something else is stored".
    /// </summary>
    public static PlcTextCheck Check(string written, string? stored, string? previous = null)
    {
        stored ??= "";
        if (Same(written, stored))
            return new PlcTextCheck(true, "match", stored.Length, null);

        if (string.IsNullOrWhiteSpace(stored))
            return new PlcTextCheck(false, "empty", stored.Length,
                $"it is empty now ({written.Length} characters were written)");

        if (previous is not null && Same(previous, stored))
            return new PlcTextCheck(false, "unchanged", stored.Length,
                $"it still holds the text from before the write ({stored.Length} characters; {written.Length} were written)");

        return new PlcTextCheck(false, "different", stored.Length,
            $"it holds different text ({stored.Length} characters; {written.Length} were written; {FirstDifference(written, stored)})");
    }

    /// <summary>A stable fingerprint of code as compared by <see cref="Same"/> (hex SHA-256 of the normalised form).</summary>
    public static string Fingerprint(string? text)
    {
        string normalized;
        if (GraphicalCodeRenderer.RootTag(text) is not null)
        {
            try { normalized = GraphicalXml.Canonical(text!); }
            catch (System.Xml.XmlException) { normalized = NormalizeText(text); }
        }
        else
        {
            normalized = NormalizeText(text);
        }
        return Sha256(normalized);
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string FirstDifference(string written, string stored)
    {
        if (GraphicalCodeRenderer.RootTag(written) is not null)
        {
            try
            {
                var (a, b) = (GraphicalXml.Canonical(written), GraphicalXml.Canonical(stored));
                var at = CommonPrefix(a, b);
                return $"first difference in the XML without layout whitespace at character {at + 1}: written '{Excerpt(a, at)}', stored '{Excerpt(b, at)}'";
            }
            catch (System.Xml.XmlException)
            {
                return "the stored body is not well-formed XML";
            }
        }

        var (w, s) = (NormalizeText(written).Split('\n'), NormalizeText(stored).Split('\n'));
        for (var i = 0; i < Math.Max(w.Length, s.Length); i++)
        {
            var (wl, sl) = (i < w.Length ? w[i] : null, i < s.Length ? s[i] : null);
            if (!string.Equals(wl, sl, StringComparison.Ordinal))
                return $"first difference at line {i + 1}: written {Quote(wl)}, stored {Quote(sl)}";
        }
        return "the texts differ";
    }

    private static int CommonPrefix(string a, string b)
    {
        var i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i])
            i++;
        return i;
    }

    private static string Excerpt(string text, int at)
    {
        var start = Math.Max(0, at - 20);
        return text.Substring(start, Math.Min(60, text.Length - start));
    }

    private static string Quote(string? line)
        => line is null ? "(no line)" : "'" + (line.Length > 80 ? line[..80] + "…" : line) + "'";
}
