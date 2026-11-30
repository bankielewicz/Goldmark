using System.Globalization;
using System.Text;
using Goldmark.Api.Audit;
using Goldmark.Api.Data;
using Goldmark.Api.Hosting;
using Goldmark.Api.Security;
using Goldmark.Api.Tokens;

namespace Goldmark.Api.Inventory;

/// <summary>
/// Screen 6, the graph explorer (US-40; DEC-046 items 4, 5 and 7), for everyone signed in and an API token with
/// <c>relationships:read</c> (DEC-048). The read walks the
/// relationships around a CI (<see cref="GraphStore"/>). The CSV export holds every relationship the table view lists
/// and, as every export does (DEC-041 item 3), writes its own audit entry (the focus CI, the filters and the row count)
/// in the same transaction; a graph the read cut short is refused, never exported in part. The PNG is made in the
/// browser from the pixels on screen and isn't audited. The export is a POST, so it needs the anti-forgery header.
/// </summary>
internal static class GraphEndpoints
{
    public static RouteGroupBuilder MapGraphEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/graph", ReadAsync)
            .RequireAccess(AccessPolicy.SignedIn, TokenScopes.RelationshipsRead)
            .WithDisplayName("Graph: read")
            .WithName("readGraph")
            .Produces<GraphResult>()
            .Query(Parameters)
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound)
            .Explain(string.Create(CultureInfo.InvariantCulture,
                $"`truncated` says the walk stopped before a hop that would pass {GraphStore.MaxRelationships} relationships; every hop it returns is complete."));

        api.MapPost("/graph/export", ExportAsync)
            .RequireAccess(AccessPolicy.SignedIn, TokenScopes.RelationshipsRead)
            .WithDisplayName("Graph: export CSV")
            .WithName("exportGraph")
            .Produces<string>(StatusCodes.Status200OK, "text/csv")
            .Query(Parameters)
            .Problems(StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity)
            .Headers(ApiHeaders.Attachment("relationships"), ApiHeaders.Entries("relationships"))
            .Explain("Every relationship the read lists, as CSV (UTF-8 with a byte order mark), audited. A graph the read would cut short " +
                "is refused (422 `export-too-large`, with `limit`), never exported in part.");

        return api;
    }

    /// <summary>The read's parameters (<see cref="GraphQuery.Parse"/>; screen 6's address, <c>docs/integration/deep-links.md</c>).</summary>
    private static readonly ApiQueryParameter[] Parameters =
    [
        new("ci", "The focus CI's ID.", ApiSchemas.Uuid(), Required: true),
        new("depth", "How many hops to walk.", ApiSchemas.Integer(1, GraphQuery.MaxDepth, GraphQuery.DefaultDepth)),
        new("direction", "Which way to walk: both, what the CI depends on, or what depends on it.",
            ApiSchemas.OneOf(GraphQuery.Directions, GraphQuery.Both)),
        new("type", "A CI type to show, by name in any case; repeat it for more. All types when none is given.", ApiSchemas.Each(ApiSchemas.Text())),
        new("relationshipType", "A relationship type to show, by name in any case; repeat it for more. All when none is given.",
            ApiSchemas.Each(ApiSchemas.Text())),
        new("retired", "Shows retired CIs too.", ApiSchemas.Boolean(false)),
        new("group", string.Create(CultureInfo.InvariantCulture, $"Groups more than {GraphQuery.GroupAbove} like neighbours of a CI into one counted node."),
            ApiSchemas.Boolean(true)),
        AsOf.Query,
    ];

    /// <summary>The graph, now or with <c>asOf</c> as it was then (US-42, FR-IM-4): the filters name the types of that moment.</summary>
    private static async Task<IResult> ReadAsync(HttpContext context, CiTypeCatalog catalog, CiStore cis, GraphStore graph)
    {
        var (asOf, refusal) = await AsOf.ReadAsync(context);
        if (refusal is not null)
        {
            return refusal;
        }

        var types = await catalog.ListAsync(asOf);
        var relationshipTypes = await catalog.RelationshipTypesAsync(asOf);
        var (query, errors) = GraphQuery.Parse(context.Request.Query, types, relationshipTypes);
        if (query is null)
        {
            return CiEndpoints.Fields(errors);
        }

        return await graph.WalkAsync(query with { AsOf = asOf }, types, relationshipTypes) is { } result
            ? Results.Ok(result)
            : await NotFoundAsync(cis, query.Ci, asOf);
    }

    private static async Task<IResult> NotFoundAsync(CiStore cis, Guid ci, DateTime? asOf) =>
        await AsOf.NotThenAsync(cis, ci, asOf) ?? CiNotFound();

    private static async Task<IResult> ExportAsync(HttpContext context, CiTypeCatalog catalog, CiStore cis, GraphStore graph, DbSession db, AuditTrail audit)
    {
        var (asOf, refusal) = await AsOf.ReadAsync(context);
        if (refusal is not null)
        {
            return refusal;
        }

        var types = await catalog.ListAsync(asOf);
        var relationshipTypes = await catalog.RelationshipTypesAsync(asOf);
        var (parsed, errors) = GraphQuery.Parse(context.Request.Query, types, relationshipTypes);
        if (parsed is null)
        {
            return CiEndpoints.Fields(errors);
        }

        var query = parsed with { AsOf = asOf };
        return await db.InTransactionAsync(async () =>
        {
            if (await graph.WalkAsync(query, types, relationshipTypes) is not { } result)
            {
                return await NotFoundAsync(cis, query.Ci, asOf);
            }

            if (result.Truncated)
            {
                return ApiProblems.Problem(StatusCodes.Status422UnprocessableEntity, "export-too-large",
                    "Too many relationships to export; lower the depth, or filter by CI type or relationship type.",
                    new Dictionary<string, object?> { ["limit"] = GraphStore.MaxRelationships });
            }

            var focus = result.Nodes.First(n => n.Id == query.Ci);
            await audit.WriteAsync(AuditActions.RelationshipsExported, AuditTargetTypes.Ci, query.Ci,
                new { name = focus.Name, type = focus.Type, filters = query.Describe(), relationships = result.Relationships.Count });
            context.Response.Headers[AuditEndpoints.EntriesHeader] = result.Relationships.Count.ToString(CultureInfo.InvariantCulture);
            return Results.File(Csv.Utf8WithBom(ToCsv(result)), "text/csv; charset=utf-8",
                string.Create(CultureInfo.InvariantCulture, $"graph-{FileName(focus.Name)}-{query.Depth}-hops.csv"));
        });
    }

    /// <summary>The table view's columns (the GraphExport board), in the order the table lists the rows by default.</summary>
    internal static string ToCsv(GraphResult result)
    {
        var nodes = result.Nodes.ToDictionary(n => n.Id);
        var csv = new StringBuilder("From,From type,Relationship,To,To type,Redundancy group,Hops\r\n");
        foreach (var r in result.Relationships
            .OrderBy(r => r.Hops)
            .ThenBy(r => nodes[r.From].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Type, StringComparer.Ordinal)
            .ThenBy(r => nodes[r.To].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Id))
        {
            csv.AppendRow(
            [
                nodes[r.From].Name,
                nodes[r.From].Type,
                r.Type,
                nodes[r.To].Name,
                nodes[r.To].Type,
                r.RedundancyGroup ?? "",
                r.Hops.ToString(CultureInfo.InvariantCulture),
            ]);
        }

        return csv.ToString();
    }

    /// <summary>A CI's name as part of a file name: ASCII letters and digits, every other run of characters one hyphen.</summary>
    internal static string FileName(string name)
    {
        var file = new StringBuilder();
        foreach (var ch in name)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                file.Append(ch);
            }
            else if (file.Length > 0 && file[^1] != '-')
            {
                file.Append('-');
            }
        }

        var text = file.ToString().TrimEnd('-');
        return text.Length == 0 ? "ci" : text[..Math.Min(text.Length, 100)];
    }

    private static IResult CiNotFound() => ApiProblems.Problem(StatusCodes.Status404NotFound, "not-found", "No such CI.");
}
