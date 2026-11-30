using System.Text;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>
/// A unified diff of two versions of a file, for dry runs and results. Common leading and trailing lines are cut
/// before the line LCS runs, so a span edit on a large page costs only as much as the changed region.
/// </summary>
public static class HmiUnifiedDiff
{
    /// <summary>Beyond this many changed lines on each side the diff is summarised instead of computed line by line.</summary>
    private const int MaxMiddleLines = 1500;

    public static string Create(string oldText, string newText, string path, int context = 3)
    {
        if (oldText == newText)
            return "";
        var a = SplitLines(oldText);
        var b = SplitLines(newText);

        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
            suffix++;

        var oldMiddle = a.Length - prefix - suffix;
        var newMiddle = b.Length - prefix - suffix;
        var script = new List<(char Op, int A, int B)>(); // ' ' both, '-' from a, '+' from b (indexes into a or b)
        for (var i = 0; i < prefix; i++)
            script.Add((' ', i, i));
        if (oldMiddle > MaxMiddleLines || newMiddle > MaxMiddleLines)
        {
            for (var i = 0; i < oldMiddle; i++)
                script.Add(('-', prefix + i, -1));
            for (var j = 0; j < newMiddle; j++)
                script.Add(('+', -1, prefix + j));
        }
        else
        {
            script.AddRange(Lcs(a, b, prefix, oldMiddle, newMiddle));
        }
        for (var i = 0; i < suffix; i++)
            script.Add((' ', a.Length - suffix + i, b.Length - suffix + i));

        var builder = new StringBuilder();
        builder.Append("--- a/").Append(path).Append('\n');
        builder.Append("+++ b/").Append(path).Append('\n');

        var index = 0;
        while (index < script.Count)
        {
            // Find the next change.
            var first = script.FindIndex(index, s => s.Op != ' ');
            if (first < 0)
                break;
            var start = Math.Max(index, first - context);
            var end = first;
            // Extend the hunk while changes are within 2*context of each other.
            var last = first;
            for (var k = first; k < script.Count; k++)
            {
                if (script[k].Op != ' ')
                    last = k;
                else if (k - last > 2 * context)
                    break;
            }
            end = Math.Min(script.Count, last + context + 1);

            var oldStart = 0; var newStart = 0; var oldCount = 0; var newCount = 0;
            // Line numbers: count lines before 'start'.
            for (var k = 0; k < start; k++)
            {
                if (script[k].Op != '+') oldStart++;
                if (script[k].Op != '-') newStart++;
            }
            for (var k = start; k < end; k++)
            {
                if (script[k].Op != '+') oldCount++;
                if (script[k].Op != '-') newCount++;
            }
            builder.Append("@@ -").Append(oldCount == 0 ? oldStart : oldStart + 1).Append(',').Append(oldCount)
                .Append(" +").Append(newCount == 0 ? newStart : newStart + 1).Append(',').Append(newCount).Append(" @@\n");
            for (var k = start; k < end; k++)
            {
                var (op, ia, ib) = script[k];
                var line = op == '+' ? b[ib] : a[ia];
                builder.Append(op).Append(line.TrimEnd('\r')).Append('\n');
            }
            index = end;
        }
        return builder.ToString();
    }

    /// <summary>Changed lines (added plus removed) in a diff made by <see cref="Create"/>.</summary>
    public static int ChangedLines(string diff)
        => diff.Split('\n').Count(l => (l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal)) || (l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal)));

    private static string[] SplitLines(string text)
    {
        if (text.Length == 0)
            return [];
        var lines = text.Split('\n');
        // A trailing newline does not start another line.
        return text.EndsWith('\n') ? lines[..^1] : lines;
    }

    private static IEnumerable<(char, int, int)> Lcs(string[] a, string[] b, int offset, int n, int m)
    {
        var table = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                table[i, j] = a[offset + i] == b[offset + j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[offset + x] == b[offset + y]) { yield return (' ', offset + x, offset + y); x++; y++; }
            else if (table[x + 1, y] >= table[x, y + 1]) { yield return ('-', offset + x, -1); x++; }
            else { yield return ('+', -1, offset + y); y++; }
        }
        for (; x < n; x++) yield return ('-', offset + x, -1);
        for (; y < m; y++) yield return ('+', -1, offset + y);
    }
}
