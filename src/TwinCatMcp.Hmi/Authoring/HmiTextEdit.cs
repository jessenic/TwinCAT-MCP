using System.Text;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>
/// Replace the characters under <see cref="Span"/> with <see cref="NewText"/>. An insertion is an empty span. Edits
/// address the text a document was parsed from, so everything outside the spans stays byte for byte as it was.
/// </summary>
public readonly record struct HmiTextEdit(HmiTextSpan Span, string NewText)
{
    public static HmiTextEdit Insert(int offset, string text) => new(new HmiTextSpan(offset, 0), text);

    public static HmiTextEdit Delete(HmiTextSpan span) => new(span, "");

    /// <summary>
    /// Applies non-overlapping edits to <paramref name="text"/>. Two insertions at the same offset keep their order
    /// in the list. Overlapping edits are a bug in the caller and throw.
    /// </summary>
    public static string Apply(string text, IEnumerable<HmiTextEdit> edits)
    {
        var ordered = edits.Select((e, i) => (Edit: e, Index: i))
            .OrderBy(x => x.Edit.Span.Start).ThenBy(x => x.Edit.Span.Length).ThenBy(x => x.Index)
            .Select(x => x.Edit).ToList();
        var builder = new StringBuilder(text.Length + ordered.Sum(e => e.NewText.Length));
        var position = 0;
        foreach (var edit in ordered)
        {
            if (edit.Span.Start < position || edit.Span.End > text.Length)
                throw new InvalidOperationException($"Overlapping or out-of-range text edit at {edit.Span}.");
            builder.Append(text, position, edit.Span.Start - position);
            builder.Append(edit.NewText);
            position = edit.Span.End;
        }
        builder.Append(text, position, text.Length - position);
        return builder.ToString();
    }
}
