using System.Text;
using System.Text.Json;

namespace TwinCatMcp.Hmi.UserControls;

/// <summary>
/// A JSON value with where it sits in the text (character offsets), for span edits that leave every other character
/// of a file as it was: property order, indentation, number spelling ("10.0") and comments stay.
/// </summary>
public sealed class HmiJsonSpan
{
    public JsonValueKind Kind { get; init; }

    /// <summary>Offset of the value's first character.</summary>
    public int Start { get; init; }

    /// <summary>Offset after the value's last character.</summary>
    public int End { get; init; }

    /// <summary>Object members in file order, with the offset of the name's opening quote.</summary>
    public IReadOnlyList<(string Name, int NameStart, HmiJsonSpan Value)> Properties { get; init; } = [];

    /// <summary>Array items in file order.</summary>
    public IReadOnlyList<HmiJsonSpan> Items { get; init; } = [];

    public HmiJsonSpan? this[string name] => Properties.FirstOrDefault(p => p.Name == name).Value;

    public string Text(string source) => source[Start..End];

    /// <summary>Parses <paramref name="text"/> (comments and trailing commas allowed) into spans.</summary>
    /// <exception cref="JsonException">The text is not JSON.</exception>
    public static HmiJsonSpan Parse(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        // Byte offset -> character offset (surrogate pairs count as two chars, like string indexes).
        var map = new int[bytes.Length + 1];
        var chars = 0;
        for (var i = 0; i < bytes.Length;)
        {
            var b = bytes[i];
            var length = b < 0x80 ? 1 : b < 0xE0 ? 2 : b < 0xF0 ? 3 : 4;
            for (var k = 0; k < length && i + k < bytes.Length; k++)
                map[i + k] = chars;
            chars += length == 4 ? 2 : 1;
            i += length;
        }
        map[bytes.Length] = chars;
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read())
            throw new JsonException("The text is empty.");
        var root = ReadValue(ref reader, map);
        if (reader.Read())
            throw new JsonException("Text after the JSON value.");
        return root;
    }

    private static HmiJsonSpan ReadValue(ref Utf8JsonReader reader, int[] map)
    {
        var start = (int)reader.TokenStartIndex;
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                var properties = new List<(string, int, HmiJsonSpan)>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var nameStart = (int)reader.TokenStartIndex;
                    var name = reader.GetString()!;
                    reader.Read();
                    properties.Add((name, map[nameStart], ReadValue(ref reader, map)));
                }
                return new HmiJsonSpan { Kind = JsonValueKind.Object, Start = map[start], End = map[(int)reader.BytesConsumed], Properties = properties };
            }
            case JsonTokenType.StartArray:
            {
                var items = new List<HmiJsonSpan>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    items.Add(ReadValue(ref reader, map));
                return new HmiJsonSpan { Kind = JsonValueKind.Array, Start = map[start], End = map[(int)reader.BytesConsumed], Items = items };
            }
            default:
                var kind = reader.TokenType switch
                {
                    JsonTokenType.String => JsonValueKind.String,
                    JsonTokenType.Number => JsonValueKind.Number,
                    JsonTokenType.True => JsonValueKind.True,
                    JsonTokenType.False => JsonValueKind.False,
                    _ => JsonValueKind.Null,
                };
                return new HmiJsonSpan { Kind = kind, Start = map[start], End = map[(int)reader.BytesConsumed] };
        }
    }
}
