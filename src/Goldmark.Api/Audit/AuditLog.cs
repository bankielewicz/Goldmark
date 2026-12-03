using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Goldmark.Api.Data;
using Goldmark.Api.Security;

namespace Goldmark.Api.Audit;

/// <summary>
/// Reads <c>cmdb.AuditLog</c> for screen 16 and its CSV export (US-07). Read-only: the runtime login
/// holds no UPDATE or DELETE on the log (0002). Names are resolved when read, so an entry about an
/// account that was removed since (revoking an unused invitation removes it) shows the user name the
/// entry recorded, if any. An API token, as actor or as what an entry is about, is named by its name
/// (DEC-048); tokens are never deleted, so a revoked or expired one keeps it.
/// </summary>
internal sealed class AuditLog(DbSession db)
{
    /// <summary>The largest export (screen 16: "Exports are limited to 100,000").</summary>
    public const int ExportLimit = 100_000;

    private const string Columns = """
        a.Id, a.At, a.ActorType, a.ActorId, a.Action, a.TargetType, a.TargetId, a.Ip,
        CAST(a.Details AS nvarchar(max)) AS Details,
        actor.UserName AS ActorUserName, actor.DisplayName AS ActorDisplayName,
        target.UserName AS TargetUserName, target.DisplayName AS TargetDisplayName,
        targetCi.Name AS TargetCiName, targetCiType.Name AS TargetCiTypeName, targetType.Name AS TargetTypeName,
        targetRelationshipType.Name AS TargetRelationshipTypeName, actorToken.Name AS ActorTokenName, targetToken.Name AS TargetTokenName
        """;

    private const string Joins = """
        FROM cmdb.AuditLog AS a
        LEFT JOIN cmdb.UserAccount AS actor ON a.ActorType = 'User' AND actor.Id = TRY_CAST(a.ActorId AS uniqueidentifier)
        LEFT JOIN cmdb.UserAccount AS target ON a.TargetType = 'User' AND target.Id = TRY_CAST(a.TargetId AS uniqueidentifier)
        LEFT JOIN cmdb.Ci AS targetCi ON a.TargetType = 'Ci' AND targetCi.Id = TRY_CAST(a.TargetId AS uniqueidentifier)
        LEFT JOIN cmdb.CiType AS targetCiType ON targetCiType.Id = targetCi.CiTypeId
        LEFT JOIN cmdb.CiType AS targetType ON a.TargetType = 'CiType' AND targetType.Id = TRY_CAST(a.TargetId AS int)
        LEFT JOIN cmdb.RelationshipType AS targetRelationshipType
            ON a.TargetType = 'RelationshipType' AND targetRelationshipType.Id = TRY_CAST(a.TargetId AS int)
        LEFT JOIN cmdb.ApiToken AS actorToken ON a.ActorType = 'Token' AND actorToken.Id = TRY_CAST(a.ActorId AS uniqueidentifier)
        LEFT JOIN cmdb.ApiToken AS targetToken ON a.TargetType = 'ApiToken' AND targetToken.Id = TRY_CAST(a.TargetId AS uniqueidentifier)
        """;

    // Every filter is a parameter (NFR-SEC-3); an unset one is NULL. Times arrive as UTC
    // datetimeoffset values and are compared as datetime2, so the index on At can be used. The actor's
    // type is compared as the varchar it is, and its ID as the lower-case text AuditTrail writes, so
    // IX_AuditLog_Actor can be sought (0010): an nvarchar value against the varchar column, or a cast of
    // the ID column, would scan it.
    private const string Filter = """
        WHERE (@from IS NULL OR a.At >= CAST(@from AS datetime2(7)))
            AND (@to IS NULL OR a.At < CAST(@to AS datetime2(7)))
            AND (@actorType IS NULL OR a.ActorType = CAST(@actorType AS varchar(20)))
            AND (@actorId IS NULL OR a.ActorId = @actorId)
            AND (@targetType IS NULL OR (a.TargetType = @targetType
                AND (TRY_CAST(a.TargetId AS uniqueidentifier) = @targetId OR TRY_CAST(a.TargetId AS int) = @targetNumber)))
            AND (@actions IS NULL OR a.Action IN (SELECT [value] FROM OPENJSON(@actions)))
            AND (@ip IS NULL OR a.Ip LIKE @ip + N'%')
        """;

    private const string PageSql = $"""
        SELECT TOP (@take) {Columns}
        {Joins}
        {Filter}
            AND (@cursor IS NULL OR (@oldest = 0 AND a.Id < @cursor) OR (@oldest = 1 AND a.Id > @cursor))
        ORDER BY CASE WHEN @oldest = 1 THEN a.Id END, a.Id DESC
        OPTION (RECOMPILE);
        """;

    private const string CountSql = $"""
        SELECT COUNT_BIG(*) FROM cmdb.AuditLog AS a
        {Filter}
        OPTION (RECOMPILE);
        """;

    // The people an Auditor can already see in the log's entries, for the Actor and Person-affected
    // filters; not the whole user directory, which only an Admin sees (screen 17).
    private const string PeopleSql = """
        SELECT u.Id, u.UserName, u.DisplayName
        FROM cmdb.UserAccount AS u
        WHERE u.Id IN (SELECT TRY_CAST(ActorId AS uniqueidentifier) FROM cmdb.AuditLog WHERE ActorType = 'User'
            UNION SELECT TRY_CAST(TargetId AS uniqueidentifier) FROM cmdb.AuditLog WHERE TargetType = 'User')
        ORDER BY u.DisplayName, u.UserName;
        """;

    public async Task<long> CountAsync(AuditQuery query) =>
        await db.ExecuteScalarAsync<long>(CountSql, Parameters(query, take: 0, cursor: null));

    /// <summary>One page, newest (or oldest) first, and the cursor of the next page if there is one.</summary>
    public async Task<(IReadOnlyList<AuditEntry> Entries, long? Next)> PageAsync(AuditQuery query, int limit, long? cursor)
    {
        var rows = await db.QueryAsync<Row>(PageSql, Parameters(query, limit + 1, cursor));
        var entries = rows.Take(limit).Select(Entry).ToList();
        return (entries, rows.Count > limit ? entries[^1].Id : null);
    }

    /// <summary>
    /// The entries in the query's order, up to one more than <see cref="ExportLimit"/>: more than the
    /// limit means too many to export.
    /// </summary>
    public async Task<IReadOnlyList<AuditEntry>> ExportAsync(AuditQuery query) =>
        [.. (await db.QueryAsync<Row>(PageSql, Parameters(query, ExportLimit + 1, cursor: null))).Select(Entry)];

    public Task<IReadOnlyList<AuditPerson>> PeopleAsync() => db.QueryAsync<AuditPerson>(PeopleSql);

    /// <summary>Screen 16's export: the columns the export dialog names, formula cells neutralized.</summary>
    public static string ToCsv(IEnumerable<AuditEntry> entries)
    {
        var csv = new StringBuilder("Time (UTC),Actor type,Actor,Action,Action code,Affected,IP address,Outcome,Details\r\n");
        foreach (var entry in entries)
        {
            csv.AppendRow(
            [
                entry.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                entry.Actor.Type switch
                {
                    AuditActorTypes.User => "Person",
                    AuditActorTypes.Anonymous => "Not signed in",
                    AuditActorTypes.Token => "API token",
                    _ => entry.Actor.Type,
                },
                Name(entry.Actor),
                entry.Label,
                entry.Action,
                entry.Target is { } target ? Name(target) : "",
                entry.Ip ?? "",
                entry.Outcome,
                entry.Details is { } details ? details.GetRawText() : "",
            ]);
        }

        return csv.ToString();
    }

    /// <summary>A person's name, or a CI's, a CI type's or an API token's; empty for System and an anonymous client, whose type column says it all.</summary>
    private static string Name(AuditParty party) => party switch
    {
        { Type: AuditActorTypes.Token or AuditTargetTypes.ApiToken, Name: var name } => $"{name} (API token)",
        { Type: AuditTargetTypes.Ci, Name: var name, CiType: var type } => $"{name} ({type})",
        { Type: AuditTargetTypes.CiType, Name: var name } => $"{name} (CI type)",
        { Type: AuditTargetTypes.RelationshipType, Name: var name } => $"{name} (relationship type)",
        { Type: AuditTargetTypes.Relationship, Name: var name } => $"{name} (relationship)",
        { DisplayName: { } name, UserName: { } user } => $"{name} ({user})",
        { Removed: true, UserName: { } user } => $"{user} (account removed)",
        { Removed: true } => "Removed account",
        _ => "",
    };

    private static object Parameters(AuditQuery query, int take, long? cursor) => new
    {
        take,
        cursor,
        oldest = query.Oldest,
        from = query.From,
        to = query.To,
        actorType = query.ActorType,
        actorId = query.ActorId?.ToString("D"),
        targetType = query.Target?.Type,
        targetId = query.Target?.Id,
        targetNumber = query.Target?.Number,
        actions = query.ActionsJson(),
        ip = query.IpPrefix,
    };

    private static AuditEntry Entry(Row row)
    {
        JsonElement? details = null;
        if (row.Details is { } json)
        {
            using var document = JsonDocument.Parse(json);
            details = document.RootElement.Clone();
        }

        var action = AuditCatalog.Describe(row.Action);
        var actor = row.ActorType switch
        {
            AuditActorTypes.User => Person(row.ActorId, row.ActorUserName, row.ActorDisplayName, recordedUserName: null),
            AuditActorTypes.Token => new AuditParty(AuditActorTypes.Token, Guid.TryParse(row.ActorId, out var token) ? token : null, null, null,
                Removed: row.ActorTokenName is null, Name: row.ActorTokenName),
            _ => new AuditParty(row.ActorType, null, null, null, Removed: false),
        };
        var target = row.TargetType switch
        {
            AuditActorTypes.User when row.TargetId is not null => Person(row.TargetId, row.TargetUserName, row.TargetDisplayName, RecordedUserName(details)),
            // CIs are never deleted, custom types and relationship types may be (slice 5b): the names the entry
            // recorded are the fallback.
            AuditTargetTypes.Ci => new AuditParty(AuditTargetTypes.Ci, Guid.TryParse(row.TargetId, out var ci) ? ci : null, null, null,
                Removed: row.TargetCiName is null, Name: row.TargetCiName ?? Recorded(details, "name"), CiType: row.TargetCiTypeName ?? Recorded(details, "type")),
            AuditTargetTypes.CiType => new AuditParty(AuditTargetTypes.CiType, null, null, null, Removed: row.TargetTypeName is null,
                Name: row.TargetTypeName ?? Recorded(details, "type"), Number: Number(row.TargetId)),
            AuditTargetTypes.RelationshipType => new AuditParty(AuditTargetTypes.RelationshipType, null, null, null,
                Removed: row.TargetRelationshipTypeName is null, Name: row.TargetRelationshipTypeName ?? Recorded(details, "name"),
                Number: Number(row.TargetId)),
            // A relationship's type and ends never change and a deleted one leaves no row, so its entries name it as
            // they recorded it ("app-erp-db01 runs_on esx-mx-014"), whether it still exists or not.
            AuditTargetTypes.Relationship => new AuditParty(AuditTargetTypes.Relationship, Guid.TryParse(row.TargetId, out var relationship) ? relationship : null,
                null, null, Removed: false, Name: $"{Recorded(details, "from")} {Recorded(details, "type")} {Recorded(details, "to")}"),
            AuditTargetTypes.ApiToken => new AuditParty(AuditTargetTypes.ApiToken, Guid.TryParse(row.TargetId, out var apiToken) ? apiToken : null, null, null,
                Removed: row.TargetTokenName is null, Name: row.TargetTokenName ?? Recorded(details, "name")),
            _ => null,
        };
        return new AuditEntry(row.Id, row.At, actor, row.Action, action.Label, action.Outcome, target, row.Ip, details);
    }

    private static AuditParty Person(string? id, string? userName, string? displayName, string? recordedUserName) =>
        userName is not null
            ? new AuditParty(AuditActorTypes.User, Guid.TryParse(id, out var guid) ? guid : null, userName, displayName, Removed: false)
            : new AuditParty(AuditActorTypes.User, Guid.TryParse(id, out var removed) ? removed : null, recordedUserName, null, Removed: true);

    /// <summary>The user name an administrator's action recorded for the person affected (slice 3 writes it).</summary>
    private static string? RecordedUserName(JsonElement? details) => Recorded(details, "userName");

    private static int? Number(string? id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string? Recorded(JsonElement? details, string property) =>
        details is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record Row(long Id, DateTime At, string ActorType, string? ActorId, string Action, string? TargetType, string? TargetId,
        string? Ip, string? Details, string? ActorUserName, string? ActorDisplayName, string? TargetUserName, string? TargetDisplayName,
        string? TargetCiName, string? TargetCiTypeName, string? TargetTypeName, string? TargetRelationshipTypeName, string? ActorTokenName,
        string? TargetTokenName);
}

internal sealed record AuditEntry(long Id, DateTime At, AuditParty Actor,
    [property: Description("The action's code, as in GET /api/v1/audit/catalog; later versions add codes.")] string Action,
    string Label,
    [property: AllowedValues(AuditCatalog.Succeeded, AuditCatalog.Failed, AuditCatalog.Blocked)] string Outcome,
    AuditParty? Target,
    string? Ip,
    [property: Description("What the action recorded, as JSON; its shape depends on the action.")] JsonElement? Details);

/// <summary>
/// Who acted, or what it was about: a person (a removed account is <c>Removed</c>), a CI (<c>Name</c>,
/// <c>CiType</c>), a CI type (<c>Name</c>; slice 5) or a relationship type (<c>Name</c>; slice 5b), these two with
/// their <c>Number</c> (the audit filter's <c>type:{number}</c> and <c>relationship-type:{number}</c>), a
/// relationship (<c>Id</c>, <c>Name</c> as "from type to"; slice 6), or an API token (<c>Id</c>, <c>Name</c>; type
/// <c>Token</c> as actor, <c>ApiToken</c> as what an entry is about; slice 8).
/// </summary>
internal sealed record AuditParty(
    [property: Description("User, System, Anonymous or Token for who acted; User, Ci, CiType, RelationshipType, Relationship or ApiToken " +
        "for what an entry is about. Later versions add types.")]
    string Type,
    Guid? Id,
    string? UserName,
    string? DisplayName,
    bool Removed,
    string? Name = null,
    string? CiType = null,
    int? Number = null);

/// <summary>The non-person things an entry can be about (<c>TargetType</c>), from slice 5; relationships from slice 6, API tokens from slice 8.</summary>
internal static class AuditTargetTypes
{
    public const string Ci = "Ci";
    public const string CiType = "CiType";
    public const string RelationshipType = "RelationshipType";
    public const string Relationship = "Relationship";
    public const string ApiToken = "ApiToken";
}

internal sealed record AuditPerson(Guid Id, string UserName, string DisplayName);
