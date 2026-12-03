using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Goldmark.OpenApi.Breaking;

/// <summary>
/// Reads an OpenAPI 3.1 document into a <see cref="ContractDocument"/>. Every object level has a list of the members
/// it understands; any other member is refused with its JSON Pointer (<see cref="UnsupportedConstructException"/>), so
/// the comparison never runs on a document it only half read. Extensions (<c>x-*</c>), descriptions, summaries, tags,
/// examples and <c>deprecated</c> are documentation and are ignored.
/// </summary>
internal sealed partial class DocumentReader
{
    private const string SchemaReferencePrefix = "#/components/schemas/";

    private static readonly string[] Methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];
    private static readonly string[] Documentation = ["description", "summary", "title", "tags", "externalDocs", "example", "examples", "deprecated"];
    private static readonly string[] SchemaTypes = ["array", "boolean", "integer", "null", "number", "object", "string"];
    private static readonly string[] Compositions = ["anyOf", "oneOf"];
    private static readonly string[] BoundKeywords = ["minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems"];

    private readonly string _name;
    private readonly List<(string Pointer, string Name)> _references = [];

    private DocumentReader(string name) => _name = name;

    [GeneratedRegex("^[0-9]{3}$")]
    private static partial Regex StatusPattern();

    /// <summary>Reads <paramref name="json"/>; <paramref name="name"/> says which document it is in messages.</summary>
    public static ContractDocument Read(string json, string name)
    {
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return new DocumentReader(name).ReadDocument(parsed.RootElement);
        }
        catch (JsonException e)
        {
            throw new CheckInputException($"{name} is not valid JSON: {e.Message}");
        }
    }

    private static string Canonical(JsonElement value)
    {
        var text = new StringBuilder();
        AppendCanonical(text, value);
        return text.ToString();
    }

    private static void AppendCanonical(StringBuilder text, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                text.Append('{');
                var first = true;
                foreach (var member in value.EnumerateObject().OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    text.Append(first ? "" : ",").Append(JsonSerializer.Serialize(member.Name)).Append(':');
                    AppendCanonical(text, member.Value);
                    first = false;
                }

                text.Append('}');
                break;
            case JsonValueKind.Array:
                text.Append('[');
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    text.Append(index++ == 0 ? "" : ",");
                    AppendCanonical(text, item);
                }

                text.Append(']');
                break;
            case JsonValueKind.String:
                text.Append(JsonSerializer.Serialize(value.GetString()));
                break;
            default:
                text.Append(value.GetRawText());
                break;
        }
    }

    private UnsupportedConstructException Refuse(string pointer, string keyword, string reason) => new(_name, pointer, keyword, reason);

    private JsonElement Object(JsonElement value, string pointer, string what)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Refuse(pointer, what, "expected an object");
        }

        return value;
    }

    /// <summary>Refuses every member of <paramref name="value"/> that is not in <paramref name="understood"/>, documentation or an extension.</summary>
    private void Understand(JsonElement value, string pointer, params string[] understood)
    {
        foreach (var member in value.EnumerateObject())
        {
            if (member.Name.StartsWith("x-", StringComparison.Ordinal)
                || Documentation.Contains(member.Name, StringComparer.Ordinal)
                || understood.Contains(member.Name, StringComparer.Ordinal))
            {
                continue;
            }

            throw Refuse(JsonPointer.Append(pointer, member.Name), member.Name, "the checker has no rule for it");
        }
    }

    private string Text(JsonElement value, string pointer, string keyword)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw Refuse(pointer, keyword, "expected a string");
        }

        return value.GetString()!;
    }

    private bool Flag(JsonElement owner, string name, string pointer) =>
        owner.TryGetProperty(name, out var value)
            ? value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : throw Refuse(JsonPointer.Append(pointer, name), name, "expected true or false")
            : false;

    private ContractDocument ReadDocument(JsonElement root)
    {
        Object(root, JsonPointer.Root, "document");
        Understand(root, JsonPointer.Root, "openapi", "info", "paths", "components");
        if (!root.TryGetProperty("openapi", out var version) || version.ValueKind != JsonValueKind.String
            || !version.GetString()!.StartsWith("3.1.", StringComparison.Ordinal))
        {
            throw Refuse("/openapi", "openapi", "only OpenAPI 3.1.x documents are understood");
        }

        var components = new SortedDictionary<string, SchemaNode>(StringComparer.Ordinal);
        var schemes = new SortedDictionary<string, SecuritySchemeNode>(StringComparer.Ordinal);
        if (root.TryGetProperty("components", out var componentsElement))
        {
            Object(componentsElement, "/components", "components");
            Understand(componentsElement, "/components", "schemas", "securitySchemes");
            if (componentsElement.TryGetProperty("schemas", out var schemas))
            {
                foreach (var schema in Object(schemas, "/components/schemas", "schemas").EnumerateObject())
                {
                    components[schema.Name] = ReadSchema(schema.Value, JsonPointer.Append("/components/schemas", schema.Name));
                }
            }

            if (componentsElement.TryGetProperty("securitySchemes", out var securitySchemes))
            {
                foreach (var scheme in Object(securitySchemes, "/components/securitySchemes", "securitySchemes").EnumerateObject())
                {
                    schemes[scheme.Name] = ReadSecurityScheme(scheme.Value, JsonPointer.Append("/components/securitySchemes", scheme.Name));
                }
            }
        }

        var operations = new SortedDictionary<string, OperationNode>(StringComparer.Ordinal);
        if (root.TryGetProperty("paths", out var paths))
        {
            foreach (var path in Object(paths, "/paths", "paths").EnumerateObject())
            {
                var pathPointer = JsonPointer.Append("/paths", path.Name);
                if (!path.Name.StartsWith('/'))
                {
                    throw Refuse(pathPointer, path.Name, "a path starts with a slash");
                }

                Object(path.Value, pathPointer, "path item");
                Understand(path.Value, pathPointer, Methods);
                foreach (var method in Methods)
                {
                    if (path.Value.TryGetProperty(method, out var element))
                    {
                        var operation = ReadOperation(method.ToUpperInvariant(), path.Name, element, JsonPointer.Append(pathPointer, method));
                        operations[operation.Label] = operation;
                    }
                }
            }
        }

        foreach (var (pointer, name) in _references)
        {
            if (!components.ContainsKey(name))
            {
                throw Refuse(pointer, "$ref", $"{SchemaReferencePrefix}{name} is not defined");
            }
        }

        return new ContractDocument(components, schemes, operations);
    }

    private SecuritySchemeNode ReadSecurityScheme(JsonElement value, string pointer)
    {
        Object(value, pointer, "security scheme");
        Understand(value, pointer, "type", "name", "in", "scheme");
        string? Optional(string name) => value.TryGetProperty(name, out var member) ? Text(member, JsonPointer.Append(pointer, name), name) : null;
        return new SecuritySchemeNode(Optional("type") ?? throw Refuse(pointer, "type", "a security scheme needs its type"), Optional("name"), Optional("in"), Optional("scheme"));
    }

    private OperationNode ReadOperation(string method, string path, JsonElement value, string pointer)
    {
        Object(value, pointer, "operation");
        Understand(value, pointer, "operationId", "parameters", "requestBody", "responses", "security");

        var parameters = new SortedDictionary<string, ParameterNode>(StringComparer.Ordinal);
        if (value.TryGetProperty("parameters", out var parameterList))
        {
            var parametersPointer = JsonPointer.Append(pointer, "parameters");
            if (parameterList.ValueKind != JsonValueKind.Array)
            {
                throw Refuse(parametersPointer, "parameters", "expected an array");
            }

            var index = 0;
            foreach (var item in parameterList.EnumerateArray())
            {
                var parameter = ReadParameter(item, JsonPointer.Append(parametersPointer, index++));
                if (!parameters.TryAdd(parameter.Key, parameter))
                {
                    throw Refuse(parametersPointer, parameter.Label, "declared twice");
                }
            }
        }

        RequestBodyNode? body = null;
        if (value.TryGetProperty("requestBody", out var bodyElement))
        {
            var bodyPointer = JsonPointer.Append(pointer, "requestBody");
            Object(bodyElement, bodyPointer, "requestBody");
            Understand(bodyElement, bodyPointer, "required", "content");
            body = new RequestBodyNode(Flag(bodyElement, "required", bodyPointer), ReadContent(bodyElement, bodyPointer));
        }

        var responses = new SortedDictionary<string, ResponseNode>(StringComparer.Ordinal);
        if (value.TryGetProperty("responses", out var responseMap))
        {
            var responsesPointer = JsonPointer.Append(pointer, "responses");
            foreach (var response in Object(responseMap, responsesPointer, "responses").EnumerateObject())
            {
                var responsePointer = JsonPointer.Append(responsesPointer, response.Name);
                if (!StatusPattern().IsMatch(response.Name))
                {
                    throw Refuse(responsePointer, response.Name, "a status is three digits");
                }

                responses[response.Name] = ReadResponse(response.Value, responsePointer);
            }
        }

        return new OperationNode(
            method,
            path,
            value.TryGetProperty("operationId", out var id) ? Text(id, JsonPointer.Append(pointer, "operationId"), "operationId") : null,
            parameters,
            body,
            responses,
            ReadSecurity(value, pointer));
    }

    private ParameterNode ReadParameter(JsonElement value, string pointer)
    {
        Object(value, pointer, "parameter");
        Understand(value, pointer, "name", "in", "required", "schema");
        var name = value.TryGetProperty("name", out var nameElement) ? Text(nameElement, JsonPointer.Append(pointer, "name"), "name") : throw Refuse(pointer, "name", "a parameter needs its name");
        var place = value.TryGetProperty("in", out var inElement) ? Text(inElement, JsonPointer.Append(pointer, "in"), "in") : throw Refuse(pointer, "in", "a parameter needs its place");
        if (place is not ("path" or "query" or "header" or "cookie"))
        {
            throw Refuse(JsonPointer.Append(pointer, "in"), "in", $"'{place}' is not a place a parameter can be in");
        }

        var schema = value.TryGetProperty("schema", out var schemaElement) ? ReadSchema(schemaElement, JsonPointer.Append(pointer, "schema")) : SchemaNode.Any;
        return new ParameterNode(place, name, Flag(value, "required", pointer), schema);
    }

    private SortedDictionary<string, SchemaNode> ReadContent(JsonElement owner, string pointer)
    {
        var content = new SortedDictionary<string, SchemaNode>(StringComparer.OrdinalIgnoreCase);
        if (!owner.TryGetProperty("content", out var contentElement))
        {
            return content;
        }

        var contentPointer = JsonPointer.Append(pointer, "content");
        foreach (var media in Object(contentElement, contentPointer, "content").EnumerateObject())
        {
            var mediaPointer = JsonPointer.Append(contentPointer, media.Name);
            Object(media.Value, mediaPointer, "media type");
            Understand(media.Value, mediaPointer, "schema");
            if (!content.TryAdd(media.Name, media.Value.TryGetProperty("schema", out var schema) ? ReadSchema(schema, JsonPointer.Append(mediaPointer, "schema")) : SchemaNode.Any))
            {
                throw Refuse(mediaPointer, media.Name, "declared twice, apart from its case");
            }
        }

        return content;
    }

    private ResponseNode ReadResponse(JsonElement value, string pointer)
    {
        Object(value, pointer, "response");
        Understand(value, pointer, "headers", "content");
        var headers = new SortedDictionary<string, HeaderNode>(StringComparer.Ordinal);
        if (value.TryGetProperty("headers", out var headerMap))
        {
            var headersPointer = JsonPointer.Append(pointer, "headers");
            foreach (var header in Object(headerMap, headersPointer, "headers").EnumerateObject())
            {
                var headerPointer = JsonPointer.Append(headersPointer, header.Name);
                Object(header.Value, headerPointer, "header");
                Understand(header.Value, headerPointer, "required", "schema");
                var schema = header.Value.TryGetProperty("schema", out var schemaElement) ? ReadSchema(schemaElement, JsonPointer.Append(headerPointer, "schema")) : SchemaNode.Any;
                if (!headers.TryAdd(header.Name.ToLowerInvariant(), new HeaderNode(header.Name, Flag(header.Value, "required", headerPointer), schema)))
                {
                    throw Refuse(headerPointer, header.Name, "declared twice, apart from its case");
                }
            }
        }

        return new ResponseNode(headers, ReadContent(value, pointer));
    }

    private IReadOnlyList<SecurityAlternative> ReadSecurity(JsonElement operation, string pointer)
    {
        var alternatives = new SortedDictionary<string, SecurityAlternative>(StringComparer.Ordinal);
        if (operation.TryGetProperty("security", out var list))
        {
            var securityPointer = JsonPointer.Append(pointer, "security");
            if (list.ValueKind != JsonValueKind.Array)
            {
                throw Refuse(securityPointer, "security", "expected an array");
            }

            var index = 0;
            foreach (var requirement in list.EnumerateArray())
            {
                var requirementPointer = JsonPointer.Append(securityPointer, index++);
                var schemes = new SortedDictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
                foreach (var scheme in Object(requirement, requirementPointer, "security requirement").EnumerateObject())
                {
                    var schemePointer = JsonPointer.Append(requirementPointer, scheme.Name);
                    if (scheme.Value.ValueKind != JsonValueKind.Array)
                    {
                        throw Refuse(schemePointer, scheme.Name, "expected an array of scopes");
                    }

                    schemes[scheme.Name] = new SortedSet<string>(
                        scheme.Value.EnumerateArray().Select(scope => Text(scope, schemePointer, scheme.Name)),
                        StringComparer.Ordinal);
                }

                var alternative = new SecurityAlternative(schemes);
                alternatives[alternative.Text] = alternative;
            }
        }

        // An operation with no requirement, or an empty list, can be called with nothing: one alternative that asks for nothing.
        if (alternatives.Count == 0)
        {
            var open = new SecurityAlternative(new SortedDictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal));
            alternatives[open.Text] = open;
        }

        return [.. alternatives.Values];
    }

    private SchemaNode ReadSchema(JsonElement value, string pointer)
    {
        Object(value, pointer, "schema");
        Understand(
            value,
            pointer,
            "$ref",
            "type",
            "format",
            "enum",
            "default",
            "properties",
            "required",
            "additionalProperties",
            "items",
            "anyOf",
            "oneOf",
            "minimum",
            "maximum",
            "minLength",
            "maxLength",
            "minItems",
            "maxItems");

        if (value.TryGetProperty("$ref", out var reference))
        {
            return ReadReference(value, reference, pointer);
        }

        var compositions = Compositions.Where(k => value.TryGetProperty(k, out _)).ToList();
        if (compositions.Count > 1)
        {
            throw Refuse(pointer, "oneOf", "anyOf and oneOf together are not understood");
        }

        return compositions.Count == 1 ? ReadUnion(value, compositions[0], pointer) : ReadConstraints(value, pointer);
    }

    private SchemaNode ReadReference(JsonElement value, JsonElement reference, string pointer)
    {
        var target = Text(reference, JsonPointer.Append(pointer, "$ref"), "$ref");
        if (!target.StartsWith(SchemaReferencePrefix, StringComparison.Ordinal))
        {
            throw Refuse(JsonPointer.Append(pointer, "$ref"), "$ref", $"only references to {SchemaReferencePrefix}<name> are understood");
        }

        foreach (var member in value.EnumerateObject())
        {
            if (member.Name is not ("$ref" or "description") && !member.Name.StartsWith("x-", StringComparison.Ordinal))
            {
                throw Refuse(JsonPointer.Append(pointer, member.Name), member.Name, "next to $ref only a description is understood");
            }
        }

        var name = target[SchemaReferencePrefix.Length..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        _references.Add((JsonPointer.Append(pointer, "$ref"), name));
        return new SchemaNode { Ref = name };
    }

    private SchemaNode ReadUnion(JsonElement value, string composition, string pointer)
    {
        foreach (var member in value.EnumerateObject())
        {
            if (member.Name != composition && !member.Name.StartsWith("x-", StringComparison.Ordinal) && !Documentation.Contains(member.Name, StringComparer.Ordinal))
            {
                throw Refuse(JsonPointer.Append(pointer, member.Name), member.Name, $"next to {composition} only documentation is understood");
            }
        }

        var alternativesPointer = JsonPointer.Append(pointer, composition);
        var list = value.GetProperty(composition);
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            throw Refuse(alternativesPointer, composition, "expected a non-empty array");
        }

        var nullable = false;
        var alternatives = new List<SchemaNode>();
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            var alternative = ReadSchema(item, JsonPointer.Append(alternativesPointer, index++));
            if (alternative.NullOnly)
            {
                nullable = true;
            }
            else
            {
                alternatives.Add(alternative);
            }
        }

        return alternatives.Count switch
        {
            0 => new SchemaNode { Types = new SortedSet<string>(StringComparer.Ordinal), Nullable = true },
            1 => alternatives[0] with { Nullable = alternatives[0].Nullable || nullable },
            _ => new SchemaNode { Composition = composition, Alternatives = alternatives, Nullable = nullable },
        };
    }

    private SchemaNode ReadConstraints(JsonElement value, string pointer)
    {
        var types = SchemaNode.AllTypes;
        var nullable = true;
        if (value.TryGetProperty("type", out var type))
        {
            var typePointer = JsonPointer.Append(pointer, "type");
            var names = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Select(t => Text(t, typePointer, "type")).ToList()
                : [Text(type, typePointer, "type")];
            foreach (var name in names.Where(name => !SchemaTypes.Contains(name, StringComparer.Ordinal)))
            {
                throw Refuse(typePointer, "type", $"'{name}' is not a JSON type");
            }

            nullable = names.Contains("null", StringComparer.Ordinal);
            types = new SortedSet<string>(names.Where(name => name != "null"), StringComparer.Ordinal);
        }

        var properties = new SortedDictionary<string, SchemaNode>(StringComparer.Ordinal);
        if (value.TryGetProperty("properties", out var propertyMap))
        {
            var propertiesPointer = JsonPointer.Append(pointer, "properties");
            foreach (var property in Object(propertyMap, propertiesPointer, "properties").EnumerateObject())
            {
                properties[property.Name] = ReadSchema(property.Value, JsonPointer.Append(propertiesPointer, property.Name));
            }
        }

        var required = new SortedSet<string>(StringComparer.Ordinal);
        if (value.TryGetProperty("required", out var requiredList))
        {
            var requiredPointer = JsonPointer.Append(pointer, "required");
            if (requiredList.ValueKind != JsonValueKind.Array)
            {
                throw Refuse(requiredPointer, "required", "expected an array");
            }

            required.UnionWith(requiredList.EnumerateArray().Select(name => Text(name, requiredPointer, "required")));
        }

        var bounds = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var keyword in BoundKeywords.Where(k => value.TryGetProperty(k, out _)))
        {
            if (!value.GetProperty(keyword).TryGetDecimal(out var bound))
            {
                throw Refuse(JsonPointer.Append(pointer, keyword), keyword, "expected a number a decimal can hold");
            }

            bounds[keyword] = bound;
        }

        List<string>? enumeration = null;
        if (value.TryGetProperty("enum", out var enumElement))
        {
            if (enumElement.ValueKind != JsonValueKind.Array)
            {
                throw Refuse(JsonPointer.Append(pointer, "enum"), "enum", "expected an array");
            }

            enumeration = [.. enumElement.EnumerateArray().Select(Canonical).Distinct(StringComparer.Ordinal)];
        }

        return new SchemaNode
        {
            Types = types,
            Nullable = nullable,
            Format = value.TryGetProperty("format", out var format) ? Text(format, JsonPointer.Append(pointer, "format"), "format") : null,
            Enum = enumeration,
            Default = value.TryGetProperty("default", out var defaultValue) ? Canonical(defaultValue) : null,
            Properties = properties,
            Required = required,
            Items = value.TryGetProperty("items", out var items) ? ReadSchema(items, JsonPointer.Append(pointer, "items")) : null,
            AdditionalProperties = value.TryGetProperty("additionalProperties", out var additional) ? ReadAdditionalProperties(additional, pointer) : null,
            Bounds = bounds,
        };
    }

    private SchemaNode ReadAdditionalProperties(JsonElement value, string pointer)
    {
        var additionalPointer = JsonPointer.Append(pointer, "additionalProperties");
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            throw Refuse(additionalPointer, "additionalProperties", "a boolean is not understood: give a schema, or leave it out");
        }

        return ReadSchema(value, additionalPointer);
    }
}
