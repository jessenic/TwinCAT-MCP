using TwinCatMcp.Hmi.Scripts;

namespace TwinCatMcp.Hmi.Tests.Scripts;

public sealed class HmiJsonSchemaTests
{
    private const string Schema = """
        {
          "type": "object",
          "definitions": { "ref": { "type": "string", "pattern": "^tchmi:" } },
          "properties": {
            "name": { "type": "string", "minLength": 1 },
            "count": { "type": "integer", "minimum": 0 },
            "kind": { "type": "string", "enum": ["A", "B"] },
            "type": { "$ref": "#/definitions/ref" },
            "items": { "type": "array", "items": { "type": "object", "required": ["id"] } },
            "value": { "anyOf": [ { "type": "object" }, { "type": "null" } ] }
          },
          "additionalProperties": false,
          "required": ["name"]
        }
        """;

    [Fact]
    public void A_valid_document_has_no_errors()
        => Assert.Empty(HmiJsonSchema.Validate("""{ "name": "x", "count": 2, "kind": "A", "type": "tchmi:general", "items": [ { "id": 1 } ], "value": null }""", Schema));

    [Theory]
    [InlineData("""{ }""", "missing required property \"name\"")]
    [InlineData("""{ "name": "" }""", "shorter than 1")]
    [InlineData("""{ "name": "x", "count": 1.5 }""", "expected integer")]
    [InlineData("""{ "name": "x", "count": -1 }""", "below the minimum")]
    [InlineData("""{ "name": "x", "kind": "C" }""", "is not one of")]
    [InlineData("""{ "name": "x", "type": "general" }""", "does not match the pattern")]
    [InlineData("""{ "name": "x", "items": [ {} ] }""", "$.items[0]: missing required property \"id\"")]
    [InlineData("""{ "name": "x", "value": 3 }""", "matches none of the allowed forms")]
    [InlineData("""{ "name": "x", "extra": true }""", "\"extra\" is not an allowed property")]
    [InlineData("""{ "name": 1 }""", "expected string")]
    public void Each_rule_is_reported_with_its_path(string json, string expected)
    {
        var errors = HmiJsonSchema.Validate(json, Schema);
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void OneOf_needs_exactly_one_match()
    {
        const string schema = """{ "oneOf": [ { "type": "string" }, { "type": "string", "minLength": 2 } ] }""";
        Assert.Empty(HmiJsonSchema.Validate("\"a\"", schema));
        Assert.Contains(HmiJsonSchema.Validate("\"ab\"", schema), e => e.Contains("more than one", StringComparison.Ordinal));
    }
}
