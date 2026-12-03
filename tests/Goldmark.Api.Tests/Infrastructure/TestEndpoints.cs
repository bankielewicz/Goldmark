using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;

namespace Goldmark.Api.Tests.Infrastructure;

/// <summary>
/// Maps a test's own endpoints in a test host, behind the whole Goldmark pipeline: register it as an
/// <see cref="IStartupFilter"/>. A test endpoint is no part of the API, so mark it
/// <see cref="Goldmark.Api.TestSupport.OutsideTheContract"/> unless the test is about the contract check itself.
/// </summary>
internal sealed class TestEndpoints(Action<IEndpointRouteBuilder> map) : IStartupFilter
{
    // The key under which UseRouting leaves the application's route builder (ASP.NET Core's EndpointRoutingApplicationBuilderExtensions).
    private const string RouteBuilderKey = "__EndpointRouteBuilder";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        next(app);
        var routes = app.Properties.TryGetValue(RouteBuilderKey, out var value) && value is IEndpointRouteBuilder found
            ? found
            : throw new InvalidOperationException("The application's route builder isn't where this test looks for it.");
        map(routes);

        // UseEndpoints publishes the route builder's endpoints to the global list that ApiExplorer, and so the OpenAPI
        // document, reads. The application's own call came before these endpoints existed.
        app.UseEndpoints(_ => { });
    };
}
