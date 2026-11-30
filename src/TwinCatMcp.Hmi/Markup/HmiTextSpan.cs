namespace TwinCatMcp.Hmi.Markup;

/// <summary>
/// A range of characters in a source string. Every node and attribute keeps the span it was read from, so a later
/// edit can replace exactly those characters and leave the rest of the file byte-for-byte as the designer wrote it.
/// </summary>
public readonly record struct HmiTextSpan(int Start, int Length)
{
    public int End => Start + Length;

    public static HmiTextSpan FromBounds(int start, int end) => new(start, end - start);

    public bool Contains(int offset) => offset >= Start && offset < End;

    public string Slice(string text) => text.Substring(Start, Length);

    public override string ToString() => $"[{Start}..{End})";
}
