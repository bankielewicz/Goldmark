using System.Globalization;
using System.Text;
using System.Text.Json;
using Goldmark.OpenApi.Schema;

namespace Goldmark.OpenApi.Contract;

/// <summary>A response as a client got it, with the route that answered: what <see cref="ContractDocument.Check"/> judges.</summary>
/// <param name="Method">The request's method.</param>
/// <param name="PathTemplate">The route's template as the document writes it (<c>/api/v1/cis/{id}</c>).</param>
/// <param name="Status">The status code.</param>
/// <param name="ContentType">The <c>Content-Type</c> header, parameters and all; null when there is none.</param>
/// <param name="Headers">The response's headers, by name whatever its case.</param>
/// <param name="Body">The body's bytes.</param>
internal sealed record ContractResponse(string Method, string PathTemplate, int Status, string? ContentType,
    IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Body);

/// <summary>The document holds something <see cref="ContractDocument"/> can't judge a response by, so it refuses the document.</summary>
internal sealed class UnsupportedDocumentException(string pointer, string what) : Exception($"{pointer}: {what}");

/// <summary>
/// The OpenAPI document as the contract of the responses (US-50, DEC-048 item 2): for a response and the route that
/// answered it, the operation must be described, the status declared, the body's media type declared for that status,
/// a JSON body valid against its schema with no property the schema doesn't declare, and every required header there.
/// Requests aren't judged: tests send bad ones on purpose.
/// </summary>
internal sealed class ContractDocument
{
    private static readonly string[] Methods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

    private readonly SchemaValidator _schemas;
    private readonly Dictionary<(string Method, string Path), (JsonElement Operation, string Pointer)> _operations = [];

    private ContractDocument(JsonElement document)
    {
        _schemas = new SchemaValidator(document);
        foreach (var (pointer, schema) in _schemas.ComponentSchemas)
        {
            _schemas.Vet(schema, pointer);
        }

        if (!document.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object)
        {
            throw new UnsupportedDocumentException("#", "no paths");
        }

        foreach (var path in paths.EnumerateObject())
        {
            var pathPointer = JsonPointer.Append("#/paths", path.Name);
            foreach (var member in path.Value.EnumerateObject())
            {
                var pointer = JsonPointer.Append(pathPointer, member.Name);
                if (!Methods.Contains(member.Name, StringComparer.Ordinal))
                {
                    throw new UnsupportedDocumentException(pointer, "a path item's member that isn't an operation");
                }

                VetOperation(member.Value, pointer);
                _operations[(member.Name.ToUpperInvariant(), path.Name)] = (member.Value, pointer);
            }
        }
    }

    /// <summary>Reads the document and refuses it when it holds a schema keyword, a format or a response construct that isn't checked.</summary>
    /// <exception cref="UnsupportedSchemaException">A schema's keyword, format or reference.</exception>
    /// <exception cref="UnsupportedDocumentException">A response, header or parameter construct.</exception>
    public static ContractDocument Load(string json)
    {
        using var parsed = JsonDocument.Parse(json);
        return new ContractDocument(parsed.RootElement.Clone());
    }

    /// <summary>Whether the document describes this operation.</summary>
    public bool Describes(string method, string pathTemplate) => _operations.ContainsKey((method.ToUpperInvariant(), pathTemplate));

    /// <summary>What <paramref name="response"/> breaks in the document, each as a sentence naming the operation and status; nothing when it keeps it.</summary>
    public IReadOnlyList<string> Check(ContractResponse response)
    {
        var name = $"{response.Method.ToUpperInvariant()} {response.PathTemplate}";
        if (!_operations.TryGetValue((response.Method.ToUpperInvariant(), response.PathTemplate), out var found))
        {
            return [$"{name}: the document doesn't describe this operation"];
        }

        var (operation, operationPointer) = found;
        var status = response.Status.ToString(CultureInfo.InvariantCulture);
        if (!operation.GetProperty("responses").TryGetProperty(status, out var declared))
        {
            return [$"{name} answered {status}, which the document doesn't declare for it ({operationPointer}/responses)"];
        }

        var pointer = $"{operationPointer}/responses/{status}";
        var violations = new List<string>();
        CheckBody(response, declared, pointer, violations);
        CheckHeaders(response, declared, pointer, violations);
        return [.. violations.Select(violation => $"{name}, status {status}: {violation}")];
    }

    private void CheckBody(ContractResponse response, JsonElement declared, string pointer, List<string> violations)
    {
        var content = declared.TryGetProperty("content", out var media) ? media : default;
        var mediaType = response.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (response.Body.IsEmpty)
        {
            // A HEAD has no body, whatever its GET would send.
            if (content.ValueKind == JsonValueKind.Object && !response.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"has no body, where the document declares {string.Join(" or ", content.EnumerateObject().Select(m => m.Name))} ({pointer}/content)");
            }

            return;
        }

        if (content.ValueKind != JsonValueKind.Object)
        {
            violations.Add($"has a body ({mediaType ?? "no Content-Type"}), where the document declares none ({pointer})");
            return;
        }

        if (mediaType is null || !content.TryGetProperty(mediaType, out var described))
        {
            violations.Add($"has the media type {mediaType ?? "(no Content-Type)"}, where the document declares {string.Join(" or ", content.EnumerateObject().Select(m => m.Name))} ({pointer}/content)");
            return;
        }

        var schemaPointer = JsonPointer.Append($"{pointer}/content", mediaType) + "/schema";
        JsonElement instance;
        if (mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))
        {
            try
            {
                using var parsed = JsonDocument.Parse(response.Body);
                instance = parsed.RootElement.Clone();
            }
            catch (JsonException e)
            {
                violations.Add($"the {mediaType} body isn't JSON: {e.Message}");
                return;
            }
        }
        else
        {
            // Text of another kind (text/plain, text/csv, an SVG image) is judged as the string it is.
            instance = JsonSerializer.SerializeToElement(Encoding.UTF8.GetString(response.Body.Span));
        }

        violations.AddRange(_schemas.Validate(instance, described.GetProperty("schema"), schemaPointer, closed: true).Select(v => $"in the body, {v}"));
    }

    private void CheckHeaders(ContractResponse response, JsonElement declared, string pointer, List<string> violations)
    {
        if (!declared.TryGetProperty("headers", out var headers))
        {
            return;
        }

        foreach (var header in headers.EnumerateObject())
        {
            var headerPointer = JsonPointer.Append($"{pointer}/headers", header.Name);
            if (!response.Headers.TryGetValue(header.Name, out var text) || text.Length == 0)
            {
                if (header.Value.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True)
                {
                    violations.Add($"lacks the header {header.Name}, which the document requires ({headerPointer})");
                }

                continue;
            }

            var schema = header.Value.GetProperty("schema");
            var whole = schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "integer";
            if (whole && !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            {
                violations.Add($"the header {header.Name} is \"{text}\", not a whole number ({headerPointer}/schema)");
                continue;
            }

            var instance = whole ? JsonSerializer.SerializeToElement(long.Parse(text, CultureInfo.InvariantCulture)) : JsonSerializer.SerializeToElement(text);
            violations.AddRange(_schemas.Validate(instance, schema, headerPointer + "/schema", closed: true).Select(v => $"in the header {header.Name}, {v}"));
        }
    }

    /// <summary>Refuses an operation whose responses, headers or schemas hold what <see cref="Check"/> doesn't judge.</summary>
    private void VetOperation(JsonElement operation, string pointer)
    {
        if (operation.TryGetProperty("parameters", out var parameters))
        {
            var index = 0;
            foreach (var parameter in parameters.EnumerateArray())
            {
                var at = JsonPointer.Append($"{pointer}/parameters", index++);
                if (!parameter.TryGetProperty("schema", out var schema))
                {
                    throw new UnsupportedDocumentException(at, "a parameter without a schema");
                }

                _schemas.Vet(schema, at + "/schema");
            }
        }

        if (operation.TryGetProperty("requestBody", out var body))
        {
            VetContent(body, $"{pointer}/requestBody");
        }

        if (!operation.TryGetProperty("responses", out var responses) || responses.ValueKind != JsonValueKind.Object)
        {
            throw new UnsupportedDocumentException(pointer, "an operation without responses");
        }

        foreach (var response in responses.EnumerateObject())
        {
            var at = JsonPointer.Append($"{pointer}/responses", response.Name);
            if (response.Name.Length != 3 || !response.Name.All(char.IsAsciiDigit))
            {
                throw new UnsupportedDocumentException(at, "a response that isn't one status code (no default, no 2XX)");
            }

            foreach (var member in response.Value.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "description":
                        break;
                    case "content":
                        VetContent(response.Value, at);
                        break;
                    case "headers":
                        VetHeaders(member.Value, at + "/headers");
                        break;
                    default:
                        throw new UnsupportedDocumentException(JsonPointer.Append(at, member.Name), "a response member that isn't checked");
                }
            }
        }
    }

    private void VetContent(JsonElement holder, string pointer)
    {
        if (!holder.TryGetProperty("content", out var content))
        {
            return;
        }

        foreach (var media in content.EnumerateObject())
        {
            var at = JsonPointer.Append($"{pointer}/content", media.Name);
            if (media.Name.Any(char.IsAsciiLetterUpper) || media.Name.Contains(';', StringComparison.Ordinal) || media.Name.Contains('*', StringComparison.Ordinal))
            {
                throw new UnsupportedDocumentException(at, "a media type that isn't one lower-case type without parameters");
            }

            foreach (var member in media.Value.EnumerateObject())
            {
                if (member.Name != "schema")
                {
                    throw new UnsupportedDocumentException(JsonPointer.Append(at, member.Name), "a media type member that isn't checked");
                }
            }

            if (!media.Value.TryGetProperty("schema", out var schema))
            {
                throw new UnsupportedDocumentException(at, "a media type without a schema");
            }

            _schemas.Vet(schema, at + "/schema");
        }
    }

    private void VetHeaders(JsonElement headers, string pointer)
    {
        foreach (var header in headers.EnumerateObject())
        {
            var at = JsonPointer.Append(pointer, header.Name);
            foreach (var member in header.Value.EnumerateObject())
            {
                if (member.Name is not ("description" or "required" or "schema"))
                {
                    throw new UnsupportedDocumentException(JsonPointer.Append(at, member.Name), "a header member that isn't checked");
                }
            }

            if (!header.Value.TryGetProperty("schema", out var schema))
            {
                throw new UnsupportedDocumentException(at, "a header without a schema");
            }

            _schemas.Vet(schema, at + "/schema");
        }
    }
}
