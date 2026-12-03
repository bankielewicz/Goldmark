using System.Text;
using System.Text.Json.Nodes;
using Goldmark.Api.TestSupport;
using Goldmark.OpenApi.Contract;
using Goldmark.OpenApi.Schema;

namespace Goldmark.Api.Tests;

/// <summary>
/// A response judged by the OpenAPI document (DEC-048 item 2): the operation, the status, the media type, the body
/// against its schema with no undeclared property, and the required headers; and a document holding a construct that
/// isn't judged is refused when it is read.
/// </summary>
public sealed class OpenApiContractTests
{
    private const string Thing = """{"id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301","name":null}""";

    private const string Document = """
        {
          "openapi": "3.1.1",
          "paths": {
            "/things/{id}": {
              "get": {
                "parameters": [{ "name": "id", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }],
                "responses": {
                  "200": {
                    "description": "The thing.",
                    "headers": {
                      "ETag": { "description": "Its version.", "required": true, "schema": { "type": "string" } },
                      "X-Count": { "required": false, "schema": { "type": "integer", "format": "int64", "minimum": 0 } }
                    },
                    "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Thing" } } }
                  },
                  "404": { "description": "No such thing.", "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/Problem" } } } }
                }
              },
              "head": { "responses": { "200": { "description": "It is there.", "content": { "text/plain": { "schema": { "type": "string", "enum": ["Healthy"] } } } } } },
              "delete": {
                "responses": {
                  "204": { "description": "Deleted." },
                  "400": { "description": "Refused.", "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/Problem" } } } }
                }
              },
              "put": {
                "requestBody": { "required": true, "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Thing" } } } },
                "responses": {
                  "200": { "description": "Changed.", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Thing" } } } },
                  "400": { "description": "Refused.", "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/Problem" } } } }
                }
              }
            },
            "/health": {
              "get": { "responses": { "200": { "description": "Up.", "content": { "text/plain": { "schema": { "type": "string", "enum": ["Healthy"] } } } } } }
            }
          },
          "components": {
            "schemas": {
              "Thing": {
                "type": "object",
                "required": ["id", "name"],
                "properties": { "id": { "type": "string", "format": "uuid" }, "name": { "type": ["null", "string"] } }
              },
              "Problem": { "type": "object", "required": ["status"], "properties": { "status": { "type": "integer", "format": "int32" }, "code": { "type": "string" } } }
            }
          }
        }
        """;

    private const string Get = "#/paths/~1things~1{id}/get/responses";

    public static TheoryData<string, string, int, string?, string, string> Kept => new()
    {
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\"", Thing },
        { "get", "/things/{id}", 200, "application/json; charset=utf-8", "etag=\"1\";X-Count=3", Thing },
        { "GET", "/things/{id}", 200, "Application/JSON", "ETag=\"1\"", Thing },
        { "GET", "/things/{id}", 404, "application/problem+json", "", """{"status":404,"code":"not-found"}""" },
        { "HEAD", "/things/{id}", 200, "text/plain", "", "" },
        { "DELETE", "/things/{id}", 204, null, "", "" },
        { "GET", "/health", 200, "text/plain", "", "Healthy" },
    };

    public static TheoryData<string, string, int, string?, string, string, string> Broken => new()
    {
        { "PATCH", "/things/{id}", 200, "application/json", "", Thing, "PATCH /things/{id}: the document doesn't describe this operation" },
        { "GET", "/things/{other}", 200, "application/json", "", Thing, "GET /things/{other}: the document doesn't describe this operation" },
        { "GET", "/things/{id}", 500, "application/problem+json", "", """{"status":500}""",
            $"GET /things/{{id}} answered 500, which the document doesn't declare for it ({Get})" },
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\"", "",
            $"GET /things/{{id}}, status 200: has no body, where the document declares application/json ({Get}/200/content)" },
        { "DELETE", "/things/{id}", 400, null, "", "",
            "DELETE /things/{id}, status 400: has no body, where the document declares application/problem+json (#/paths/~1things~1{id}/delete/responses/400/content)" },
        { "PUT", "/things/{id}", 400, null, "", "",
            "PUT /things/{id}, status 400: has no body, where the document declares application/problem+json (#/paths/~1things~1{id}/put/responses/400/content)" },
        { "PUT", "/things/{id}", 400, "application/problem+json", "", "",
            "PUT /things/{id}, status 400: has no body, where the document declares application/problem+json (#/paths/~1things~1{id}/put/responses/400/content)" },
        { "DELETE", "/things/{id}", 204, "application/json", "", "{}",
            "DELETE /things/{id}, status 204: has a body (application/json), where the document declares none (#/paths/~1things~1{id}/delete/responses/204)" },
        { "GET", "/things/{id}", 404, "application/json", "", """{"status":404}""",
            $"GET /things/{{id}}, status 404: has the media type application/json, where the document declares application/problem+json ({Get}/404/content)" },
        { "GET", "/things/{id}", 404, null, "", """{"status":404}""",
            $"GET /things/{{id}}, status 404: has the media type (no Content-Type), where the document declares application/problem+json ({Get}/404/content)" },
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\"", """{"id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301"}""",
            "GET /things/{id}, status 200: in the body, the value lacks the required property name (schema #/components/schemas/Thing/required)" },
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\"", """{"id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301","name":null,"added":1}""",
            "GET /things/{id}, status 200: in the body, /added is a property the schema doesn't declare (schema #/components/schemas/Thing)" },
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\"", """{"id":"7","name":null}""",
            "GET /things/{id}, status 200: in the body, /id is \"7\", not a uuid (schema #/components/schemas/Thing/properties/id/format)" },
        { "GET", "/things/{id}", 200, "application/json", "", Thing,
            $"GET /things/{{id}}, status 200: lacks the header ETag, which the document requires ({Get}/200/headers/ETag)" },
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\";X-Count=many", Thing,
            $"GET /things/{{id}}, status 200: the header X-Count is \"many\", not a whole number ({Get}/200/headers/X-Count/schema)" },
        { "GET", "/things/{id}", 200, "application/json", "ETag=\"1\";X-Count=-1", Thing,
            $"GET /things/{{id}}, status 200: in the header X-Count, the value is -1, less than 0 (schema {Get}/200/headers/X-Count/schema/minimum)" },
        { "GET", "/health", 200, "text/plain", "", "Unhealthy",
            "GET /health, status 200: in the body, the value is \"Unhealthy\", not one of [\"Healthy\"] (schema #/paths/~1health/get/responses/200/content/text~1plain/schema/enum)" },
    };

    public static TheoryData<string, string, string> Refused => new()
    {
        { "paths./things/{id}.get.responses.default={\"description\":\"x\"}", nameof(UnsupportedDocumentException),
            $"{Get}/default: a response that isn't one status code (no default, no 2XX)" },
        { "paths./things/{id}.get.responses.2XX={\"description\":\"x\"}", nameof(UnsupportedDocumentException),
            $"{Get}/2XX: a response that isn't one status code (no default, no 2XX)" },
        { "paths./things/{id}.get.responses.200.links={}", nameof(UnsupportedDocumentException), $"{Get}/200/links: a response member that isn't checked" },
        { "paths./things/{id}.get.responses.200.content.application/json.example={}", nameof(UnsupportedDocumentException),
            $"{Get}/200/content/application~1json/example: a media type member that isn't checked" },
        { "paths./things/{id}.get.responses.200.content.Application/XML={\"schema\":{}}", nameof(UnsupportedDocumentException),
            $"{Get}/200/content/Application~1XML: a media type that isn't one lower-case type without parameters" },
        { "paths./things/{id}.get.responses.200.content.text/*={\"schema\":{}}", nameof(UnsupportedDocumentException),
            $"{Get}/200/content/text~1*: a media type that isn't one lower-case type without parameters" },
        { "paths./things/{id}.get.responses.200.content.text/csv={}", nameof(UnsupportedDocumentException), $"{Get}/200/content/text~1csv: a media type without a schema" },
        { "paths./things/{id}.get.responses.200.headers.ETag.style=\"simple\"", nameof(UnsupportedDocumentException),
            $"{Get}/200/headers/ETag/style: a header member that isn't checked" },
        { "paths./things/{id}.get.responses.200.headers.Link={\"required\":true}", nameof(UnsupportedDocumentException), $"{Get}/200/headers/Link: a header without a schema" },
        { "paths./things/{id}.parameters=[]", nameof(UnsupportedDocumentException), "#/paths/~1things~1{id}/parameters: a path item's member that isn't an operation" },
        { "paths./things/{id}.get.parameters=[{\"name\":\"q\",\"in\":\"query\"}]", nameof(UnsupportedDocumentException),
            "#/paths/~1things~1{id}/get/parameters/0: a parameter without a schema" },
        { "paths./health.get={}", nameof(UnsupportedDocumentException), "#/paths/~1health/get: an operation without responses" },
        { "paths=null", nameof(UnsupportedDocumentException), "#: no paths" },
        { "paths./things/{id}.get.responses.200.content.application/json.schema={\"type\":\"object\",\"patternProperties\":{}}", nameof(UnsupportedSchemaException),
            $"{Get}/200/content/application~1json/schema/patternProperties: the keyword patternProperties isn't implemented" },
        { "paths./things/{id}.get.responses.200.headers.ETag.schema={\"format\":\"http-date\"}", nameof(UnsupportedSchemaException),
            $"{Get}/200/headers/ETag/schema/format: the format \"http-date\" isn't checked (checked: date, date-time, decimal, int32, int64, uuid)" },
        { "paths./things/{id}.get.parameters=[{\"name\":\"q\",\"in\":\"query\",\"schema\":{\"pattern\":\"x\"}}]", nameof(UnsupportedSchemaException),
            "#/paths/~1things~1{id}/get/parameters/0/schema/pattern: the keyword pattern isn't implemented" },
        { "paths./things/{id}.put.requestBody.content.application/json.schema={\"allOf\":[{}]}", nameof(UnsupportedSchemaException),
            "#/paths/~1things~1{id}/put/requestBody/content/application~1json/schema/allOf: the keyword allOf isn't implemented" },
        { "components.schemas.Thing.properties.name.const=1", nameof(UnsupportedSchemaException),
            "#/components/schemas/Thing/properties/name/const: the keyword const isn't implemented" },
        { "components.schemas.Thing.properties.name={\"$ref\":\"#/components/schemas/Gone\"}", nameof(UnsupportedSchemaException),
            "#/components/schemas/Thing/properties/name/$ref: a $ref to #/components/schemas/Gone, which the document doesn't hold" },
    };

    [Theory]
    [MemberData(nameof(Kept))]
    public void A_response_that_keeps_the_document_breaks_nothing(string method, string template, int status, string? contentType, string headers, string body) =>
        Assert.Empty(ContractDocument.Load(Document).Check(Response(method, template, status, contentType, headers, body)));

    [Theory]
    [MemberData(nameof(Broken))]
    public void A_response_that_breaks_the_document_is_named_with_its_operation_status_place_and_rule(string method, string template, int status,
        string? contentType, string headers, string body, string violation) =>
        Assert.Equal([violation], ContractDocument.Load(Document).Check(Response(method, template, status, contentType, headers, body)));

    [Fact]
    public void A_body_that_is_not_JSON_under_a_JSON_media_type_breaks_the_document()
    {
        var violation = Assert.Single(ContractDocument.Load(Document).Check(Response("GET", "/things/{id}", 200, "application/json", "ETag=\"1\"", "{\"id\":")));

        Assert.StartsWith("GET /things/{id}, status 200: the application/json body isn't JSON: ", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_fault_of_one_response_is_reported()
    {
        var violations = ContractDocument.Load(Document).Check(Response("GET", "/things/{id}", 200, "application/json", "X-Count=x", """{"id":7,"name":3}"""));

        Assert.Equal(4, violations.Count);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_document_holding_what_is_not_judged_is_refused_when_it_is_read(string change, string exception, string message)
    {
        var document = JsonNode.Parse(Document)!;
        var (path, value) = (change[..change.IndexOf('=', StringComparison.Ordinal)], JsonNode.Parse(change[(change.IndexOf('=', StringComparison.Ordinal) + 1)..]));
        var holder = document;
        var names = Names(path);
        foreach (var name in names[..^1])
        {
            holder = holder[name]!;
        }

        holder[names[^1]] = value;

        var refused = Assert.ThrowsAny<Exception>(() => ContractDocument.Load(document.ToJsonString()));

        Assert.Equal(exception, refused.GetType().Name);
        Assert.Equal(message, refused.Message);
    }

    [Fact]
    public void The_committed_document_holds_only_what_is_judged()
    {
        var document = ContractDocument.Load(File.ReadAllText(ContractValidation.DocumentPath));

        Assert.True(document.Describes("GET", "/api/v1/cis"));
        Assert.True(document.Describes("head", "/health/ready"));
        Assert.False(document.Describes("GET", "/api/{path}"));
    }

    /// <summary>The names of a dotted path whose members may themselves hold a slash or braces, never a dot.</summary>
    private static string[] Names(string path) => path.Split('.');

    private static ContractResponse Response(string method, string template, int status, string? contentType, string headers, string body) =>
        new(method, template, status, contentType,
            headers.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(h => h.Split('=', 2)).ToDictionary(h => h[0], h => h[1], StringComparer.OrdinalIgnoreCase),
            Encoding.UTF8.GetBytes(body));
}
