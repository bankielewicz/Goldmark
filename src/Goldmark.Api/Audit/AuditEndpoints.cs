using System.Globalization;
using Goldmark.Api.Data;
using Goldmark.Api.Hosting;
using Goldmark.Api.Security;

namespace Goldmark.Api.Audit;

/// <summary>
/// Screen 16, the audit log (US-07, DEC-041), for Admins and Auditors (US-04). Read-only, except that an
/// export writes its own entry (the filters and the row count) in the same transaction as the read, so
/// nobody takes a copy of the log without the log saying so. The export is a POST, so it needs the
/// anti-forgery header like every other request that writes.
/// </summary>
internal static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this RouteGroupBuilder api)
    {
        var audit = api.MapGroup("/audit");

        api.MapGet("/audit", ListAsync)
            .RequireAccess(AccessPolicy.AuditReader)
            .WithDisplayName("Audit: list")
            .WithName("listAuditEntries")
            .Produces<AuditPage>()
            .Problems(StatusCodes.Status400BadRequest)
            .Query(Filters)
            .Query(
                new ApiQueryParameter("limit", "How many entries a page holds.", ApiSchemas.Integer(1, AuditQuery.MaxLimit, AuditQuery.DefaultLimit)),
                new ApiQueryParameter("cursor", "The `next` of the previous page.", ApiSchemas.Int64(1)))
            .Explain("Entries matching every filter given, a page at a time. A filter that isn't valid is 400 `validation`, naming it.");

        audit.MapGet("/catalog", async (AuditRetention retention) =>
                Results.Ok(new AuditCatalogView(await retention.PeriodDaysAsync(), AuditCatalog.Actions)))
            .RequireAccess(AccessPolicy.AuditReader)
            .WithDisplayName("Audit: catalog")
            .WithName("getAuditCatalog")
            .Produces<AuditCatalogView>();

        audit.MapGet("/people", async (AuditLog log) => Results.Ok(new AuditPeople(await log.PeopleAsync())))
            .RequireAccess(AccessPolicy.AuditReader)
            .WithDisplayName("Audit: people")
            .WithName("listAuditPeople")
            .Produces<AuditPeople>();

        audit.MapPost("/export", ExportAsync)
            .RequireAccess(AccessPolicy.AuditReader)
            .WithDisplayName("Audit: export CSV")
            .WithName("exportAuditEntries")
            .Produces<string>(StatusCodes.Status200OK, "text/csv")
            .Problems(StatusCodes.Status422UnprocessableEntity)
            .Query(Filters)
            .Headers(ApiHeaders.Entries("entries"), ApiHeaders.Attachment("audit log"))
            .Explain(string.Create(CultureInfo.InvariantCulture,
                $"Every entry matching the filters, as CSV; writes its own audit entry. More than {AuditLog.ExportLimit} entries is 422 `export-too-large`."));

        return api;
    }

    /// <summary>The filters the list and the export share (<see cref="AuditQuery"/>).</summary>
    private static readonly ApiQueryParameter[] Filters =
    [
        new("from", "Entries at or after this moment (ISO 8601 with `Z` or an offset; seconds may be left out).", ApiSchemas.Moment()),
        new("to", "Entries before this moment, which must be after `from`.", ApiSchemas.Moment()),
        new("actor", "Who acted: a person's ID, `token:{id}` for an API token, `System` or `Anonymous`.", ApiSchemas.Text()),
        new("target", "What the entry is about: a person's ID, `ci:{id}`, `type:{number}`, `relationship-type:{number}` or `relationship:{id}`.",
            ApiSchemas.Text()),
        new("action", "Action codes (GET /api/v1/audit/catalog); repeat it for several.", ApiSchemas.Each(ApiSchemas.OneOf(AuditCatalog.Actions.Select(a => a.Code)))),
        new("outcome", "Only entries with this outcome.", ApiSchemas.OneOf(AuditCatalog.Outcomes)),
        new("ip", "The start of the client's address: hexadecimal digits, dots and colons.", ApiSchemas.Text(45)),
        new("order", "Newest or oldest first.", ApiSchemas.OneOf(["newest", "oldest"], "newest")),
    ];

    /// <summary>A page of entries; <c>next</c> is the cursor for the page after it, null on the last.</summary>
    internal sealed record AuditPage(IReadOnlyList<AuditEntry> Entries, long Total, long? Next);

    /// <summary>The retention period in days (0: kept for ever) and every action the log can hold.</summary>
    internal sealed record AuditCatalogView(int RetentionDays, IReadOnlyList<AuditActionInfo> Actions);

    /// <summary>Everyone the actor filter offers.</summary>
    internal sealed record AuditPeople(IReadOnlyList<AuditPerson> People);

    private static async Task<IResult> ListAsync(HttpRequest request, AuditLog log)
    {
        var (query, limit, cursor, problem) = AuditQuery.ParsePage(request.Query);
        if (problem is not null)
        {
            return problem;
        }

        var (entries, next) = await log.PageAsync(query!, limit, cursor);
        return Results.Ok(new AuditPage(entries, await log.CountAsync(query!), next));
    }

    /// <summary>The number of entries in an export, for the page's confirmation (the CSV has one row per entry).</summary>
    public const string EntriesHeader = "X-Goldmark-Entries";

    private static async Task<IResult> ExportAsync(HttpRequest request, AuditLog log, DbSession db, AuditTrail audit, TimeProvider time)
    {
        var (query, problem) = AuditQuery.Parse(request.Query);
        if (problem is not null)
        {
            return problem;
        }

        // The count refuses a large export before reading it. Entries written since can still take the
        // read past the limit, so the read takes one more than the limit and refuses too: an export is
        // never cut short.
        var count = await log.CountAsync(query!);
        if (count > AuditLog.ExportLimit)
        {
            return TooLarge(count);
        }

        var entries = await db.InTransactionAsync(async () =>
        {
            var exported = await log.ExportAsync(query!);
            if (exported.Count > AuditLog.ExportLimit)
            {
                return null;
            }

            await audit.WriteAsync(AuditActions.Exported, details: new { filters = query!.Describe(), entries = exported.Count });
            return exported;
        });
        if (entries is null)
        {
            return TooLarge(await log.CountAsync(query!));
        }

        request.HttpContext.Response.Headers[EntriesHeader] = entries.Count.ToString(CultureInfo.InvariantCulture);
        return Results.File(Csv.Utf8WithBom(AuditLog.ToCsv(entries)), "text/csv; charset=utf-8",
            $"goldmark-audit-{time.GetUtcNow():yyyyMMdd}.csv");
    }

    private static IResult TooLarge(long count) =>
        ApiProblems.Problem(StatusCodes.Status422UnprocessableEntity, "export-too-large",
            "Too many entries to export; narrow the time range or the filters.",
            new Dictionary<string, object?> { ["entries"] = count, ["limit"] = AuditLog.ExportLimit });
}
