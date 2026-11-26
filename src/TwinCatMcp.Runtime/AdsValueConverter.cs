using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TwinCAT.TypeSystem;

namespace TwinCatMcp.Runtime;

/// <summary>
/// Turns a value read through the ADS symbol API into plain JSON. Primitives arrive as CLR values, but
/// structs, function blocks and arrays arrive as <c>DynamicValue</c> objects (<see cref="IStructValue"/>,
/// <see cref="IArrayValue"/>) whose own properties (raw buffers, the symbol, an <c>Encoding</c>) can't be
/// serialized, so they are walked member by member instead. Arrays of primitives arrive as CLR arrays that
/// may not be zero-based (<c>ARRAY [1..4]</c> is an <c>Int16[*]</c>), which the JSON serializer rejects, so
/// they are enumerated. Enum values become their member name when the data type is known.
///
/// Beckhoff.TwinCAT.Ads.Json's ValueJsonConverter was tried instead: it wraps every member as
/// <c>{"value": "3"}</c> with numbers as strings, which is harder for a client to use than typed JSON.
/// </summary>
public static class AdsValueConverter
{
    private const int MaxDepth = 32;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <param name="value">The value from a symbol read.</param>
    /// <param name="dataType">The symbol's data type, when known; used to name enum values.</param>
    public static JsonNode? ToJson(object? value, IDataType? dataType = null) => Convert(value, dataType, 0);

    private static JsonNode? Convert(object? value, IDataType? dataType, int depth)
    {
        if (value is null)
            return null;
        if (depth > MaxDepth)
            return JsonValue.Create("<nested too deep>");

        var resolved = Resolve(dataType);
        switch (value)
        {
            case string s:
                return JsonValue.Create(s);
            case bool or byte or sbyte or short or ushort or int or uint or long or ulong:
                return resolved is IEnumType enumType && EnumName(enumType, value) is { } name
                    ? JsonValue.Create(name)
                    : JsonSerializer.SerializeToNode(value, value.GetType(), Json);
            case float or double or decimal:
            case DateTime or DateTimeOffset or TimeSpan or Guid:
                return JsonSerializer.SerializeToNode(value, value.GetType(), Json);
            case IEnumValue enumValue:
                return JsonValue.Create(enumValue.Name);
            case IStructValue structValue:
                return ConvertStruct(structValue, depth);
            case IArrayValue arrayValue:
                return arrayValue.TryGetArrayElementValues(out var elements)
                    ? new JsonArray(elements.Select(e => Convert(e, ElementType(arrayValue, resolved), depth + 1)).ToArray())
                    : JsonValue.Create("<array value could not be read>");
            case byte[] bytes:
                return new JsonArray(bytes.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray());
            case System.Collections.IEnumerable sequence:
                var elementType = (resolved as IArrayType)?.ElementType;
                return new JsonArray(sequence.Cast<object?>().Select(e => Convert(e, elementType, depth + 1)).ToArray());
        }

        try
        {
            return JsonSerializer.SerializeToNode(value, value.GetType(), Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return JsonValue.Create(value.ToString());
        }
    }

    private static JsonObject ConvertStruct(IStructValue value, int depth)
    {
        var result = new JsonObject();
        var members = Resolve((value as IValue)?.DataType) is IInterfaceType type ? type.AllMembers : null;
        if (members is null)
            return result;

        foreach (var member in members)
        {
            var name = member.InstanceName;
            result[name] = value.TryGetMemberValue(name, out var memberValue)
                ? Convert(memberValue, member.DataType, depth + 1)
                : JsonValue.Create("<not readable>");
        }

        return result;
    }

    private static IDataType? ElementType(IArrayValue value, IDataType? resolved)
        => (Resolve((value as IValue)?.DataType) as IArrayType ?? resolved as IArrayType)?.ElementType;

    /// <summary>
    /// Follows plain aliases (TYPE x : y) to the type that says whether a value is an enum, struct or array.
    /// Only the Alias category is followed: ADS enum types also implement <see cref="IAliasType"/> (an alias of
    /// their base integer), and following them would lose the enum.
    /// </summary>
    private static IDataType? Resolve(IDataType? type)
    {
        for (var i = 0; i < 8 && type is { Category: DataTypeCategory.Alias } and IAliasType alias && alias.BaseType is { } baseType; i++)
            type = baseType;
        return type;
    }

    /// <summary>The enum member name for a primitive value, or null when no member has that value.</summary>
    public static string? EnumName(IEnumType type, object value)
    {
        if (!TryToInt64(value, out var number))
            return null;

        foreach (var member in type.EnumValues)
        {
            if (TryToInt64(member.Primitive, out var candidate) && candidate == number)
                return member.Name;
        }

        return null;
    }

    private static bool TryToInt64(object? value, out long number)
    {
        try
        {
            number = value is ulong u ? unchecked((long)u) : System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return value is not null && value is not bool;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            number = 0;
            return false;
        }
    }
}
