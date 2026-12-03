using Goldmark.Api.Hosting;
using Goldmark.OpenApi.Contract;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Goldmark.Api.TestSupport;

/// <summary>Marks an endpoint that only a test maps: no client can call it, so the OpenAPI document doesn't describe it.</summary>
internal sealed class OutsideTheContract;

/// <summary>A response broke <c>spec/openapi/v1.json</c>; the request that got it fails with this.</summary>
internal sealed class ContractViolationException(string message) : Exception(message);

/// <summary>
/// Checks every response of a test host against the committed OpenAPI document (US-50, DEC-048 item 2), so the document
/// can't promise what the API doesn't do. Compiled into both test projects. The check sits outside the whole pipeline:
/// it holds the response back, judges it by the endpoint that routing chose (<see cref="ContractDocument.Check"/>), and
/// throws instead of sending it when it breaks the document, which fails the test's request through <c>TestServer</c>.
/// Judged: every routed endpoint but the catch-alls and the SPA shell (<see cref="ApiDocument.Excluded"/>) and the
/// endpoints a test marks <see cref="OutsideTheContract"/>. Not judged: what no endpoint answered (static files,
/// routing's own 405).
/// </summary>
internal static class ContractValidation
{
    private static readonly Lazy<ContractDocument> Document = new(() => ContractDocument.Load(File.ReadAllText(DocumentPath)));

    /// <summary>The committed document, <c>spec/openapi/v1.json</c>.</summary>
    public static string DocumentPath => Path.Combine(RepositoryRoot(), "spec", "openapi", "v1.json");

    /// <summary>Adds the check as the outermost middleware of the host.</summary>
    public static IServiceCollection AddContractValidation(this IServiceCollection services)
    {
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, Outermost>());
        return services;
    }

    /// <summary>A route pattern as an OpenAPI path template: <c>/api/v1/users/{id:guid}</c> becomes <c>/api/v1/users/{id}</c>.</summary>
    public static string Template(RoutePattern pattern) =>
        "/" + string.Join('/', pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter => "{" + parameter.Name + "}",
            _ => throw new InvalidOperationException($"{pattern.RawText}: a route part the document can't name."),
        }))));

    /// <summary>What this response breaks in the document; nothing when it keeps it or isn't judged.</summary>
    public static IReadOnlyList<string> Judge(HttpContext context, Endpoint? endpoint, ReadOnlyMemory<byte> body)
    {
        if (endpoint is not RouteEndpoint route
            || route.Metadata.GetMetadata<OutsideTheContract>() is not null
            || ApiDocument.Excluded.Contains(route.DisplayName ?? "", StringComparer.Ordinal))
        {
            return [];
        }

        var headers = context.Response.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        return Document.Value.Check(new ContractResponse(context.Request.Method, Template(route.RoutePattern), context.Response.StatusCode,
            context.Response.ContentType, headers, body));
    }

    private static async Task CheckAsync(HttpContext context, RequestDelegate next)
    {
        var endpoint = new FirstEndpoint();
        context.Features.Set<IEndpointFeature>(endpoint);
        var response = context.Features.GetRequiredFeature<IHttpResponseFeature>();
        var held = new HeldResponse(response);
        context.Features.Set<IHttpResponseFeature>(held);
        var body = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
            await held.StartAsync();
        }
        finally
        {
            context.Response.Body = body;
            context.Features.Set(response);
        }

        var violations = Judge(context, endpoint.First, buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        if (violations.Count > 0)
        {
            throw new ContractViolationException("The response breaks spec/openapi/v1.json (fix the API, or describe it and run tools/openapi/update-document.sh):"
                + Environment.NewLine + string.Join(Environment.NewLine, violations));
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(body, context.RequestAborted);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Goldmark.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (Goldmark.slnx) not found above the test output directory.");
    }

    private sealed class Outermost : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(CheckAsync);
            next(app);
        };
    }

    /// <summary>
    /// Remembers the endpoint routing chose: the exception handler clears the endpoint before it writes a 500, which is
    /// judged as that endpoint's response all the same.
    /// </summary>
    private sealed class FirstEndpoint : IEndpointFeature
    {
        private Endpoint? _endpoint;

        public Endpoint? First { get; private set; }

        public Endpoint? Endpoint
        {
            get => _endpoint;
            set
            {
                _endpoint = value;
                First ??= value;
            }
        }
    }

    /// <summary>
    /// The server's response with its start in this check's hands: the headers that the pipeline adds as the response
    /// starts (no-store, the deprecation headers) must be there when the response is judged, before any of it is sent.
    /// </summary>
    private sealed class HeldResponse(IHttpResponseFeature inner) : IHttpResponseFeature
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> _starting = new();

        public int StatusCode
        {
            get => inner.StatusCode;
            set => inner.StatusCode = value;
        }

        public string? ReasonPhrase
        {
            get => inner.ReasonPhrase;
            set => inner.ReasonPhrase = value;
        }

        public IHeaderDictionary Headers
        {
            get => inner.Headers;
            set => inner.Headers = value;
        }

        /// <summary>Unused: the body goes through the body feature, which this check points at its buffer.</summary>
        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted => inner.HasStarted;

        public void OnStarting(Func<object, Task> callback, object state) => _starting.Push((callback, state));

        public void OnCompleted(Func<object, Task> callback, object state) => inner.OnCompleted(callback, state);

        /// <summary>Runs what waits for the response to start, last registered first, as a server does.</summary>
        public async Task StartAsync()
        {
            while (_starting.TryPop(out var waiting))
            {
                await waiting.Callback(waiting.State);
            }
        }
    }
}
