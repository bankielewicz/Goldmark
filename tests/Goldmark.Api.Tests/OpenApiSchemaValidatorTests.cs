using System.Text.Json;
using Goldmark.OpenApi.Schema;

namespace Goldmark.Api.Tests;

/// <summary>
/// The in-repo JSON Schema validator (DEC-048 item 2): each keyword it implements passes and fails as JSON Schema says,
/// a closed object refuses what its schema doesn't declare, and a schema holding anything else is refused by name, so no
/// keyword of the OpenAPI document can go unchecked.
/// </summary>
public sealed class OpenApiSchemaValidatorTests
{
    private const string Document = """
        {
          "components": {
            "schemas": {
              "Name": { "type": "string", "maxLength": 3 },
              "Tree": {
                "type": "object",
                "required": ["name"],
                "properties": {
                  "name": { "$ref": "#/components/schemas/Name" },
                  "children": { "type": "array", "items": { "$ref": "#/components/schemas/Tree" } }
                }
              },
              "Loop": { "$ref": "#/components/schemas/Loop" },
              "a/b~c": { "type": "boolean" }
            }
          }
        }
        """;

    public static TheoryData<string, string, bool> Keywords => new()
    {
        // type
        { """{"type":"null"}""", "null", true },
        { """{"type":"null"}""", "0", false },
        { """{"type":"boolean"}""", "false", true },
        { """{"type":"boolean"}""", "\"false\"", false },
        { """{"type":"object"}""", "{}", true },
        { """{"type":"object"}""", "[]", false },
        { """{"type":"array"}""", "[]", true },
        { """{"type":"array"}""", "{}", false },
        { """{"type":"string"}""", "\"\"", true },
        { """{"type":"string"}""", "1", false },
        { """{"type":"number"}""", "1.5", true },
        { """{"type":"number"}""", "\"1.5\"", false },
        { """{"type":"integer"}""", "7", true },
        { """{"type":"integer"}""", "7.0", true },
        { """{"type":"integer"}""", "7.5", false },
        { """{"type":"integer"}""", "\"7\"", false },
        { """{"type":["null","string"]}""", "null", true },
        { """{"type":["null","string"]}""", "\"x\"", true },
        { """{"type":["null","string"]}""", "1", false },
        // enum
        { """{"enum":["a",1,null]}""", "\"a\"", true },
        { """{"enum":["a",1,null]}""", "1", true },
        { """{"enum":["a",1,null]}""", "null", true },
        { """{"enum":["a",1,null]}""", "\"A\"", false },
        // required, properties
        { """{"required":["a"]}""", """{"a":null}""", true },
        { """{"required":["a"]}""", """{"b":1}""", false },
        { """{"required":["a"]}""", "[]", true },
        { """{"properties":{"a":{"type":"string"}}}""", """{"a":"x"}""", true },
        { """{"properties":{"a":{"type":"string"}}}""", """{"a":1}""", false },
        { """{"properties":{"a":{"type":"string"}}}""", "{}", true },
        // additionalProperties
        { """{"properties":{"a":{}},"additionalProperties":false}""", """{"a":1}""", true },
        { """{"properties":{"a":{}},"additionalProperties":false}""", """{"a":1,"b":2}""", false },
        { """{"additionalProperties":{"type":"integer"}}""", """{"a":1,"b":2}""", true },
        { """{"additionalProperties":{"type":"integer"}}""", """{"a":1,"b":"2"}""", false },
        { """{"properties":{"a":{"type":"string"}},"additionalProperties":{"type":"integer"}}""", """{"a":"x","b":2}""", true },
        // items
        { """{"items":{"type":"integer"}}""", "[1,2]", true },
        { """{"items":{"type":"integer"}}""", "[1,\"2\"]", false },
        { """{"items":{"type":"integer"}}""", "[]", true },
        // anyOf, oneOf
        { """{"anyOf":[{"type":"string"},{"type":"boolean"}]}""", "true", true },
        { """{"anyOf":[{"type":"number"},{"type":"integer"}]}""", "1", true },
        { """{"anyOf":[{"type":"string"},{"type":"boolean"}]}""", "1", false },
        { """{"oneOf":[{"type":"null"},{"type":"string"}]}""", "null", true },
        { """{"oneOf":[{"type":"null"},{"type":"string"}]}""", "1", false },
        { """{"oneOf":[{"type":"number"},{"type":"integer"}]}""", "1", false },
        { """{"oneOf":[{"type":"number"},{"type":"integer"}]}""", "1.5", true },
        // $ref, with the keywords beside it
        { """{"$ref":"#/components/schemas/Name"}""", "\"abc\"", true },
        { """{"$ref":"#/components/schemas/Name"}""", "\"abcd\"", false },
        { """{"$ref":"#/components/schemas/Name","enum":["abc"]}""", "\"ab\"", false },
        { """{"$ref":"#/components/schemas/a~1b~0c"}""", "true", true },
        { """{"$ref":"#/components/schemas/a~1b~0c"}""", "1", false },
        // format
        { """{"format":"uuid"}""", "\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\"", true },
        { """{"format":"uuid"}""", "\"3f2504e04f8911d39a0c0305e82c3301\"", false },
        { """{"format":"date"}""", "\"2026-11-30\"", true },
        { """{"format":"date"}""", "\"2026-11-31\"", false },
        { """{"format":"date"}""", "\"30/11/2026\"", false },
        { """{"format":"date-time"}""", "\"2026-11-30T16:29:00Z\"", true },
        { """{"format":"date-time"}""", "\"2026-11-30T16:29:00.1234567Z\"", true },
        { """{"format":"date-time"}""", "\"2026-11-30T16:29:00+00:00\"", true },
        { """{"format":"date-time"}""", "\"2026-11-30T16:29:00\"", false },
        { """{"format":"date-time"}""", "\"2026-11-30 16:29:00Z\"", false },
        { """{"format":"date-time"}""", "\"2026-13-30T16:29:00Z\"", false },
        { """{"format":"decimal"}""", "\"-12.50\"", true },
        { """{"format":"decimal"}""", "\"12\"", true },
        { """{"format":"decimal"}""", "\"1e3\"", false },
        { """{"format":"decimal"}""", "\"12.\"", false },
        { """{"format":"decimal"}""", "12.5", true },
        { """{"format":"int32"}""", "2147483647", true },
        { """{"format":"int32"}""", "2147483648", false },
        { """{"format":"int32"}""", "1.5", false },
        { """{"format":"int32"}""", "\"2147483648\"", true },
        { """{"format":"int64"}""", "9223372036854775807", true },
        { """{"format":"int64"}""", "9223372036854775808", false },
        // maxLength counts characters, not UTF-16 units
        { """{"maxLength":2}""", "\"ab\"", true },
        { """{"maxLength":2}""", "\"abc\"", false },
        { """{"maxLength":2}""", "\"😀😀\"", true },
        { """{"maxLength":2}""", "123", true },
        // minimum, maximum
        { """{"minimum":1}""", "1", true },
        { """{"minimum":1}""", "0.999", false },
        { """{"maximum":200}""", "200", true },
        { """{"maximum":200}""", "200.5", false },
        { """{"maximum":200}""", "\"300\"", true },
        // annotations and the empty schema say nothing about a value
        { "{}", """{"anything":[1,null]}""", true },
        { """{"description":"x","title":"y","default":1,"examples":[2],"deprecated":true,"readOnly":true,"writeOnly":false,"x-note":3}""", "\"z\"", true },
    };

    [Theory]
    [MemberData(nameof(Keywords))]
    public void Each_keyword_passes_and_fails_as_JSON_Schema_says(string schema, string instance, bool valid)
    {
        var violations = Validate(schema, instance, closed: false);

        Assert.True(valid == (violations.Count == 0), $"{instance} against {schema}: {string.Join("; ", violations)}");
    }

    [Theory]
    [InlineData("""{"const":1}""", "/const", "the keyword const isn't implemented")]
    [InlineData("""{"pattern":"^a"}""", "/pattern", "the keyword pattern isn't implemented")]
    [InlineData("""{"allOf":[{}]}""", "/allOf", "the keyword allOf isn't implemented")]
    [InlineData("""{"not":{}}""", "/not", "the keyword not isn't implemented")]
    [InlineData("""{"minLength":1}""", "/minLength", "the keyword minLength isn't implemented")]
    [InlineData("""{"properties":{"a":{"items":{"uniqueItems":true}}}}""", "/properties/a/items/uniqueItems", "the keyword uniqueItems isn't implemented")]
    [InlineData("""{"anyOf":[{},{"if":{}}]}""", "/anyOf/1/if", "the keyword if isn't implemented")]
    [InlineData("""{"additionalProperties":{"nullable":true}}""", "/additionalProperties/nullable", "the keyword nullable isn't implemented")]
    [InlineData("""{"format":"email"}""", "/format", "the format \"email\" isn't checked (checked: date, date-time, decimal, int32, int64, uuid)")]
    [InlineData("""{"format":7}""", "/format", "the format 7 isn't checked (checked: date, date-time, decimal, int32, int64, uuid)")]
    [InlineData("""{"type":"text"}""", "/type", "the type \"text\" isn't a JSON type")]
    [InlineData("""{"type":[]}""", "/type", "type must be a name or an array of names")]
    [InlineData("""{"enum":[]}""", "/enum", "enum must be an array with at least one value")]
    [InlineData("""{"required":"a"}""", "/required", "required must be an array of names")]
    [InlineData("""{"items":[{}]}""", "/items", "a schema that is an array, not an object")]
    [InlineData("""{"items":true}""", "/items", "a schema that is a boolean, not an object")]
    [InlineData("""{"oneOf":[]}""", "/oneOf", "oneOf must be an array with at least one schema")]
    [InlineData("""{"maxLength":-1}""", "/maxLength", "maxLength must be a whole number, zero or more")]
    [InlineData("""{"minimum":"1"}""", "/minimum", "minimum must be a number")]
    [InlineData("""{"$ref":"#/components/schemas/Missing"}""", "/$ref", "a $ref to #/components/schemas/Missing, which the document doesn't hold")]
    [InlineData("""{"$ref":"other.json#/components/schemas/Name"}""", "/$ref", "a $ref to \"other.json#/components/schemas/Name\", not to #/components/schemas/…")]
    [InlineData("""{"$ref":"#/components/parameters/Name"}""", "/$ref", "a $ref to \"#/components/parameters/Name\", not to #/components/schemas/…")]
    public void A_schema_holding_anything_else_is_refused_with_the_keyword_and_its_pointer(string schema, string at, string what)
    {
        var refused = Assert.Throws<UnsupportedSchemaException>(() => Validator().Vet(Parse(schema), "#/x"));

        Assert.Equal("#/x" + at, refused.Pointer);
        Assert.Equal($"#/x{at}: {what}", refused.Message);
    }

    [Fact]
    public void Every_keyword_and_format_the_validator_implements_passes_the_vetting()
    {
        var schema = Parse("""
            {
              "type": ["object", "null"], "required": ["a"], "enum": [null, {"a": 1}],
              "properties": {
                "a": { "type": "integer", "format": "int32", "minimum": 0, "maximum": 9 },
                "b": { "type": "string", "maxLength": 9, "format": "uuid" },
                "c": { "anyOf": [{ "format": "date" }, { "format": "date-time" }], "oneOf": [{ "format": "decimal" }, { "format": "int64" }] },
                "d": { "$ref": "#/components/schemas/Tree", "description": "with a keyword beside it" }
              },
              "additionalProperties": { "items": { "additionalProperties": false } }
            }
            """);

        Validator().Vet(schema, "#/x");
    }

    [Fact]
    public void A_schema_that_refers_to_itself_through_a_property_validates_a_tree_of_any_depth()
    {
        var schema = """{"$ref":"#/components/schemas/Tree"}""";

        Assert.Empty(Validate(schema, """{"name":"a","children":[{"name":"b","children":[{"name":"c"}]},{"name":"d","children":[]}]}""", closed: true));

        var violation = Assert.Single(Validate(schema, """{"name":"a","children":[{"name":"b","children":[{"name":"long"}]}]}""", closed: true));
        Assert.Equal("/children/0/children/0/name", violation.InstancePointer);
        Assert.Equal("#/components/schemas/Name/maxLength", violation.SchemaPointer);
        Assert.Equal("is 4 characters long, more than 3", violation.Rule);
        Assert.Equal("/children/0/children/0/name is 4 characters long, more than 3 (schema #/components/schemas/Name/maxLength)", violation.ToString());
    }

    [Fact]
    public void A_reference_that_only_leads_back_to_itself_is_refused_instead_of_followed_for_ever()
    {
        var refused = Assert.Throws<UnsupportedSchemaException>(() => Validate("""{"$ref":"#/components/schemas/Loop"}""", "1", closed: false));

        Assert.Equal("#/components/schemas/Loop: a $ref that leads back to itself without describing a value", refused.Message);
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{}}}""", """{"a":1,"b":2}""", "/b")]
    [InlineData("""{"properties":{"a":{}}}""", """{"a":1,"b":2}""", "/b")]
    [InlineData("""{"type":["null","object"]}""", """{"b":2}""", "/b")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"array","items":{"type":"object","properties":{"x":{}}}}}}""", """{"a":[{"x":1},{"x":1,"y":2}]}""", "/a/1/y")]
    [InlineData("""{"oneOf":[{"type":"null"},{"$ref":"#/components/schemas/Tree"}]}""", """{"name":"a","extra":1}""", "")]
    public void A_closed_object_refuses_a_property_its_schema_does_not_declare_and_an_open_one_takes_it(string schema, string instance, string at)
    {
        var violation = Assert.Single(Validate(schema, instance, closed: true));

        Assert.Equal(at, violation.InstancePointer);
        Assert.Empty(Validate(schema, instance, closed: false));
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{}},"additionalProperties":true}""", """{"a":1,"b":2}""")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"integer"}}""", """{"a":1,"b":2}""")]
    [InlineData("{}", """{"a":1,"b":2}""")]
    [InlineData("""{"description":"anything"}""", """{"a":1}""")]
    public void A_schema_that_says_additionalProperties_or_nothing_about_objects_is_taken_at_its_word_when_closed(string schema, string instance) =>
        Assert.Empty(Validate(schema, instance, closed: true));

    [Fact]
    public void A_violation_names_the_instance_the_schema_keyword_and_the_rule_with_escaped_pointers()
    {
        var violations = Validate("""{"type":"object","required":["id"],"properties":{"a/b":{"properties":{"c~d":{"type":"string","enum":["x"]}}}}}""",
            """{"a/b":{"c~d":7}}""", closed: false);

        Assert.Equal(
        [
            "the value lacks the required property id (schema #/s/required)",
            "/a~1b/c~0d is a number, not string (schema #/s/properties/a~1b/properties/c~0d/type)",
            "/a~1b/c~0d is 7, not one of [\"x\"] (schema #/s/properties/a~1b/properties/c~0d/enum)",
        ], violations.Select(v => v.ToString()));
    }

    [Fact]
    public void A_value_that_matches_no_alternative_says_why_each_one_failed()
    {
        var violation = Assert.Single(Validate("""{"oneOf":[{"type":"null"},{"type":"string","maxLength":1}]}""", "\"ab\"", closed: false));

        Assert.Equal("#/s/oneOf", violation.SchemaPointer);
        Assert.Equal("matches none of the 2 alternatives of oneOf [0: the value is a string, not null (schema #/s/oneOf/0/type); " +
            "1: the value is 2 characters long, more than 1 (schema #/s/oneOf/1/maxLength)]", violation.Rule);
    }

    private static SchemaValidator Validator() => new(Parse(Document));

    private static IReadOnlyList<SchemaViolation> Validate(string schema, string instance, bool closed)
    {
        var validator = Validator();
        var parsed = Parse(schema);
        validator.Vet(parsed, "#/s");
        return validator.Validate(Parse(instance), parsed, "#/s", closed);
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
