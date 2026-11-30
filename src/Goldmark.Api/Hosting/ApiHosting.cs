using Goldmark.Api.Audit;
using Goldmark.Api.Auth;
using Goldmark.Api.Inventory;
using Goldmark.Api.Tokens;
using Goldmark.Api.Users;
using Microsoft.AspNetCore.Identity;

namespace Goldmark.Api.Hosting;

/// <summary>
/// The JSON API under <c>/api/v1</c> (US-50: every UI function is available here). Every state-changing
/// request needs the anti-forgery header (<see cref="ApiAntiforgery"/>), except one an API token
/// authenticated on an endpoint that names a scope (DEC-048), and no API response may be stored by a browser or proxy.
/// </summary>
internal static class ApiHosting
{
    public static IApplicationBuilder UseGoldmarkApiNoStore(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
        }

        return next(context);
    });

    /// <summary>
    /// A request ASP.NET Core can't read (a body that isn't JSON of the handler's shape, a parameter that isn't of its
    /// type) is refused by the binding before any handler or filter runs, with a 400 that has no body. This gives that
    /// answer Problem Details like every other error (<c>unreadable-request</c>). It goes after authorization, so it
    /// sees only what an endpoint answered.
    /// </summary>
    public static IApplicationBuilder UseGoldmarkUnreadableRequests(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        await next(context);
        var response = context.Response;
        if (response is { StatusCode: StatusCodes.Status400BadRequest, HasStarted: false, ContentType: null, ContentLength: null or 0 }
            && context.Request.Path.StartsWithSegments("/api"))
        {
            await ApiProblems.Problem(StatusCodes.Status400BadRequest, UnreadableRequest,
                "The request couldn't be read: its body isn't JSON of the expected shape, or a parameter isn't of its type.").ExecuteAsync(context);
        }
    });

    /// <summary>The <c>code</c> of the 400 for a request the binding couldn't read.</summary>
    public const string UnreadableRequest = "unreadable-request";

    public static IEndpointRouteBuilder MapGoldmarkApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").AddEndpointFilter(ApiAntiforgery.FilterAsync);
        api.MapAuthEndpoints();
        api.MapSetupEndpoints();
        api.MapLinkEndpoints();
        api.MapEnrolmentEndpoints();
        api.MapAccountEndpoints();
        api.MapUserEndpoints();
        api.MapAuditEndpoints();
        api.MapCiEndpoints();
        api.MapTypeEndpoints();
        api.MapRelationshipEndpoints();
        api.MapGraphEndpoints();
        api.MapApiTokenEndpoints();
        return endpoints;
    }
}

/// <summary>
/// Goldmark stores every time as UTC, and Dapper reads <c>datetime2</c> as an unspecified kind; the API
/// writes them with the <c>Z</c> designator so a client never takes them for local time.
/// </summary>
internal sealed class UtcDateTimeConverter : System.Text.Json.Serialization.JsonConverter<DateTime>
{
    public override DateTime Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        reader.GetDateTime().ToUniversalTime();

    public override void Write(System.Text.Json.Utf8JsonWriter writer, DateTime value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}

/// <summary>Problem Details (RFC 9457) with a stable <c>code</c> the SPA maps to its messages.</summary>
internal static class ApiProblems
{
    public static IResult Problem(int status, string code, string title, IDictionary<string, object?>? extra = null)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        foreach (var (key, value) in extra ?? new Dictionary<string, object?>())
        {
            extensions[key] = value;
        }

        return Results.Problem(statusCode: status, title: title, extensions: extensions);
    }

    /// <summary>Identity's errors as field errors (HTTP 400, code "validation").</summary>
    public static IResult Validation(IdentityResult result) => Validation(result.Errors);

    public static IResult Validation(IEnumerable<IdentityError> errors) =>
        Results.ValidationProblem(
            errors.GroupBy(e => FieldOf(e.Code)).ToDictionary(g => g.Key, g => g.Select(e => e.Code).ToArray()),
            title: "Some values are not valid.",
            extensions: new Dictionary<string, object?> { ["code"] = "validation" });

    /// <summary>One field error (HTTP 400, code "validation").</summary>
    public static IResult Field(string field, string errorCode) => Fields(new Dictionary<string, string[]> { [field] = [errorCode] });

    /// <summary>Every field's errors at once (HTTP 400, code "validation").</summary>
    public static IResult Fields(IDictionary<string, string[]> errors) =>
        Results.ValidationProblem(errors, title: "Some values are not valid.", extensions: new Dictionary<string, object?> { ["code"] = "validation" });

    private static string FieldOf(string identityCode) => identityCode switch
    {
        _ when identityCode.StartsWith("Password", StringComparison.Ordinal) => "password",
        "DuplicateUserName" or "InvalidUserName" or "UserNameTooLong" => "userName",
        "InvalidDisplayName" => "displayName",
        _ => "",
    };
}
