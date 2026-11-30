using System.Globalization;
using System.Text.Json.Nodes;
using Goldmark.Api.Hosting;
using Goldmark.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Goldmark.Api.Tests;

/// <summary>
/// The committed OpenAPI document (US-50, DEC-048 item 1) is the one the API renders: <c>spec/openapi/v1.json</c>, written
/// by <c>tools/openapi/update-document.sh</c>, which runs this test with <see cref="UpdateVariable"/> set. It describes
/// every endpoint but the catch-alls and the SPA shell (<see cref="ApiDocument.Excluded"/>), and nothing else.
/// </summary>
public sealed class ApiDocumentTests(GoldmarkFactory factory) : IClassFixture<GoldmarkFactory>
{
    /// <summary>Set to <c>1</c>, the test writes the rendered document instead of comparing it.</summary>
    public const string UpdateVariable = "GOLDMARK_UPDATE_OPENAPI";

    private static readonly string[] OperationMethods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    public static string DocumentPath => Path.Combine(SchemaMigrationsTests.RepositoryRoot(), "spec", "openapi", "v1.json");

    [Fact]
    public async Task The_committed_document_is_the_one_the_API_renders()
    {
        var rendered = await RenderAsync(factory);

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DocumentPath)!);
            await File.WriteAllTextAsync(DocumentPath, rendered, TestContext.Current.CancellationToken);
            return;
        }

        var committed = File.Exists(DocumentPath) ? await File.ReadAllTextAsync(DocumentPath, TestContext.Current.CancellationToken) : "";
        Assert.True(committed == rendered, "spec/openapi/v1.json is not the document the API renders: run tools/openapi/update-document.sh and commit it.");
    }

    [Fact]
    public async Task The_document_describes_every_endpoint_but_the_excluded_ones_and_nothing_else()
    {
        var document = JsonNode.Parse(await RenderAsync(factory))!;
        var endpoints = Endpoints();

        Assert.All(ApiDocument.Excluded, name => Assert.Single(endpoints, e => e.DisplayName == name));
        var expected = Described(endpoints)
            .SelectMany(e => Methods(e).Select(method => $"{method} {Template(e.RoutePattern)}"))
            .Order(StringComparer.Ordinal);
        var operations = document["paths"]!.AsObject()
            .SelectMany(path => path.Value!.AsObject()
                .Where(member => OperationMethods.Contains(member.Key))
                .Select(member => $"{member.Key.ToUpperInvariant()} {path.Key}"))
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected, operations);
    }

    [Fact]
    public async Task Each_route_parameter_is_a_required_path_parameter_typed_by_its_constraint()
    {
        var document = JsonNode.Parse(await RenderAsync(factory))!;

        foreach (var endpoint in Described(Endpoints()))
        {
            foreach (var method in Methods(endpoint))
            {
                var operation = document["paths"]![Template(endpoint.RoutePattern)]![method.ToLowerInvariant()]!;
                var declared = (operation["parameters"]?.AsArray() ?? []).Where(p => (string?)p!["in"] == "path").ToList();
                Assert.Equal(endpoint.RoutePattern.Parameters.Select(p => p.Name).Order(StringComparer.Ordinal),
                    declared.Select(p => (string)p!["name"]!).Order(StringComparer.Ordinal));
                foreach (var parameter in endpoint.RoutePattern.Parameters)
                {
                    var found = declared.Single(p => (string?)p!["name"] == parameter.Name)!;
                    var guid = parameter.ParameterPolicies.Any(policy => policy.Content == "guid");
                    Assert.True((bool?)found["required"], $"{method} {endpoint.RoutePattern.RawText}: {parameter.Name} isn't required");
                    Assert.Equal(guid ? """{"type":"string","format":"uuid"}""" : """{"type":"string"}""", found["schema"]!.ToJsonString());
                }
            }
        }
    }

    [Fact]
    public async Task Every_operation_has_a_unique_operation_ID_a_summary_a_tag_and_its_access_in_the_description()
    {
        var document = JsonNode.Parse(await RenderAsync(factory))!;

        var operations = document["paths"]!.AsObject()
            .SelectMany(path => path.Value!.AsObject().Where(member => OperationMethods.Contains(member.Key)).Select(member => member.Value!))
            .ToList();
        Assert.All(operations, operation =>
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)operation["summary"]));
            Assert.Single(operation["tags"]!.AsArray());
            Assert.Contains("Access: ", (string?)operation["description"], StringComparison.Ordinal);
        });
        var ids = operations.Select(o => (string?)o["operationId"]).ToList();
        Assert.DoesNotContain(null, ids);
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>The document as the API renders it: OpenAPI 3.1 JSON, two-space indents, LF line ends, one final newline.</summary>
    internal static async Task<string> RenderAsync<TProgram>(WebApplicationFactory<TProgram> factory)
        where TProgram : class
    {
        var provider = factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(ApiDocument.Name);
        var document = await provider.GetOpenApiDocumentAsync(TestContext.Current.CancellationToken);
        using var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        document.SerializeAsV31(new OpenApiJsonWriter(text));
        return text.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>A route pattern as an OpenAPI path template: <c>/api/v1/users/{id:guid}</c> becomes <c>/api/v1/users/{id}</c>.</summary>
    internal static string Template(RoutePattern pattern) =>
        "/" + string.Join('/', pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter => "{" + parameter.Name + "}",
            _ => throw new InvalidOperationException($"{pattern.RawText}: a route part the document can't name."),
        }))));

    private List<RouteEndpoint> Endpoints() => [.. factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()];

    private static IEnumerable<RouteEndpoint> Described(IEnumerable<RouteEndpoint> endpoints) =>
        endpoints.Where(e => !ApiDocument.Excluded.Contains(e.DisplayName ?? "", StringComparer.Ordinal));

    private static IReadOnlyList<string> Methods(RouteEndpoint endpoint) => endpoint.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods;
}
