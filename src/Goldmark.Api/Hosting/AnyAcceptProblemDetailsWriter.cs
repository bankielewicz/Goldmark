namespace Goldmark.Api.Hosting;

/// <summary>
/// Problem Details whatever the request's <c>Accept</c> says: an error answer may ignore it (RFC 9110, section 12.5.1), and
/// a 406 would hide the real status. ASP.NET Core's writer takes only a request that accepts JSON, and
/// <see cref="IProblemDetailsService.WriteAsync"/> throws when no writer takes one, so a 401, 403 or 429 written by
/// middleware (<see cref="Auth.AuthSetup"/>) became an empty 500 for a script asking for CSV, and the exception handler's
/// 500 had no body. Registered after that writer, this one takes whatever it refuses and has it write the same body:
/// <c>application/problem+json</c>, with its defaults for the status, its <c>traceId</c> and any customisation.
/// </summary>
internal sealed class AnyAcceptProblemDetailsWriter(IServiceProvider services) : IProblemDetailsWriter
{
    public bool CanWrite(ProblemDetailsContext context) => true;

    public ValueTask WriteAsync(ProblemDetailsContext context) =>
        services.GetServices<IProblemDetailsWriter>().First(writer => writer is not AnyAcceptProblemDetailsWriter).WriteAsync(context);
}
