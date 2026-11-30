using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Goldmark.Api.Auth;
using Goldmark.Api.Security;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Goldmark.Api.Hosting;

/// <summary>
/// The OpenAPI 3.1 document of the API (US-50, DEC-048 items 1 and 6): every <c>/api/v1</c> operation and the two health
/// probes. It is never served: a test renders it from the in-process host and compares it with the committed
/// <c>spec/openapi/v1.json</c>, which <c>tools/openapi/update-document.sh</c> rewrites. What a handler's signature doesn't
/// show (statuses, headers, query parameters) is declared beside each endpoint (<see cref="ApiContract"/>); what every
/// endpoint shares (security, 401/403, the anti-forgery 400, 429, 500, deprecation) comes from its metadata here.
/// </summary>
internal static class ApiDocument
{
    public const string Name = "v1";

    /// <summary>The Problem Details component every error response refers to.</summary>
    public const string ProblemSchema = "ProblemDetails";

    public const string ProblemJson = "application/problem+json";

    /// <summary>Endpoints left out by design (display names): unknown paths answer 404, and the SPA shell is no API.</summary>
    public static readonly IReadOnlyList<string> Excluded = ["Health: not found", "API: not found", "SPA: shell"];

    /// <summary>The health probes, which <c>MapHealthChecks</c> hides from ApiExplorer (display name, path, operation ID stem).</summary>
    public static readonly IReadOnlyList<(string DisplayName, string Path, string OperationId, bool CanBeUnhealthy)> HealthProbes =
    [
        ("Health: live", "/health/live", "Liveness", false),
        ("Health: ready", "/health/ready", "Readiness", true),
    ];

    private static readonly string[] StateChanging = [HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete];

    public static IServiceCollection AddGoldmarkApiDocument(this IServiceCollection services) =>
        services.AddOpenApi(Name, options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.ShouldInclude = description => !Excluded.Contains(description.ActionDescriptor.DisplayName ?? "", StringComparer.Ordinal);
            options.CreateSchemaReferenceId = SchemaName;
            options.AddSchemaTransformer(TransformSchemaAsync);
            options.AddOperationTransformer(TransformOperationAsync);
            options.AddDocumentTransformer(TransformDocumentAsync);
        });

    /// <summary>
    /// A component's name: the type's, after the area of the endpoints class it is declared in. Raw JSON stays inline, so
    /// each property holding it can say what it holds (<see cref="ApiSchemaAttribute"/>).
    /// </summary>
    private static string? SchemaName(JsonTypeInfo type)
    {
        var raw = Nullable.GetUnderlyingType(type.Type) ?? type.Type;
        if (raw == typeof(JsonElement) || typeof(JsonNode).IsAssignableFrom(raw) || OpenApiOptions.CreateDefaultSchemaReferenceId(type) is not { } name)
        {
            return null;
        }

        var area = type.Type.DeclaringType?.Name.Replace("Endpoints", "", StringComparison.Ordinal);
        return area is { Length: > 0 } && !name.StartsWith(area, StringComparison.Ordinal) ? area + name : name;
    }

    private static Task TransformSchemaAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        // A summary wraps where its source line does, which must not show in the document (nor differ between checkouts).
        schema.Description = schema.Description?.ReplaceLineEndings(" ");

        var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
        if (type == typeof(int) || type == typeof(long) || type == typeof(short))
        {
            // ASP.NET Core also reads a number from a string; Goldmark writes, and documents, JSON integers.
            schema.Type &= ~JsonSchemaType.String;
            schema.Pattern = null;
        }

        if (type == typeof(DateTime))
        {
            // UtcDateTimeConverter writes it, which hides its type from the generator: a string, in UTC with `Z`.
            schema.Type = type == context.JsonTypeInfo.Type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
            schema.Format = "date-time";
        }

        var attributes = context.JsonPropertyInfo?.AttributeProvider;
        if (attributes?.GetCustomAttributes(typeof(AllowedValuesAttribute), inherit: false) is [AllowedValuesAttribute allowed, ..])
        {
            var target = schema.Type?.HasFlag(JsonSchemaType.Array) == true && schema.Items is OpenApiSchema items ? items : schema;
            target.Enum = [.. allowed.Values.Select(v => (JsonNode)JsonValue.Create(v as string)!)];
        }

        if (attributes?.GetCustomAttributes(typeof(ApiFormatAttribute), inherit: false) is [ApiFormatAttribute format, ..])
        {
            schema.Format = format.Format;
        }

        if (attributes?.GetCustomAttributes(typeof(ApiSchemaAttribute), inherit: false) is [ApiSchemaAttribute described, ..])
        {
            described.Describe(schema, context.Document!);
        }

        if (context.JsonTypeInfo.Kind == JsonTypeInfoKind.Object && schema.Properties is { } properties)
        {
            foreach (var property in context.JsonTypeInfo.Properties.Where(OmittedWhenNull))
            {
                // Absent rather than null, so never required and, when present, never null.
                schema.Required?.Remove(property.Name);
                if (properties.TryGetValue(property.Name, out var value))
                {
                    properties[property.Name] = WithoutNull(value);
                }
            }
        }

        return Task.CompletedTask;
    }

    private static bool OmittedWhenNull(JsonPropertyInfo property) =>
        property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: false) is [JsonIgnoreAttribute { Condition: JsonIgnoreCondition.WhenWritingNull }, ..];

    /// <summary>The schema without its <c>null</c> alternative.</summary>
    private static IOpenApiSchema WithoutNull(IOpenApiSchema schema)
    {
        if (schema is not OpenApiSchema inline)
        {
            return schema;
        }

        if (inline.OneOf is { Count: 2 } alternatives && alternatives.Count(IsNullSchema) == 1)
        {
            return alternatives.Single(a => !IsNullSchema(a));
        }

        if (inline.Type is { } type && type.HasFlag(JsonSchemaType.Null) && type != JsonSchemaType.Null)
        {
            inline.Type = type & ~JsonSchemaType.Null;
            inline.Enum = inline.Enum?.Where(value => value is not null).ToList();
        }

        return inline;
    }

    private static bool IsNullSchema(IOpenApiSchema schema) => schema is OpenApiSchema { Type: JsonSchemaType.Null };

    private static Task TransformOperationAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        var description = context.Description;
        var metadata = description.ActionDescriptor.EndpointMetadata;
        var displayName = description.ActionDescriptor.DisplayName ?? "";
        var access = metadata.OfType<EndpointAccess>().Single();
        var method = description.HttpMethod ?? "";
        var document = context.Document!;

        operation.Summary = displayName;
        operation.Tags = new HashSet<OpenApiTagReference> { new(Area(displayName), document) };
        operation.Description = Describe(metadata, access);
        operation.Security = Security(access, StateChanging.Contains(method, StringComparer.OrdinalIgnoreCase), document);
        if (metadata.OfType<ApiRequestBody>().SingleOrDefault() is { } body)
        {
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { [body.ContentType] = new() { Schema = new OpenApiSchemaReference(body.Component, document) } },
            };
        }

        foreach (var alternative in metadata.OfType<ApiAlternativeBody>())
        {
            var media = operation.Responses?.GetValueOrDefault(alternative.Status.ToString(CultureInfo.InvariantCulture))?.Content?.Values.Single()
                ?? throw new InvalidOperationException($"{displayName}: an alternative body for status {alternative.Status}, which has no body.");
            var json = context.ApplicationServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
            var component = SchemaName(json.GetTypeInfo(alternative.Type))
                ?? throw new InvalidOperationException($"{displayName}: the alternative body {alternative.Type.Name} is no component.");
            media.Schema = new OpenApiSchema { OneOf = [media.Schema!, new OpenApiSchemaReference(component, document)] };
        }

        foreach (var query in metadata.OfType<ApiQueryParameter>())
        {
            (operation.Parameters ??= []).Add(new OpenApiParameter
            {
                Name = query.Name,
                In = ParameterLocation.Query,
                Description = query.Description,
                Required = query.Required,
                Schema = query.Schema(),
            });
        }

        var responses = operation.Responses ??= [];
        if (metadata.OfType<ApiIfMatch>().SingleOrDefault() is { } ifMatch)
        {
            (operation.Parameters ??= []).Add(new OpenApiParameter
            {
                Name = "If-Match",
                In = ParameterLocation.Header,
                Description = ifMatch.Description,
                Required = true,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
            AddProblem(responses, StatusCodes.Status412PreconditionFailed, document);
            AddProblem(responses, StatusCodes.Status428PreconditionRequired, document);
        }

        foreach (var status in metadata.OfType<ApiProblemStatuses>().SelectMany(p => p.Statuses))
        {
            AddProblem(responses, status, document);
        }

        if (access.Policy != AccessPolicy.Anonymous)
        {
            AddProblem(responses, StatusCodes.Status401Unauthorized, document);
            AddProblem(responses, StatusCodes.Status403Forbidden, document);
        }

        if (StateChanging.Contains(method, StringComparer.OrdinalIgnoreCase) || operation.RequestBody is not null)
        {
            AddProblem(responses, StatusCodes.Status400BadRequest, document);
        }

        AddProblem(responses, StatusCodes.Status429TooManyRequests, document);
        AddProblem(responses, StatusCodes.Status500InternalServerError, document);
        foreach (var header in metadata.OfType<ApiResponseHeader>())
        {
            AddHeader(responses, header.Status.ToString(CultureInfo.InvariantCulture), header);
        }

        if (metadata.OfType<EndpointDeprecation>().SingleOrDefault() is { } deprecation)
        {
            operation.Deprecated = true;
            foreach (var (status, _) in responses)
            {
                AddDeprecationHeaders(responses, status, deprecation);
            }
        }

        operation.Responses = Ordered(responses);
        return Task.CompletedTask;
    }

    /// <summary>The area of an endpoint, from its display name (<c>CIs: search</c> → <c>CIs</c>), as its tag.</summary>
    private static string Area(string displayName) => displayName.Split(':', 2)[0];

    private static string Describe(IList<object> metadata, EndpointAccess access)
    {
        var lines = metadata.OfType<ApiDescription>().Select(d => d.Text).ToList();
        if (access.Policy == AccessPolicy.Anonymous)
        {
            lines.Add("Access: anyone; no sign-in needed.");
        }
        else
        {
            lines.Add($"Access: {AccessPolicy.Policies[access.Policy]}");
            lines.Add(access.TokenScope is { } scope
                ? $"An API token with the scope `{scope}` may call it instead of a session."
                : "No API token may call it.");
        }

        return string.Join("\n\n", lines);
    }

    private static List<OpenApiSecurityRequirement> Security(EndpointAccess access, bool stateChanging, OpenApiDocument document)
    {
        var cookie = access.Policy switch
        {
            AccessPolicy.Anonymous => null,
            AccessPolicy.TwoFactorPending => SecuritySchemes.TwoFactor,
            AccessPolicy.Enrolment => SecuritySchemes.Enrolment,
            _ => SecuritySchemes.Session,
        };
        var browser = new OpenApiSecurityRequirement();
        if (cookie is not null)
        {
            browser[new OpenApiSecuritySchemeReference(cookie, document)] = [];
        }

        if (stateChanging)
        {
            browser[new OpenApiSecuritySchemeReference(SecuritySchemes.Antiforgery, document)] = [];
        }

        var requirements = new List<OpenApiSecurityRequirement>();
        if (browser.Count > 0)
        {
            requirements.Add(browser);
        }

        if (access.TokenScope is { } scope)
        {
            requirements.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(SecuritySchemes.ApiToken, document)] = [scope] });
        }

        return requirements;
    }

    private static void AddProblem(OpenApiResponses responses, int status, OpenApiDocument document)
    {
        var key = status.ToString(CultureInfo.InvariantCulture);
        if (responses.ContainsKey(key))
        {
            return;
        }

        var response = new OpenApiResponse
        {
            Description = ProblemDescription(status),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                [ProblemJson] = new() { Schema = new OpenApiSchemaReference(ProblemSchema, document) },
            },
        };
        if (status == StatusCodes.Status429TooManyRequests)
        {
            response.Headers = new Dictionary<string, IOpenApiHeader>
            {
                ["Retry-After"] = Header("How many seconds to wait before trying again.", required: true, ApiHeaderValue.Integer),
            };
        }

        responses[key] = response;
    }

    private static string ProblemDescription(int status) => status switch
    {
        StatusCodes.Status400BadRequest =>
            "Bad request: the values aren't valid (`code` `validation`, with `errors` per field), a session's change came without its anti-forgery token, or the request couldn't be read (`code` `unreadable-request`: a body that isn't JSON of the right shape, a parameter that isn't of its type).",
        StatusCodes.Status401Unauthorized => "Unauthorized: no valid session or API token, or the credentials given were wrong.",
        StatusCodes.Status403Forbidden => "Forbidden: signed in, but not allowed to do this (a role or an API token's scope is missing, or the account can't).",
        StatusCodes.Status404NotFound => "Not found.",
        StatusCodes.Status409Conflict => "Conflict with the resource's current state; `code` says which.",
        StatusCodes.Status410Gone => "Gone: the link or the step no longer works; `code` says why.",
        StatusCodes.Status412PreconditionFailed => "Precondition failed: the resource changed since the ETag in If-Match.",
        StatusCodes.Status415UnsupportedMediaType => "Unsupported media type.",
        StatusCodes.Status422UnprocessableEntity => "Unprocessable: the request is understood but can't be done; `code` says why.",
        StatusCodes.Status428PreconditionRequired => "Precondition required: send the resource's ETag in If-Match.",
        StatusCodes.Status429TooManyRequests =>
            "Too many requests (`code` `rate-limited`): an API token's requests per minute, or the sign-in and enrolment steps' per client address.",
        StatusCodes.Status500InternalServerError => "Internal error.",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A status the document has no description for."),
    };

    private static OpenApiHeader Header(string description, bool required, ApiHeaderValue value) => new()
    {
        Description = description,
        Required = required,
        Schema = value == ApiHeaderValue.Integer
            ? new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64" }
            : new OpenApiSchema { Type = JsonSchemaType.String },
    };

    private static void AddHeader(OpenApiResponses responses, string status, ApiResponseHeader header)
    {
        if (!responses.TryGetValue(status, out var found) || found is not OpenApiResponse response)
        {
            throw new InvalidOperationException($"Header {header.Name} declared for status {status}, which the endpoint doesn't answer.");
        }

        (response.Headers ??= new Dictionary<string, IOpenApiHeader>())[header.Name] = Header(header.Description, header.Required, header.Value);
    }

    private static void AddDeprecationHeaders(OpenApiResponses responses, string status, EndpointDeprecation deprecation)
    {
        var response = (OpenApiResponse)responses[status];
        var headers = response.Headers ??= new Dictionary<string, IOpenApiHeader>();
        headers["Deprecation"] = Header("When the operation was deprecated (RFC 9745): `@` and a Unix time.", required: true, ApiHeaderValue.Text);
        if (deprecation.Sunset is not null)
        {
            headers["Sunset"] = Header("When the operation stops answering (RFC 8594), as an HTTP date.", required: true, ApiHeaderValue.Text);
        }

        if (deprecation.Link is not null)
        {
            headers["Link"] = Header("What to use instead: a link with `rel=\"deprecation\"`.", required: true, ApiHeaderValue.Text);
        }
    }

    /// <summary>The responses by status, so the document doesn't depend on the order they were declared in.</summary>
    private static OpenApiResponses Ordered(OpenApiResponses responses)
    {
        var ordered = new OpenApiResponses();
        foreach (var (status, response) in responses.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            ordered[status] = response;
        }

        return ordered;
    }

    private static Task TransformDocumentAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = "Goldmark API",
            Version = Name,
            Description = "Goldmark's JSON API: every function of the web app (US-50), and the health probes. What `/api/v1` promises, " +
                "how sessions and API tokens authenticate, and how breaking changes are handled: docs/integration/api-stability.md (US-54).",
        };
        document.Servers = [];

        Inventory.CiValueSchemas.AddTo(document);
        var components = document.Components ??= new OpenApiComponents();
        components.SecuritySchemes = SecuritySchemes.All();
        var schemas = components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        schemas[ProblemSchema] = Problem();
        components.Schemas = new SortedDictionary<string, IOpenApiSchema>(schemas, StringComparer.Ordinal);
        ReferToComponents(document);

        foreach (var probe in HealthProbes)
        {
            var item = new OpenApiPathItem();
            item.AddOperation(HttpMethod.Get, HealthOperation(probe.DisplayName, "get" + probe.OperationId, probe.CanBeUnhealthy, document));
            item.AddOperation(HttpMethod.Head, HealthOperation(probe.DisplayName, "head" + probe.OperationId, probe.CanBeUnhealthy, document));
            document.Paths.Add(probe.Path, item);
        }

        document.Tags = new HashSet<OpenApiTag>(document.Paths.Values
            .SelectMany(p => p.Operations?.Values.AsEnumerable() ?? [])
            .SelectMany(o => o.Tags ?? new HashSet<OpenApiTagReference>())
            .Select(t => t.Name!)
            .Distinct(StringComparer.Ordinal)
            .Select(name => new OpenApiTag { Name = name }));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The generator resolves the references a schema transformer makes by copying the component in (<see cref="ApiSchemaAttribute"/>):
    /// each component found inside another schema becomes a <c>$ref</c> to it again.
    /// </summary>
    private static void ReferToComponents(OpenApiDocument document)
    {
        var schemas = document.Components!.Schemas!;
        var names = new Dictionary<OpenApiSchema, string>(ReferenceEqualityComparer.Instance);
        foreach (var (name, schema) in schemas)
        {
            if (schema is OpenApiSchema component)
            {
                names[component] = name;
            }
        }

        var visited = new HashSet<OpenApiSchema>(ReferenceEqualityComparer.Instance);
        IOpenApiSchema Refer(IOpenApiSchema schema, bool root)
        {
            if (schema is not OpenApiSchema inline)
            {
                return schema;
            }

            if (!root && names.TryGetValue(inline, out var name))
            {
                return new OpenApiSchemaReference(name, document);
            }

            if (visited.Add(inline))
            {
                if (inline.Properties is { } properties)
                {
                    foreach (var key in properties.Keys.ToList())
                    {
                        properties[key] = Refer(properties[key], root: false);
                    }
                }

                inline.Items = inline.Items is { } items ? Refer(items, root: false) : null;
                inline.AdditionalProperties = inline.AdditionalProperties is { } additional ? Refer(additional, root: false) : null;
                inline.AnyOf = inline.AnyOf?.Select(s => Refer(s, root: false)).ToList();
                inline.OneOf = inline.OneOf?.Select(s => Refer(s, root: false)).ToList();
                inline.AllOf = inline.AllOf?.Select(s => Refer(s, root: false)).ToList();
            }

            return inline;
        }

        foreach (var schema in schemas.Values)
        {
            Refer(schema, root: true);
        }
    }

    private static OpenApiOperation HealthOperation(string displayName, string operationId, bool canBeUnhealthy, OpenApiDocument document)
    {
        var responses = new OpenApiResponses
        {
            ["200"] = HealthResponse("The process is up" + (canBeUnhealthy ? " and can serve requests that need the database." : "."), "Healthy"),
        };
        if (canBeUnhealthy)
        {
            responses["503"] = HealthResponse("Not ready: SQL Server doesn't answer, the schema isn't this build's, or the login's rights aren't checked yet.",
                "Unhealthy");
        }

        return new OpenApiOperation
        {
            OperationId = operationId,
            Summary = displayName,
            Description = "Access: anyone; no sign-in needed. The answer is the status text alone.",
            Tags = new HashSet<OpenApiTagReference> { new(Area(displayName), document) },
            Responses = responses,
        };
    }

    private static OpenApiResponse HealthResponse(string description, string text) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType>
        {
            ["text/plain"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create(text)] } },
        },
    };

    /// <summary>RFC 9457 Problem Details with every extension Goldmark sends; all optional but <c>status</c>.</summary>
    private static OpenApiSchema Problem() => new()
    {
        Type = JsonSchemaType.Object,
        Description = "An error, as RFC 9457 Problem Details. Clients act on `status` and `code`, never on `title` or `detail`, which are for people.",
        Required = new HashSet<string> { "status" },
        Properties = new Dictionary<string, IOpenApiSchema>
        {
            ["type"] = Text("A URI for the kind of problem, when the status has one."),
            ["title"] = Text("A short sentence for people."),
            ["status"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "The HTTP status." },
            ["detail"] = Text("More for people, when there is more."),
            ["code"] = Text("Goldmark's stable reason, for clients to act on (`not-found`, `validation`, `retired`, `rate-limited`…); " +
                "absent from the refusals of authentication and the anti-forgery check. New codes may be added."),
            ["errors"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "With `code` `validation`: each field's error codes (a field named `\"\"` for the request as a whole).",
                AdditionalProperties = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } },
            },
            ["traceId"] = Text("The request's trace, to find it in the server's log."),
            ["minutes"] = Integer("With `code` `locked`: how many minutes the account stays locked."),
            ["attempts"] = Integer("With `code` `locked`: after how many failed attempts an account locks."),
            ["triesLeft"] = Integer("How many more wrong codes are allowed before the step ends."),
            ["entries"] = Integer("With `code` `export-too-large`: how many entries the export would hold.", "int64"),
            ["limit"] = Integer("With `code` `export-too-large`: the most entries an export may hold.", "int64"),
            ["relationships"] = Integer("How many relationships stand in the way.", "int64"),
            ["cis"] = Integer("How many CIs stand in the way.", "int64"),
            ["createdAt"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time", Description = "When the conflicting request was made." },
        },
    };

    private static OpenApiSchema Text(string description) => new() { Type = JsonSchemaType.String, Description = description };

    private static OpenApiSchema Integer(string description, string format = "int32") =>
        new() { Type = JsonSchemaType.Integer, Format = format, Description = description };
}

/// <summary>The document's security schemes: the three sign-in cookies, the anti-forgery header and the API token (DEC-048).</summary>
internal static class SecuritySchemes
{
    public const string Session = "session";
    public const string TwoFactor = "twoFactor";
    public const string Enrolment = "enrolment";
    public const string Antiforgery = "antiforgery";
    public const string ApiToken = "apiToken";

    public static Dictionary<string, IOpenApiSecurityScheme> All() => new(StringComparer.Ordinal)
    {
        [Session] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = AuthSchemes.SessionCookie,
            Description = "The session that signing in with a password and a second factor starts (POST /api/v1/auth/sign-in, then /sign-in/two-factor).",
        },
        [TwoFactor] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = AuthSchemes.TwoFactorCookie,
            Description = "Sign-in's first step passed: the password is verified and the second factor is due.",
        },
        [Enrolment] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = AuthSchemes.EnrolmentCookie,
            Description = "An enrolment in progress: setup, an invitation, a reset or a new authenticator, from a link or the setup token.",
        },
        [Antiforgery] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = AuthSchemes.AntiforgeryHeader,
            Description = "The token from GET /api/v1/auth/antiforgery, with the cookie that response sets: every change made with a session " +
                "or before signing in needs it. A request an API token authenticates doesn't, on the operations a token may call.",
        },
        [ApiToken] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "An API token an Admin created: `Authorization: Bearer sxt_…`. It reaches only the operations that name one of its scopes.",
        },
    };
}
