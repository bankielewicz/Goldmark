using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Goldmark.OpenApi.Schema;

/// <summary>
/// What an instance broke: where in the instance, which keyword of the schema, and what is wrong there, worded to follow
/// the place (<c>/name is a number, not string</c>).
/// </summary>
internal sealed record SchemaViolation(string InstancePointer, string SchemaPointer, string Rule)
{
    public override string ToString() => $"{(InstancePointer.Length == 0 ? "the value" : InstancePointer)} {Rule} (schema {SchemaPointer})";
}

/// <summary>
/// A schema uses a keyword, a format or a reference that <see cref="SchemaValidator"/> doesn't implement. It refuses
/// the schema instead of skipping the keyword, so nothing the document says goes unchecked (DEC-048 item 2).
/// </summary>
internal sealed class UnsupportedSchemaException(string pointer, string what) : Exception($"{pointer}: {what}")
{
    public string Pointer { get; } = pointer;
}

/// <summary>
/// Validates JSON against the JSON Schema subset that <c>spec/openapi/v1.json</c> uses (US-50, DEC-048 item 2): no
/// package. The keywords are <c>type</c>, <c>enum</c>, <c>properties</c>, <c>required</c>,
/// <c>additionalProperties</c>, <c>items</c>, <c>anyOf</c>, <c>oneOf</c>, <c>$ref</c> to a component, <c>format</c>
/// (<see cref="Formats"/>), <c>maxLength</c>, <c>minimum</c> and <c>maximum</c>; <see cref="Annotations"/> say nothing
/// about a value. Anything else is refused by <see cref="Vet"/>, which every schema passes before it is used.
/// </summary>
internal sealed partial class SchemaValidator
{
    /// <summary>Where the document keeps the schemas a <c>$ref</c> may name.</summary>
    public const string Components = "#/components/schemas/";

    /// <summary>The formats that are checked; a schema naming another is refused.</summary>
    public static readonly IReadOnlyList<string> Formats = ["date", "date-time", "decimal", "int32", "int64", "uuid"];

    /// <summary>Keywords that describe a value without constraining it.</summary>
    public static readonly IReadOnlyList<string> Annotations =
        ["description", "title", "default", "examples", "deprecated", "readOnly", "writeOnly"];

    private static readonly string[] Types = ["null", "boolean", "object", "array", "number", "string", "integer"];

    private readonly Dictionary<string, JsonElement> _components = new(StringComparer.Ordinal);

    /// <param name="document">The OpenAPI document, whose <c>components.schemas</c> the references resolve to.</param>
    public SchemaValidator(JsonElement document)
    {
        if (document.ValueKind == JsonValueKind.Object
            && document.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Object
            && components.TryGetProperty("schemas", out var schemas) && schemas.ValueKind == JsonValueKind.Object)
        {
            foreach (var schema in schemas.EnumerateObject())
            {
                _components[schema.Name] = schema.Value;
            }
        }
    }

    /// <summary>The component schemas, each with its pointer.</summary>
    public IEnumerable<(string Pointer, JsonElement Schema)> ComponentSchemas => _components.Select(c => (Components + Escape(c.Key), c.Value));

    /// <summary>
    /// Refuses <paramref name="schema"/> when it, or a schema inside it, holds anything this validator doesn't implement.
    /// A <c>$ref</c> must name an existing component; the component is vetted where it is declared.
    /// </summary>
    /// <exception cref="UnsupportedSchemaException">The keyword, format or construct, with its pointer.</exception>
    public void Vet(JsonElement schema, string pointer)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw new UnsupportedSchemaException(pointer, $"a schema that is {Kind(schema)}, not an object");
        }

        foreach (var keyword in schema.EnumerateObject())
        {
            var at = JsonPointer.Append(pointer, keyword.Name);
            var value = keyword.Value;
            switch (keyword.Name)
            {
                case "$ref":
                    Resolve(value, at);
                    break;
                case "type":
                    VetType(value, at);
                    break;
                case "enum":
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0, at, "enum must be an array with at least one value");
                    break;
                case "properties":
                    Require(value.ValueKind == JsonValueKind.Object, at, "properties must be an object");
                    foreach (var property in value.EnumerateObject())
                    {
                        Vet(property.Value, JsonPointer.Append(at, property.Name));
                    }

                    break;
                case "required":
                    Require(value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String), at,
                        "required must be an array of names");
                    break;
                case "additionalProperties":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        Vet(value, at);
                    }

                    break;
                case "items":
                    Vet(value, at);
                    break;
                case "anyOf" or "oneOf":
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0, at, $"{keyword.Name} must be an array with at least one schema");
                    var index = 0;
                    foreach (var alternative in value.EnumerateArray())
                    {
                        Vet(alternative, JsonPointer.Append(at, index++));
                    }

                    break;
                case "format":
                    Require(value.ValueKind == JsonValueKind.String && Formats.Contains(value.GetString(), StringComparer.Ordinal), at,
                        $"the format {value.GetRawText()} isn't checked (checked: {string.Join(", ", Formats)})");
                    break;
                case "maxLength":
                    Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var length) && length >= 0, at, "maxLength must be a whole number, zero or more");
                    break;
                case "minimum" or "maximum":
                    Require(value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _), at, $"{keyword.Name} must be a number");
                    break;
                default:
                    Require(Annotations.Contains(keyword.Name, StringComparer.Ordinal) || keyword.Name.StartsWith("x-", StringComparison.Ordinal), at,
                        $"the keyword {keyword.Name} isn't implemented");
                    break;
            }
        }
    }

    /// <summary>
    /// What <paramref name="instance"/> breaks in <paramref name="schema"/>; nothing when it is valid.
    /// </summary>
    /// <param name="instance">The JSON to check.</param>
    /// <param name="schema">A schema that passed <see cref="Vet"/>.</param>
    /// <param name="schemaPointer">Where the schema is, for the violations.</param>
    /// <param name="closed">
    /// Whether an object may hold only the properties its schema declares: true for what the API sends, so the document
    /// can't lag behind the API; false for what a client may send or must tolerate (US-54: added fields don't break it).
    /// A schema that says <c>additionalProperties</c> itself is taken at its word either way.
    /// </param>
    public IReadOnlyList<SchemaViolation> Validate(JsonElement instance, JsonElement schema, string schemaPointer, bool closed)
    {
        var violations = new List<SchemaViolation>();
        Check(instance, JsonPointer.Root, schema, schemaPointer, closed, violations, []);
        return violations;
    }

    private void Check(JsonElement instance, string at, JsonElement schema, string pointer, bool closed, List<SchemaViolation> violations,
        HashSet<(string Schema, string Instance)> open)
    {
        if (!open.Add((pointer, at)))
        {
            throw new UnsupportedSchemaException(pointer, "a $ref that leads back to itself without describing a value");
        }

        foreach (var keyword in schema.EnumerateObject())
        {
            var rule = JsonPointer.Append(pointer, keyword.Name);
            var value = keyword.Value;
            switch (keyword.Name)
            {
                case "$ref":
                    Check(instance, at, Resolve(value, rule), value.GetString()!, closed, violations, open);
                    break;
                case "type":
                    if (!TypeNames(value).Any(type => IsType(instance, type)))
                    {
                        violations.Add(new(at, rule, $"is {Kind(instance)}, not {string.Join(" or ", TypeNames(value))}"));
                    }

                    break;
                case "enum":
                    if (!value.EnumerateArray().Any(allowed => JsonElement.DeepEquals(allowed, instance)))
                    {
                        violations.Add(new(at, rule, $"is {Short(instance)}, not one of {Short(value)}"));
                    }

                    break;
                case "required" when instance.ValueKind == JsonValueKind.Object:
                    foreach (var name in value.EnumerateArray().Select(n => n.GetString()!).Where(name => !instance.TryGetProperty(name, out _)))
                    {
                        violations.Add(new(at, rule, $"lacks the required property {name}"));
                    }

                    break;
                case "properties" when instance.ValueKind == JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        if (instance.TryGetProperty(property.Name, out var member))
                        {
                            Check(member, JsonPointer.Append(at, property.Name), property.Value, JsonPointer.Append(rule, property.Name), closed, violations, open);
                        }
                    }

                    break;
                case "items" when instance.ValueKind == JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in instance.EnumerateArray())
                    {
                        Check(item, JsonPointer.Append(at, index++), value, rule, closed, violations, open);
                    }

                    break;
                case "anyOf" or "oneOf":
                    CheckAlternatives(instance, at, keyword.Name, value, rule, closed, violations, open);
                    break;
                case "format":
                    if (FormatProblem(instance, value.GetString()!) is { } problem)
                    {
                        violations.Add(new(at, rule, problem));
                    }

                    break;
                case "maxLength" when instance.ValueKind == JsonValueKind.String:
                    var length = instance.GetString()!.EnumerateRunes().Count();
                    if (length > value.GetInt32())
                    {
                        violations.Add(new(at, rule, $"is {length} characters long, more than {value.GetInt32()}"));
                    }

                    break;
                case "minimum" or "maximum" when instance.ValueKind == JsonValueKind.Number:
                    var bound = value.GetDecimal();
                    var beyond = instance.TryGetDecimal(out var number)
                        ? (keyword.Name == "minimum" ? number < bound : number > bound)
                        : (keyword.Name == "minimum" ? instance.GetDouble() < (double)bound : instance.GetDouble() > (double)bound);
                    if (beyond)
                    {
                        violations.Add(new(at, rule, $"is {instance.GetRawText()}, {(keyword.Name == "minimum" ? "less" : "more")} than {value.GetRawText()}"));
                    }

                    break;
                default:
                    break;
            }
        }

        if (instance.ValueKind == JsonValueKind.Object)
        {
            CheckOtherProperties(instance, at, schema, pointer, closed, violations, open);
        }

        open.Remove((pointer, at));
    }

    /// <summary>The properties that <c>properties</c> doesn't name: judged by <c>additionalProperties</c>, or refused when the object is closed.</summary>
    private void CheckOtherProperties(JsonElement instance, string at, JsonElement schema, string pointer, bool closed, List<SchemaViolation> violations,
        HashSet<(string Schema, string Instance)> open)
    {
        var declared = schema.TryGetProperty("properties", out var properties) ? properties : default;
        var others = instance.EnumerateObject().Where(member => declared.ValueKind != JsonValueKind.Object || !declared.TryGetProperty(member.Name, out _));
        if (schema.TryGetProperty("additionalProperties", out var additional))
        {
            var rule = JsonPointer.Append(pointer, "additionalProperties");
            foreach (var member in others)
            {
                if (additional.ValueKind == JsonValueKind.False)
                {
                    violations.Add(new(JsonPointer.Append(at, member.Name), rule, "is a property the schema doesn't allow"));
                }
                else if (additional.ValueKind == JsonValueKind.Object)
                {
                    Check(member.Value, JsonPointer.Append(at, member.Name), additional, rule, closed, violations, open);
                }
            }
        }
        else if (closed && (declared.ValueKind == JsonValueKind.Object || (schema.TryGetProperty("type", out var type) && TypeNames(type).Contains("object", StringComparer.Ordinal))))
        {
            foreach (var member in others)
            {
                violations.Add(new(JsonPointer.Append(at, member.Name), pointer, "is a property the schema doesn't declare"));
            }
        }
    }

    private void CheckAlternatives(JsonElement instance, string at, string keyword, JsonElement alternatives, string rule, bool closed,
        List<SchemaViolation> violations, HashSet<(string Schema, string Instance)> open)
    {
        var matched = 0;
        var reasons = new List<string>();
        var index = 0;
        foreach (var alternative in alternatives.EnumerateArray())
        {
            var found = new List<SchemaViolation>();
            Check(instance, at, alternative, JsonPointer.Append(rule, index), closed, found, open);
            if (found.Count == 0)
            {
                matched++;
            }
            else
            {
                reasons.Add($"{index}: {found[0]}");
            }

            index++;
        }

        if (matched == 0)
        {
            violations.Add(new(at, rule, $"matches none of the {index} alternatives of {keyword} [{string.Join("; ", reasons)}]"));
        }
        else if (matched > 1 && keyword == "oneOf")
        {
            violations.Add(new(at, rule, $"matches {matched} alternatives of oneOf, which allows exactly one"));
        }
    }

    private JsonElement Resolve(JsonElement reference, string at)
    {
        if (reference.ValueKind != JsonValueKind.String || reference.GetString() is not { } target || !target.StartsWith(Components, StringComparison.Ordinal))
        {
            throw new UnsupportedSchemaException(at, $"a $ref to {reference.GetRawText()}, not to {Components}…");
        }

        var name = target[Components.Length..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        return _components.TryGetValue(name, out var schema) ? schema : throw new UnsupportedSchemaException(at, $"a $ref to {target}, which the document doesn't hold");
    }

    private static void VetType(JsonElement value, string at)
    {
        var names = value.ValueKind switch
        {
            JsonValueKind.String => [value],
            JsonValueKind.Array when value.GetArrayLength() > 0 => value.EnumerateArray().ToList(),
            _ => throw new UnsupportedSchemaException(at, "type must be a name or an array of names"),
        };
        foreach (var name in names)
        {
            Require(name.ValueKind == JsonValueKind.String && Types.Contains(name.GetString(), StringComparer.Ordinal), at, $"the type {name.GetRawText()} isn't a JSON type");
        }
    }

    private static List<string> TypeNames(JsonElement type) =>
        type.ValueKind == JsonValueKind.String ? [type.GetString()!] : [.. type.EnumerateArray().Select(name => name.GetString()!)];

    private static bool IsType(JsonElement instance, string type) => type switch
    {
        "null" => instance.ValueKind == JsonValueKind.Null,
        "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => instance.ValueKind == JsonValueKind.Object,
        "array" => instance.ValueKind == JsonValueKind.Array,
        "string" => instance.ValueKind == JsonValueKind.String,
        "number" => instance.ValueKind == JsonValueKind.Number,
        _ => instance.ValueKind == JsonValueKind.Number && IsWhole(instance),
    };

    /// <summary>A number without a fraction; <c>1.0</c> is one, as JSON Schema counts it.</summary>
    private static bool IsWhole(JsonElement number) =>
        number.TryGetDecimal(out var value) ? value == decimal.Truncate(value) : Math.Abs(number.GetDouble() % 1) < double.Epsilon;

    /// <summary>What is wrong with <paramref name="instance"/> for <paramref name="format"/>; null when nothing, or when the format is about another kind of value.</summary>
    private static string? FormatProblem(JsonElement instance, string format)
    {
        if (instance.ValueKind == JsonValueKind.String)
        {
            var text = instance.GetString()!;
            var valid = format switch
            {
                "uuid" => Guid.TryParseExact(text, "D", out _),
                "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                "date-time" => Rfc3339().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                "decimal" => DecimalText().IsMatch(text),
                _ => true,
            };
            return valid ? null : $"is {Short(instance)}, not a {format}";
        }

        if (instance.ValueKind == JsonValueKind.Number && format is "int32" or "int64")
        {
            var fits = IsWhole(instance) && instance.TryGetDecimal(out var value)
                && (format == "int32" ? value is >= int.MinValue and <= int.MaxValue : value is >= long.MinValue and <= long.MaxValue);
            return fits ? null : $"is {instance.GetRawText()}, not an {format}";
        }

        return null;
    }

    private static void Require(bool holds, string at, string what)
    {
        if (!holds)
        {
            throw new UnsupportedSchemaException(at, what);
        }
    }

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        _ => "nothing",
    };

    private static string Short(JsonElement value)
    {
        var text = JsonSerializer.Serialize(value);
        return text.Length <= 80 ? text : text[..77] + "…";
    }

    private static string Escape(string name) => JsonPointer.Append(JsonPointer.Root, name)[1..];

    /// <summary>RFC 3339's date-time: a date, <c>T</c>, a time with optional fractions, and <c>Z</c> or an offset.</summary>
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc3339();

    /// <summary>A decimal number as text, as the API sends a CI's number (DEC-044 item 12): digits, with an optional sign and fraction.</summary>
    [GeneratedRegex(@"^-?\d+(\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalText();
}
