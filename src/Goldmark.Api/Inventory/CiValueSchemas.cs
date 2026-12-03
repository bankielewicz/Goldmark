using Goldmark.Api.Hosting;
using Microsoft.OpenApi;

namespace Goldmark.Api.Inventory;

/// <summary>Where a CI's attribute values appear, which decides what their schema allows.</summary>
internal enum CiValueUse
{
    /// <summary>A CI's values as the API sends them, by attribute name.</summary>
    Response,

    /// <summary>The values a request gives, by attribute name.</summary>
    Request,

    /// <summary>One value of a history entry, before or after the change; null when there was none.</summary>
    History,
}

/// <summary>
/// A property holding CI attribute values (<see cref="AttributeValues"/>), whose JSON depends on each attribute's kind,
/// which the generator can't see: its schema refers to <see cref="CiValueSchemas"/>' components.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class CiValuesAttribute(CiValueUse use) : ApiSchemaAttribute
{
    public CiValueUse Use { get; } = use;

    public override void Describe(OpenApiSchema schema, OpenApiDocument document)
    {
        CiValueSchemas.AddTo(document);
        switch (Use)
        {
            case CiValueUse.Response:
                schema.Type = JsonSchemaType.Object;
                schema.AdditionalProperties = new OpenApiSchemaReference(CiValueSchemas.Value, document);
                break;
            case CiValueUse.Request:
                schema.Type = JsonSchemaType.Object | JsonSchemaType.Null;
                schema.AdditionalProperties = new OpenApiSchemaReference(CiValueSchemas.Input, document);
                break;
            default:
                schema.Type = null;
                schema.AnyOf =
                [
                    new OpenApiSchemaReference(CiValueSchemas.Value, document),
                    new OpenApiSchema { Type = JsonSchemaType.Number, Description = "A number stored under an attribute the type has no definition of." },
                    new OpenApiSchema { Type = JsonSchemaType.Null },
                ];
                break;
        }
    }
}

/// <summary>
/// The OpenAPI document's components for CI attribute values (DEC-044 item 12) and a CI's JSON Merge Patch (DEC-048):
/// a value is sent as a string or a boolean, a number as a decimal string with every digit as stored, never a JSON number.
/// </summary>
internal static class CiValueSchemas
{
    public const string Value = "CiValue";
    public const string Input = "CiValueInput";
    public const string MergePatch = "CiMergePatch";

    /// <summary>Adds the components to <paramref name="document"/>, once, so references to them resolve while the document is made.</summary>
    public static void AddTo(OpenApiDocument document)
    {
        if (document.Components?.Schemas?.ContainsKey(Value) == true)
        {
            return;
        }

        foreach (var (name, schema) in Components(document))
        {
            // The generator's own mark of a component, without which it copies the schema into every place that refers to it.
            schema.Metadata = new Dictionary<string, object> { ["x-schema-id"] = name };
            document.AddComponent<IOpenApiSchema>(name, schema);
        }
    }

    private static IEnumerable<(string Name, OpenApiSchema Schema)> Components(OpenApiDocument document) =>
    [
        (Value, new OpenApiSchema
        {
            Description = "An attribute's value as the API sends it, by the attribute's kind. A number is a decimal string with every digit " +
                "as stored, never a JSON number.",
            AnyOf =
            [
                Text("A number attribute's value.", "decimal"),
                Text("A date attribute's value, `yyyy-MM-dd`.", "date"),
                Text("A CI reference attribute's value: the linked CI's ID.", "uuid"),
                Text("A text or a choice (enum) attribute's value."),
                new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "A yes/no attribute's value." },
            ],
        }),
        (Input, new OpenApiSchema
        {
            Description = "An attribute's value in a request, as the API sends it; a number may also be a JSON number, and is refused " +
                "rather than rounded when a decimal can't hold it exactly (`TooPrecise`, `NumberOutOfRange`). Null, or an empty text, " +
                "leaves the attribute without a value.",
            Type = JsonSchemaType.String | JsonSchemaType.Number | JsonSchemaType.Boolean | JsonSchemaType.Null,
        }),
        (MergePatch, new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Description = "A JSON Merge Patch of a CI (RFC 7396): a member left out keeps its value. Any other member is refused " +
                "(`UnknownField`); the members' names match in any case. The merged name and values are checked as PUT's are.",
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["name"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String | JsonSchemaType.Null,
                    Description = "The new name. It can't be cleared: null is refused (`Required`), as an empty name is.",
                },
                ["attributes"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object | JsonSchemaType.Null,
                    Description = "Merged by attribute name (exactly): a value replaces the attribute's, null clears it, and an attribute " +
                        "not named keeps its value. Null clears them all.",
                    AdditionalProperties = new OpenApiSchemaReference(Input, document),
                },
            },
        }),
    ];

    private static OpenApiSchema Text(string description, string? format = null) =>
        new() { Type = JsonSchemaType.String, Format = format, Description = description };
}
