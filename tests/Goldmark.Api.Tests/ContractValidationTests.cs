using System.Net;
using System.Text;
using Goldmark.Api.Auth;
using Goldmark.Api.Security;
using Goldmark.Api.Tests.Infrastructure;
using Goldmark.Api.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Goldmark.Api.Tests;

/// <summary>
/// The check of every test response against the committed OpenAPI document (<see cref="ContractValidation"/>, DEC-048
/// item 2): a response that breaks the document fails the request that got it, an endpoint the document doesn't
/// describe is such a response unless a test marks it <see cref="OutsideTheContract"/>, and what no described endpoint
/// answers isn't judged.
/// </summary>
public sealed class ContractValidationTests(UndescribedEndpointsFactory factory) : IClassFixture<UndescribedEndpointsFactory>
{
    [Fact]
    public async Task An_endpoint_the_document_does_not_describe_fails_the_request_that_reaches_it()
    {
        using var client = factory.CreateClient();

        var broken = await Assert.ThrowsAsync<ContractViolationException>(() =>
            client.GetAsync(new Uri("/api/v1/test/undescribed", UriKind.Relative), TestContext.Current.CancellationToken));

        Assert.Contains("GET /api/v1/test/undescribed/{id}: the document doesn't describe this operation", broken.Message, StringComparison.Ordinal);
        Assert.Contains("tools/openapi/update-document.sh", broken.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_500_is_judged_as_the_response_of_the_endpoint_that_failed()
    {
        using var client = factory.CreateClient();

        var broken = await Assert.ThrowsAsync<ContractViolationException>(() =>
            client.GetAsync(new Uri("/api/v1/test/undescribed/throws", UriKind.Relative), TestContext.Current.CancellationToken));

        Assert.Contains("GET /api/v1/test/undescribed/throws: the document doesn't describe this operation", broken.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/api/v1/test/outside", HttpStatusCode.OK)] // a test's own endpoint, marked
    [InlineData("GET", "/api/v1/no-such-endpoint", HttpStatusCode.NotFound)] // the API's catch-all
    [InlineData("GET", "/health/no-such-probe", HttpStatusCode.NotFound)] // the health catch-all
    [InlineData("DELETE", "/health/live", HttpStatusCode.MethodNotAllowed)] // routing's own answer
    [InlineData("GET", "/favicon.svg", HttpStatusCode.OK)] // a static file
    [InlineData("GET", "/search", HttpStatusCode.OK)] // the SPA shell
    public async Task What_no_described_endpoint_answers_is_not_judged(string method, string path, HttpStatusCode status)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(status, response.StatusCode);
    }

    [Fact]
    public async Task A_response_is_sent_on_whole_with_the_headers_the_pipeline_adds_as_it_starts()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/api/v1/auth/antiforgery", UriKind.Relative), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("{\"token\":\"", body, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith(AuthSchemes.AntiforgeryCookie + "=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(200, "text/plain", "Healthy", null)]
    [InlineData(200, "text/plain", "Sick", "GET /health/live, status 200: in the body, the value is \"Sick\", not one of [\"Healthy\"]")]
    [InlineData(200, "application/json", "\"Healthy\"", "GET /health/live, status 200: has the media type application/json, where the document declares text/plain")]
    [InlineData(503, "text/plain", "Unhealthy", "GET /health/live answered 503, which the document doesn't declare for it")]
    public void A_described_endpoints_response_is_judged_by_its_route_status_media_type_and_body(int status, string contentType, string body, string? violation)
    {
        var live = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.Single(e => e.DisplayName == "Health: live");
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;

        var violations = ContractValidation.Judge(context, live, Encoding.UTF8.GetBytes(body));

        if (violation is null)
        {
            Assert.Empty(violations);
        }
        else
        {
            Assert.StartsWith(violation, Assert.Single(violations), StringComparison.Ordinal);
        }
    }
}

/// <summary>Goldmark with endpoints of the test's own under <c>/api/v1/test</c>: two the document doesn't describe, one marked as outside it.</summary>
public sealed class UndescribedEndpointsFactory : GoldmarkFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new TestEndpoints(routes =>
        {
            var test = routes.MapGroup("/api/v1/test");
            test.MapGet("/undescribed/{id:int?}", () => Results.Ok()).AllowAnonymousByDesign("A test endpoint");
            test.MapGet("/undescribed/throws", IResult () => throw new InvalidOperationException("A test endpoint's failure"))
                .AllowAnonymousByDesign("A test endpoint");
            test.MapGet("/outside", () => Results.Ok()).AllowAnonymousByDesign("A test endpoint").WithMetadata(new OutsideTheContract());
        })));
    }
}
