using Goldmark.OpenApi.Breaking;

namespace Goldmark.Api.Tests.Infrastructure;

/// <summary>
/// Small OpenAPI documents for the breaking-change tests. Everything is written with single quotes, which
/// <see cref="Q"/> turns into JSON's double quotes, so a document reads as one line.
/// </summary>
internal static class BreakingChangeDocuments
{
    /// <summary>The operation the schema tests put their schema in.</summary>
    public const string Route = "/items";

    /// <summary>JSON from <paramref name="quoted"/>, whose single quotes stand for double quotes.</summary>
    public static string Q(string quoted) => quoted.Replace('\'', '"');

    /// <summary>A document with <paramref name="paths"/>, <paramref name="schemas"/> and <paramref name="schemes"/> as JSON objects.</summary>
    public static string Document(string paths, string schemas = "{}", string schemes = "{}") =>
        Q("{'openapi':'3.1.1','info':{'title':'t','version':'v1'},'paths':PATHS,'components':{'schemas':SCHEMAS,'securitySchemes':SCHEMES}}"
            .Replace("PATHS", paths, StringComparison.Ordinal)
            .Replace("SCHEMAS", schemas, StringComparison.Ordinal)
            .Replace("SCHEMES", schemes, StringComparison.Ordinal));

    /// <summary>One operation: only <paramref name="responses"/> is needed; the rest is left out when null. <paramref name="members"/> is more members, as JSON.</summary>
    public static string Operation(string responses, string? parameters = null, string? requestBody = null, string? security = null, string? operationId = null, string? members = null) =>
        "{" + string.Join(
            ',',
            new[]
            {
                operationId is null ? null : $"'operationId':'{operationId}'",
                parameters is null ? null : $"'parameters':{parameters}",
                requestBody is null ? null : $"'requestBody':{requestBody}",
                $"'responses':{responses}",
                security is null ? null : $"'security':{security}",
                members,
            }.Where(part => part is not null)) + "}";

    /// <summary>A paths object holding one operation.</summary>
    public static string Paths(string path, string method, string operation) => "{'" + path + "':{'" + method + "':" + operation + "}}";

    /// <summary>The responses object of a 200 whose JSON body has <paramref name="schema"/>.</summary>
    public static string Ok(string schema) => "{'200':{'description':'ok','content':{'application/json':{'schema':" + schema + "}}}}";

    /// <summary>A request body of <paramref name="schema"/> as JSON.</summary>
    public static string Body(string schema, bool required = true) =>
        "{'required':" + (required ? "true" : "false") + ",'content':{'application/json':{'schema':" + schema + "}}}";

    /// <summary>A document whose GET operation answers 200 with <paramref name="schema"/>.</summary>
    public static string WithResponse(string schema, string schemas = "{}") => Document(Paths(Route, "get", Operation(Ok(schema))), schemas);

    /// <summary>A document whose POST operation takes <paramref name="schema"/> as its JSON body.</summary>
    public static string WithBody(string schema, string schemas = "{}") =>
        Document(Paths(Route, "post", Operation(Ok("{'type':'string'}"), requestBody: Body(schema))), schemas);

    /// <summary>A document whose GET operation has the query parameter <c>limit</c> of <paramref name="schema"/>.</summary>
    public static string WithParameter(string schema) =>
        Document(Paths(Route, "get", Operation(Ok("{'type':'string'}"), parameters: "[{'name':'limit','in':'query','schema':" + schema + "}]")));

    /// <summary>The IDs of the breaking changes from <paramref name="before"/> to <paramref name="after"/>, in the order the check prints them.</summary>
    public static string[] Ids(string before, string after) =>
        [.. BreakingChangeFinder.Find(DocumentReader.Read(before, "before"), DocumentReader.Read(after, "after")).Select(change => change.Id)];

    /// <summary>The same IDs with <paramref name="where"/> as their anchor: <c>rule path</c> becomes <c>rule anchor path</c>.</summary>
    public static string[] At(string where, params string[] ruleAndPath) =>
        [.. ruleAndPath.Select(id => id.Insert(id.IndexOf(' ', StringComparison.Ordinal), " " + where))];

    /// <summary>The 200 answer's anchor in the schema tests' documents.</summary>
    public const string ResponseAnchor = "GET /items 200 application/json";

    /// <summary>The request body's anchor in the schema tests' documents.</summary>
    public const string RequestAnchor = "POST /items request application/json";
}
