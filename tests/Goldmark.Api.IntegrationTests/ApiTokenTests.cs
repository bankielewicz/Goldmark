using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Goldmark.Api.IntegrationTests.Infrastructure;
using Goldmark.Api.Tokens;
using Microsoft.Data.SqlClient;

namespace Goldmark.Api.IntegrationTests;

/// <summary>
/// Slice 8's API tokens (US-06, US-07, PRD §5.7; DEC-048) against SQL Server 2025: an Admin creates a token and sees
/// its secret once; the token reads and changes the inventory within its scopes, without the anti-forgery token, as
/// itself, so a CI's <c>changedBy</c>, its history's <c>by</c> and the audit log name the token; it is refused
/// elsewhere (403), and when revoked, expired, unknown or malformed (401); its use is recorded at most once a minute
/// and audited at most once an hour; its requests are rate limited per token; and with a session cookie too, the
/// token alone acts. A token dies with its creator's account or Admin role, and its entries are read through their own
/// index. The M6 sweep with a token is in <see cref="AccountAndAccessTests"/>.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class ApiTokenTests(SqlServerFixture sql)
{
    private static readonly string[] CisRead = ["cis:read"];
    private static readonly string[] CisReadWrite = ["cis:read", "cis:write"];
    private static readonly string[] Relationships = ["relationships:read", "relationships:write"];
    private static readonly string[] WriteReadRead = ["cis:write", "cis:read", "cis:read"];
    private static readonly string[] RelationshipsReadCisRead = ["relationships:read", "cis:read"];
    private static readonly string[] IngestWrite = ["ingest:write"];
    private static readonly string[] NotYet = ["lastUsedAt", "revokedAt", "revokedBy"];
    private static readonly string[] AdminAndEditor = ["Admin", "Editor"];
    private static readonly string[] AdminEditorAuditor = ["Admin", "Editor", "Auditor"];
    private static readonly string[] EditorOnly = ["Editor"];

    [Fact]
    public async Task An_Admin_creates_a_token_and_sees_its_secret_once_and_its_name_scopes_and_expiry_are_checked()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var (editor, _) = await scenario.InviteAndAcceptAsync(admin, "eddie.editor", "Editor");
        var db = scenario.Installation.Database;
        var today = DateOnly.ParseExact(await sql.AdminScalarAsync<string>(db, "SELECT CONVERT(char(10), SYSUTCDATETIME(), 23);"), "yyyy-MM-dd",
            CultureInfo.InvariantCulture);

        var created = await admin.PostAsync("/api/v1/tokens", new { name = "  owner sync ", scopes = WriteReadRead, expiresInDays = 90 });

        Assert.True(created.Status == HttpStatusCode.Created, created.ToString());
        var token = created.Body;
        var id = token.GetProperty("id").GetGuid();
        var secret = token.Value("secret");
        Assert.Matches("^sxt_[0-9A-Za-z]{43}$", secret);
        Assert.Equal(("owner sync", secret[^4..], "active"), (token.Value("name"), token.Value("lastFour"), token.Value("status")));
        Assert.Equal(CisReadWrite, AuthScenario.Strings(token.GetProperty("scopes")));
        var createdBy = token.GetProperty("createdBy");
        Assert.Equal((adminPerson.Id, "Pat Admin", "pat.admin"), (createdBy.GetProperty("id").GetGuid(), createdBy.Value("name"), createdBy.Value("userName")));
        Assert.Equal(token.GetProperty("createdAt").GetDateTime().AddDays(90), token.GetProperty("expiresAt").GetDateTime());
        Assert.All(NotYet, p => Assert.Equal(JsonValueKind.Null, token.GetProperty(p).ValueKind));

        // The 201 says where the token is, and that address answers with the token as the list has it, never its secret.
        Assert.Equal($"/api/v1/tokens/{id:D}", created.Headers["Location"]);
        var read = AuthScenario.Ok(await admin.GetAsync($"/api/v1/tokens/{id:D}")).Body;
        Assert.Equal((id, "owner sync", secret[^4..], "active"), (read.GetProperty("id").GetGuid(), read.Value("name"), read.Value("lastFour"), read.Value("status")));
        Assert.False(read.TryGetProperty("secret", out _));
        Assert.Equal("not-found", (await admin.GetAsync($"/api/v1/tokens/{Guid.NewGuid():D}")).Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync($"/api/v1/tokens/{id:D}")).Status);

        // Only the secret's SHA-256 and its last four characters are kept; it is never sent again, audited or logged.
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))),
            await sql.AdminScalarAsync<string>(db, $"SELECT CONVERT(char(64), Hash, 2) FROM cmdb.ApiToken WHERE Id = '{id}';"));
        var custom = await admin.PostAsync("/api/v1/tokens",
            new { name = "cmdb-export nightly", scopes = RelationshipsReadCisRead, expiresOn = Date(today.AddDays(1)) });
        Assert.True(custom.Status == HttpStatusCode.Created, custom.ToString());
        Assert.Equal(today.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), custom.Body.GetProperty("expiresAt").GetDateTime().ToUniversalTime());
        var list = AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens"));
        Assert.Equal(["cmdb-export nightly", "owner sync"], list.Body.GetProperty("tokens").EnumerateArray().Select(t => t.Value("name")));
        Assert.All(list.Body.GetProperty("tokens").EnumerateArray(), t => Assert.False(t.TryGetProperty("secret", out _)));
        Assert.DoesNotContain(secret, list.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, await scenario.AuditTextAsync() ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(secret["sxt_".Length..], scenario.App.Logs.RenderAll(), StringComparison.Ordinal);
        var audited = (await scenario.AuditAsync("token.created"))[0].Split('|');
        Assert.Equal([id.ToString("D"), "User", adminPerson.Id.ToString("D")], audited[..3]);
        using (var details = JsonDocument.Parse(audited[3]))
        {
            Assert.Equal(("owner sync", secret[^4..]), (details.RootElement.Value("name"), details.RootElement.Value("lastFour")));
            Assert.Equal(CisReadWrite, AuthScenario.Strings(details.RootElement.GetProperty("scopes")));
            Assert.Equal(token.GetProperty("expiresAt").GetDateTime(), details.RootElement.GetProperty("expiresAt").GetDateTime());
        }

        // Every field's errors at once; nothing is written for a refused request.
        Assert.Equal(new Dictionary<string, string>
        {
            ["name"] = "Required",
            ["scopes"] = "Required",
            ["expires"] = "Required",
        }, Errors(await admin.PostAsync("/api/v1/tokens", new { name = "  ", scopes = Array.Empty<string>() })));
        Assert.Equal(new Dictionary<string, string>
        {
            ["scopes"] = "UnknownScope",
            ["expiresInDays"] = "InvalidDays",
        }, Errors(await admin.PostAsync("/api/v1/tokens", new { name = "loader", scopes = IngestWrite, expiresInDays = 7 })));
        Assert.Equal(new Dictionary<string, string> { ["expires"] = "Ambiguous" },
            Errors(await admin.PostAsync("/api/v1/tokens", new { name = "loader", scopes = CisRead, expiresInDays = 30, expiresOn = Date(today.AddDays(5)) })));
        // A name is taken by any token, ignoring case and surrounding spaces; a custom date is from tomorrow to 365 days ahead.
        Assert.Equal(new Dictionary<string, string>
        {
            ["name"] = "Taken",
            ["expiresOn"] = "OutOfRange",
        }, Errors(await admin.PostAsync("/api/v1/tokens", new { name = " OWNER SYNC", scopes = CisRead, expiresOn = Date(today) })));
        Assert.Equal(new Dictionary<string, string> { ["expiresOn"] = "OutOfRange" },
            Errors(await admin.PostAsync("/api/v1/tokens", new { name = "loader", scopes = CisRead, expiresOn = Date(today.AddDays(366)) })));
        Assert.Equal(new Dictionary<string, string> { ["name"] = "TooLong" },
            Errors(await admin.PostAsync("/api/v1/tokens", new { name = new string('n', 101), scopes = CisRead, expiresInDays = 30 })));
        Assert.Equal(2, await sql.AdminScalarAsync<int>(db, "SELECT COUNT(*) FROM cmdb.ApiToken;"));
        Assert.Equal(2, (await scenario.AuditAsync("token.created")).Count);
        var yearAhead = await admin.PostAsync("/api/v1/tokens", new { name = "loader", scopes = CisRead, expiresOn = Date(today.AddDays(365)) });
        Assert.True(yearAhead.Status == HttpStatusCode.Created, yearAhead.ToString());

        // Only an Admin, signed in, manages tokens.
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync("/api/v1/tokens")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsync("/api/v1/tokens", new { name = "mine", scopes = CisRead, expiresInDays = 30 })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsync($"/api/v1/tokens/{id}/revoke")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync($"/api/v1/tokens/{id}/usage")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await TokenClient(scenario, secret).GetAsync("/api/v1/tokens")).Status);
    }

    [Fact]
    public async Task A_token_reads_and_changes_the_inventory_within_its_scopes_as_itself_and_is_named_as_who_changed_it()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var db = scenario.Installation.Database;
        var vm = (await CreateAsync(admin, new { type = "VirtualMachine", name = "app-erp-db01" })).Value("id");
        var host = (await CreateAsync(admin, new { type = "HypervisorHost", name = "esx-01" })).Value("id");
        var (_, readerSecret) = await CreateTokenAsync(admin, "reporting read", CisRead);
        var (syncId, syncSecret) = await CreateTokenAsync(admin, "owner sync", CisReadWrite);
        var (loaderId, loaderSecret) = await CreateTokenAsync(admin, "relationship loader", Relationships);
        var reader = TokenClient(scenario, readerSecret);
        var sync = TokenClient(scenario, syncSecret);
        var loader = TokenClient(scenario, loaderSecret);

        // cis:read reads CIs, their types, search and history.
        Assert.Contains("app-erp-db01", AuthScenario.Ok(await reader.GetAsync("/api/v1/cis")).Body.GetProperty("items").EnumerateArray().Select(i => i.Value("name")));
        var read = AuthScenario.Ok(await reader.GetAsync($"/api/v1/cis/{vm}"));
        AuthScenario.Ok(await reader.GetAsync("/api/v1/types"));
        AuthScenario.Ok(await reader.GetAsync($"/api/v1/cis/{vm}/history"));

        // Without the endpoint's scope, and wherever an endpoint declares none, a token gets 403.
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Put, $"/api/v1/cis/{vm}"), (HttpMethod.Get, $"/api/v1/cis/{vm}/relationships"), (HttpMethod.Get, "/api/v1/graph?ci=" + vm),
            (HttpMethod.Get, "/api/v1/users"), (HttpMethod.Get, "/api/v1/tokens"), (HttpMethod.Get, "/api/v1/audit"), (HttpMethod.Get, "/api/v1/types/usage"),
            (HttpMethod.Post, "/api/v1/types"), (HttpMethod.Get, "/api/v1/account/two-factor"), (HttpMethod.Post, "/api/v1/auth/sign-out"),
        })
        {
            var refused = await reader.SendAsync(method, path, method == HttpMethod.Get ? null : new { name = "x" }, antiforgery: false, ifMatch: read.ETag);
            Assert.True(refused.Status == HttpStatusCode.Forbidden, $"{method} {path}: {refused}");
            Assert.Equal("application/problem+json", refused.ContentType);
            Assert.Equal("Bearer error=\"insufficient_scope\"", refused.Headers["WWW-Authenticate"]);
        }

        // Whatever the request accepts: a script asking for the graph's CSV without relationships:read gets the same 403.
        var csv = await TokenClient(scenario, readerSecret, "text/csv").SendAsync(HttpMethod.Post, "/api/v1/graph/export", new { ci = vm }, antiforgery: false);
        Assert.True(csv.Status == HttpStatusCode.Forbidden, csv.ToString());
        Assert.Equal(("application/problem+json", "Bearer error=\"insufficient_scope\""), (csv.ContentType, csv.Headers["WWW-Authenticate"]));

        Assert.Equal(HttpStatusCode.Forbidden, (await loader.GetAsync($"/api/v1/cis/{vm}")).Status);

        // cis:write changes a CI without an anti-forgery token, as itself: ChangedBy, the CI, its history and the audit log name the token.
        var changed = await sync.SendAsync(HttpMethod.Put, $"/api/v1/cis/{vm}", new { name = "app-erp-db02", attributes = new { } }, antiforgery: false,
            ifMatch: read.ETag);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.ToString());
        AssertToken(changed.Body.GetProperty("changedBy"), syncId, "owner sync");
        Assert.Equal($"token:{syncId:D}", await sql.AdminScalarAsync<string>(db, $"SELECT ChangedBy FROM cmdb.Ci WHERE Id = '{vm}';"));
        AssertToken(AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}")).Body.GetProperty("changedBy"), syncId, "owner sync");
        var history = AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}/history")).Body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["changed", "created"], history.Select(i => i.Value("kind")));
        AssertToken(history[0].GetProperty("by"), syncId, "owner sync");
        Assert.Equal((adminPerson.Id, "user", "Pat Admin"),
            (history[1].GetProperty("by").GetProperty("id").GetGuid(), history[1].GetProperty("by").Value("kind"), history[1].GetProperty("by").Value("displayName")));
        var past = AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}?asOf={Uri.EscapeDataString(history[0].Value("at"))}"));
        AssertToken(past.Body.GetProperty("changedBy"), syncId, "owner sync");
        Assert.Equal([$"{vm}|Token|{syncId:D}|{{\"type\":\"VirtualMachine\",\"name\":\"app-erp-db02\",\"fields\":[\"Name\"]}}"],
            await scenario.AuditAsync("ci.changed"));

        // It creates, retires and restores too.
        var server = await sync.SendAsync(HttpMethod.Post, "/api/v1/cis", new { type = "Server", name = "srv-sync-01" }, antiforgery: false);
        Assert.True(server.Status == HttpStatusCode.Created, server.ToString());
        AssertToken(server.Body.GetProperty("changedBy"), syncId, "owner sync");
        var retired = AuthScenario.Ok(await sync.SendAsync(HttpMethod.Post, $"/api/v1/cis/{server.Value("id")}/retire", new { }, antiforgery: false, ifMatch: server.ETag));
        AuthScenario.Ok(await sync.SendAsync(HttpMethod.Post, $"/api/v1/cis/{server.Value("id")}/restore", new { }, antiforgery: false, ifMatch: retired.ETag));
        foreach (var action in new[] { "ci.created", "ci.retired", "ci.restored" })
        {
            Assert.Contains($"|Token|{syncId:D}|", await LastAsync(scenario, action), StringComparison.Ordinal);
        }

        // relationships:write adds, changes and ends relationships, and relationships:read reads them and the graph.
        var added = await loader.SendAsync(HttpMethod.Post, "/api/v1/relationships", new { type = "runs_on", from = vm, to = host }, antiforgery: false);
        Assert.True(added.Status == HttpStatusCode.Created, added.ToString());
        AssertToken(added.Body.GetProperty("changedBy"), loaderId, "relationship loader");
        var relationship = added.Value("id");
        AssertToken(AuthScenario.Ok(await loader.GetAsync($"/api/v1/relationships/{relationship}")).Body.GetProperty("changedBy"), loaderId, "relationship loader");
        var tab = AuthScenario.Ok(await loader.GetAsync($"/api/v1/cis/{vm}/relationships")).Body;
        AssertToken(tab.GetProperty("dependencies").GetProperty("items")[0].GetProperty("changedBy"), loaderId, "relationship loader");
        AuthScenario.Ok(await loader.GetAsync($"/api/v1/cis/{vm}/redundancy-groups"));
        AuthScenario.Ok(await loader.GetAsync($"/api/v1/graph?ci={vm}"));
        var regrouped = AuthScenario.Ok(await loader.SendAsync(HttpMethod.Put, $"/api/v1/relationships/{relationship}", new { redundancyGroup = "g1" }, antiforgery: false,
            ifMatch: added.ETag));
        Assert.Equal(HttpStatusCode.NoContent,
            (await loader.SendAsync(HttpMethod.Delete, $"/api/v1/relationships/{relationship}", antiforgery: false, ifMatch: regrouped.ETag)).Status);
        var entries = AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}/history")).Body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["relationshipEnded", "relationshipChanged", "relationshipAdded", "changed", "created"], entries.Select(i => i.Value("kind")));
        Assert.All(entries.Take(3), e => AssertToken(e.GetProperty("by"), loaderId, "relationship loader"));
        foreach (var action in new[] { "relationship.added", "relationship.changed", "relationship.deleted" })
        {
            Assert.Contains($"|Token|{loaderId:D}|", await LastAsync(scenario, action), StringComparison.Ordinal);
        }

        // The audit log names the token as actor, filters by it (screen 18's "Open in audit log") and exports it so.
        var byToken = AuthScenario.Ok(await admin.GetAsync($"/api/v1/audit?actor=token:{syncId:D}")).Body.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(["ci.restored", "ci.retired", "ci.created", "ci.changed", "token.used"], byToken.Select(e => e.Value("action")));
        Assert.All(byToken, e => Assert.Equal(("Token", syncId, "owner sync"),
            (e.GetProperty("actor").Value("type"), e.GetProperty("actor").GetProperty("id").GetGuid(), e.GetProperty("actor").Value("name"))));
        Assert.Equal(("ApiToken", "owner sync"), (byToken[^1].GetProperty("target").Value("type"), byToken[^1].GetProperty("target").Value("name")));
        var export = await admin.PostAsync($"/api/v1/audit/export?actor=token:{syncId:D}");
        Assert.True(export.Status == HttpStatusCode.OK, export.ToString());
        Assert.Contains(",API token,owner sync (API token),CI changed,ci.changed,app-erp-db02 (VirtualMachine),", export.Text, StringComparison.Ordinal);
        Assert.Contains($"\"actor\":\"token:{syncId:D}\"", await LastAsync(scenario, "audit.exported"), StringComparison.Ordinal);

        // Its usage (screen 18's "View usage") gives a CI's type with the CI an action was about, for the type's icon.
        var targets = AuthScenario.Ok(await admin.GetAsync($"/api/v1/tokens/{syncId}/usage")).Body.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("target")).ToList();
        (string Type, string? CiType)[] kinds = [("Ci", "Server"), ("Ci", "Server"), ("Ci", "Server"), ("Ci", "VirtualMachine"), ("ApiToken", null)];
        Assert.Equal(kinds, targets.Select(t => (t.Value("type"), (string?)t.Value("ciType"))));
        Assert.Equal((vm, "app-erp-db02"), (targets[3].Value("id"), targets[3].Value("name")));
    }

    [Fact]
    public async Task Revoked_expired_unknown_and_malformed_tokens_are_refused_and_each_use_is_recorded_at_most_once_a_minute_and_audited_once_an_hour()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var db = scenario.Installation.Database;
        var (id, secret) = await CreateTokenAsync(admin, "owner sync", CisRead);
        var client = TokenClient(scenario, secret);
        var lastUsed = $"SELECT CONVERT(varchar(30), LastUsedAt, 126) FROM cmdb.ApiToken WHERE Id = '{id}';";

        // Concurrent requests write the last-used time once, and "API token used" once.
        var first = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.GetAsync("/api/v1/cis")));
        Assert.All(first, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        var used = Assert.Single(await scenario.AuditAsync("token.used"));
        Assert.StartsWith($"{id}|Token|{id}|", used, StringComparison.Ordinal);
        var firstUse = await sql.AdminScalarAsync<string>(db, lastUsed);
        AuthScenario.Ok(await client.GetAsync("/api/v1/types"));
        Assert.Equal(firstUse, await sql.AdminScalarAsync<string>(db, lastUsed));

        // A minute on, the time moves and nothing is audited; an hour on, its use is audited again.
        await sql.AsAdminAsync(db, $"UPDATE cmdb.ApiToken SET LastUsedAt = DATEADD(minute, -2, LastUsedAt), UseRecordedAt = DATEADD(minute, -30, UseRecordedAt) WHERE Id = '{id}';");
        AuthScenario.Ok(await client.GetAsync("/api/v1/cis"));
        Assert.True(string.CompareOrdinal(await sql.AdminScalarAsync<string>(db, lastUsed), firstUse) > 0);
        Assert.Single(await scenario.AuditAsync("token.used"));
        await sql.AsAdminAsync(db, $"UPDATE cmdb.ApiToken SET LastUsedAt = DATEADD(minute, -2, LastUsedAt), UseRecordedAt = DATEADD(minute, -61, UseRecordedAt) WHERE Id = '{id}';");
        AuthScenario.Ok(await client.GetAsync("/api/v1/cis"));
        Assert.Equal(2, (await scenario.AuditAsync("token.used")).Count);
        Assert.NotEqual(JsonValueKind.Null, Token(AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens")), id).GetProperty("lastUsedAt").ValueKind);

        // Its usage: its latest entries as actor, newest first, with their labels and targets.
        var usage = AuthScenario.Ok(await admin.GetAsync($"/api/v1/tokens/{id}/usage")).Body;
        Assert.Equal(("owner sync", "active"), (usage.GetProperty("token").Value("name"), usage.GetProperty("token").Value("status")));
        var entries = usage.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        Assert.True(entries[0].GetProperty("id").GetInt64() > entries[1].GetProperty("id").GetInt64());
        Assert.All(entries, e => Assert.Equal(("token.used", "API token used", "Succeeded", "ApiToken", id, "owner sync"),
            (e.Value("action"), e.Value("label"), e.Value("outcome"), e.GetProperty("target").Value("type"), e.GetProperty("target").GetProperty("id").GetGuid(),
                e.GetProperty("target").Value("name"))));

        // Revoked: refused with the next request, with the 401 a session gets and RFC 6750's header.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/tokens/{id}/revoke")).Status);
        var refused = await client.GetAsync("/api/v1/cis");
        AssertUnauthorized(refused);
        Assert.Equal("Bearer error=\"invalid_token\"", refused.Headers["WWW-Authenticate"]);
        var refusedCsv = await TokenClient(scenario, secret, "text/csv").GetAsync("/api/v1/cis");
        AssertUnauthorized(refusedCsv);
        Assert.Equal("Bearer error=\"invalid_token\"", refusedCsv.Headers["WWW-Authenticate"]);
        var revoked = Token(AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens")), id);
        Assert.Equal(("revoked", adminPerson.Id), (revoked.Value("status"), revoked.GetProperty("revokedBy").GetProperty("id").GetGuid()));
        Assert.NotEqual(JsonValueKind.Null, revoked.GetProperty("revokedAt").ValueKind);
        var again = await admin.PostAsync($"/api/v1/tokens/{id}/revoke");
        Assert.Equal((HttpStatusCode.Conflict, "not-active"), (again.Status, again.Code));
        var none = await admin.PostAsync($"/api/v1/tokens/{Guid.CreateVersion7()}/revoke");
        Assert.Equal((HttpStatusCode.NotFound, "not-found"), (none.Status, none.Code));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/tokens/{Guid.CreateVersion7()}/usage")).Status);
        var revocation = Assert.Single(await scenario.AuditAsync("token.revoked"));
        Assert.Equal($"{id}|User|{adminPerson.Id:D}|{{\"name\":\"owner sync\",\"lastFour\":\"{secret[^4..]}\"}}", revocation);

        // Expired, by the database's clock: refused, listed so, and not revoked again.
        var (expiredId, expiredSecret) = await CreateTokenAsync(admin, "reporting read", CisRead);
        AuthScenario.Ok(await TokenClient(scenario, expiredSecret).GetAsync("/api/v1/cis"));
        await sql.AsAdminAsync(db, $"UPDATE cmdb.ApiToken SET ExpiresAt = DATEADD(second, -1, SYSUTCDATETIME()) WHERE Id = '{expiredId}';");
        AssertUnauthorized(await TokenClient(scenario, expiredSecret).GetAsync("/api/v1/cis"));
        Assert.Equal("expired", Token(AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens")), expiredId).Value("status"));
        Assert.Equal("not-active", (await admin.PostAsync($"/api/v1/tokens/{expiredId}/revoke")).Code);

        // Unknown and malformed tokens: 401, and nothing recorded for them.
        var audited = (await scenario.AuditAsync("token.used")).Count;
        AssertUnauthorized(await TokenClient(scenario, "sxt_" + new string('7', 43)).GetAsync("/api/v1/cis"));
        AssertUnauthorized(await TokenClient(scenario, secret[..^1]).GetAsync("/api/v1/cis"));
        AssertUnauthorized(await TokenClient(scenario, secret.ToUpperInvariant()).GetAsync("/api/v1/cis"));
        Assert.Equal(audited, (await scenario.AuditAsync("token.used")).Count);
    }

    [Fact]
    public async Task A_use_that_cannot_be_recorded_never_fails_the_request_and_leaves_nothing_half_written()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, _) = await scenario.SetUpAsync();
        var db = scenario.Installation.Database;
        var (id, secret) = await CreateTokenAsync(admin, "owner sync", CisRead);
        var lastUsed = $"SELECT CONCAT(CONVERT(varchar(30), LastUsedAt, 126), '|', CONVERT(varchar(30), UseRecordedAt, 126)) FROM cmdb.ApiToken WHERE Id = '{id}';";

        await sql.AsAdminAsync(db, "DENY INSERT ON OBJECT::cmdb.AuditLog TO goldmark_runtime;");
        AuthScenario.Ok(await TokenClient(scenario, secret).GetAsync("/api/v1/cis"));
        Assert.Contains(scenario.App.Logs.Events, e => GoldmarkApp.IsEvent(e, 5001));
        Assert.Equal("|", await sql.AdminScalarAsync<string>(db, lastUsed)); // the time and the entry are one transaction
        Assert.Empty(await scenario.AuditAsync("token.used"));

        await sql.AsAdminAsync(db, "REVOKE INSERT ON OBJECT::cmdb.AuditLog FROM goldmark_runtime;");
        AuthScenario.Ok(await TokenClient(scenario, secret).GetAsync("/api/v1/cis"));
        Assert.Single(await scenario.AuditAsync("token.used"));
        Assert.NotEqual("|", await sql.AdminScalarAsync<string>(db, lastUsed));
    }

    [Fact]
    public async Task A_token_request_whose_connection_breaks_while_its_use_is_recorded_still_gets_its_answer()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, _) = await scenario.SetUpAsync();
        var db = scenario.Installation.Database;
        var vm = (await CreateAsync(admin, new { type = "VirtualMachine", name = "app-erp-db01" })).Value("id");
        var (syncId, syncSecret) = await CreateTokenAsync(admin, "owner sync", CisReadWrite);
        var script = TokenClient(scenario, syncSecret);
        var current = AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}"));
        var lastUsed = $"SELECT COUNT(*) FROM cmdb.ApiToken WHERE Id = '{syncId}' AND LastUsedAt IS NOT NULL;";

        // Another session holds the token's row, so the request waits where it records the use; then its session is
        // killed there, which breaks the request's connection (issue #93).
        await using var other = await sql.OpenAsync(SqlServerFixture.AdminUser, sql.AdminPassword, db);
        await using var transaction = (SqlTransaction)await other.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var holder = await ExecuteAsync<short>(other, transaction, "SELECT @@SPID;");
        await ExecuteAsync<bool>(other, transaction, $"SELECT CAST(COUNT(*) AS bit) FROM cmdb.ApiToken WITH (UPDLOCK, HOLDLOCK) WHERE Id = '{syncId}';");
        var saving = script.SendAsync(HttpMethod.Put, $"/api/v1/cis/{vm}", new { name = "app-erp-db02", attributes = new { } }, antiforgery: false,
            ifMatch: current.ETag);
        short waiting;
        for (var wait = 0; (waiting = await sql.AdminScalarAsync<short>(db, $"SELECT ISNULL(MAX(session_id), 0) FROM sys.dm_exec_requests WHERE blocking_session_id = {holder};")) == 0; wait++)
        {
            Assert.True(wait < 300, "The token's request never waited for the other session's lock.");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        await sql.AsAdminAsync(db, $"KILL {waiting};");
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        var saved = await saving;

        // The use isn't recorded, as for any failure there; the change is made, by the token, on a connection of its own.
        Assert.True(saved.Status == HttpStatusCode.OK, saved.ToString());
        AssertToken(saved.Body.GetProperty("changedBy"), syncId, "owner sync");
        Assert.Contains(scenario.App.Logs.Events, e => GoldmarkApp.IsEvent(e, 5001) || GoldmarkApp.IsEvent(e, 5002));
        Assert.Equal(0, await sql.AdminScalarAsync<int>(db, lastUsed));

        // The next request records it.
        AuthScenario.Ok(await script.GetAsync("/api/v1/cis"));
        Assert.Equal(1, await sql.AdminScalarAsync<int>(db, lastUsed));
    }

    [Fact]
    public async Task Each_tokens_requests_are_rate_limited_per_minute_with_429_and_Retry_After()
    {
        await using var scenario = await AuthScenario.StartAsync(sql, new Dictionary<string, string?> { ["Goldmark:Api:TokenRequestsPerMinute"] = "3" });
        var (admin, _) = await scenario.SetUpAsync();
        var (_, first) = await CreateTokenAsync(admin, "first", CisRead);
        var (_, second) = await CreateTokenAsync(admin, "second", CisRead);
        var client = TokenClient(scenario, first);

        for (var i = 0; i < 3; i++)
        {
            AuthScenario.Ok(await client.GetAsync("/api/v1/cis"));
        }

        var limited = await client.GetAsync("/api/v1/cis");
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate-limited"), (limited.Status, limited.Code));
        Assert.Equal("application/problem+json", limited.ContentType);
        Assert.InRange(int.Parse(limited.Headers["Retry-After"], CultureInfo.InvariantCulture), 1, 60);
        Assert.True(limited.Headers.ContainsKey("Content-Security-Policy"));
        Assert.Equal("no-store", limited.CacheControl);
        // Whatever the request accepts: a script asking for CSV gets the same 429.
        var limitedCsv = await TokenClient(scenario, first, "text/csv").GetAsync("/api/v1/cis");
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate-limited", "application/problem+json"), (limitedCsv.Status, limitedCsv.Code, limitedCsv.ContentType));
        Assert.InRange(int.Parse(limitedCsv.Headers["Retry-After"], CultureInfo.InvariantCulture), 1, 60);
        Assert.Equal(limited.Body.EnumerateObject().Select(p => p.Name), limitedCsv.Body.EnumerateObject().Select(p => p.Name));
        // A refused request counts too.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/v1/users")).Status);

        // Each token has its own budget; a session has none.
        var other = TokenClient(scenario, second);
        for (var i = 0; i < 3; i++)
        {
            AuthScenario.Ok(await other.GetAsync("/api/v1/cis"));
        }

        for (var i = 0; i < 5; i++)
        {
            AuthScenario.Ok(await admin.GetAsync("/api/v1/cis"));
        }
    }

    [Fact]
    public async Task A_request_with_a_session_cookie_and_a_token_is_the_tokens_alone()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var vm = (await CreateAsync(admin, new { type = "VirtualMachine", name = "app-erp-db01" })).Value("id");
        var (syncId, syncSecret) = await CreateTokenAsync(admin, "owner sync", CisReadWrite);

        // The Admin's browser session and the token: the token acts, needing no anti-forgery token, and reaches no Admin endpoint.
        admin.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", syncSecret);
        var read = AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}"));
        var changed = await admin.SendAsync(HttpMethod.Put, $"/api/v1/cis/{vm}", new { name = "app-erp-db02", attributes = new { } }, antiforgery: false,
            ifMatch: read.ETag);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.ToString());
        AssertToken(changed.Body.GetProperty("changedBy"), syncId, "owner sync");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/users")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(HttpMethod.Post, "/api/v1/tokens", new { name = "x", scopes = CisRead, expiresInDays = 30 },
            antiforgery: false)).Status);
        // Sign-in is no token's to use: there the token spares nothing, and the request needs the anti-forgery token as any other.
        Assert.True(ApiClient.IsAntiforgeryRefusal(await admin.SendAsync(HttpMethod.Post, "/api/v1/auth/sign-in",
            new { userName = adminPerson.UserName, password = adminPerson.Password }, antiforgery: false)));

        // A token that fails is 401 whatever session comes with it; without one, the session is as before.
        admin.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "sxt_" + new string('0', 43));
        AssertUnauthorized(await admin.GetAsync($"/api/v1/cis/{vm}"));
        admin.Http.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(adminPerson.Id.ToString("D"), AuthScenario.Ok(await admin.GetAsync("/api/v1/users")).Body.GetProperty("users")[0].Value("id"));

        // Another Authorization scheme, as a proxy's Basic or Negotiate, presents no token: the session is as before, anti-forgery too.
        admin.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "cHJveHk6c2VjcmV0");
        var current = AuthScenario.Ok(await admin.GetAsync($"/api/v1/cis/{vm}"));
        Assert.True(ApiClient.IsAntiforgeryRefusal(await admin.SendAsync(HttpMethod.Put, $"/api/v1/cis/{vm}", new { name = "app-erp-db03", attributes = new { } },
            antiforgery: false, ifMatch: current.ETag)));
        AuthScenario.Ok(await admin.PutAsync($"/api/v1/cis/{vm}", new { name = "app-erp-db03", attributes = new { } }, current.ETag));
        admin.Http.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(
        [
            $"{vm}|Token|{syncId:D}|{{\"type\":\"VirtualMachine\",\"name\":\"app-erp-db02\",\"fields\":[\"Name\"]}}",
            $"{vm}|User|{adminPerson.Id:D}|{{\"type\":\"VirtualMachine\",\"name\":\"app-erp-db03\",\"fields\":[\"Name\"]}}",
        ], await scenario.AuditAsync("ci.changed"));
    }

    [Fact]
    public async Task Another_systems_bearer_token_as_a_sign_on_proxy_adds_leaves_every_request_to_its_session()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var vm = (await CreateAsync(admin, new { type = "VirtualMachine", name = "app-erp-db01" })).Value("id");
        var proxys = new AuthenticationHeaderValue("Bearer", "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJwYXQuYWRtaW4ifQ.c2lnbmF0dXJl");

        // The proxy puts its token on every request: both sign-in steps work, and the session reads as ever (DEC-048 item 15).
        var proxied = scenario.App.Client();
        proxied.Http.DefaultRequestHeaders.Authorization = proxys;
        Assert.Equal("two-factor", AuthScenario.Ok(await proxied.PostAsync("/api/v1/auth/sign-in",
            new { userName = adminPerson.UserName, password = adminPerson.Password })).Value("next"));
        AuthScenario.Ok(await proxied.PostAsync("/api/v1/auth/sign-in/two-factor", new { code = await adminPerson.Authenticator.NextCodeAsync() }));
        Assert.Equal(adminPerson.Id.ToString("D"), AuthScenario.Ok(await proxied.GetAsync("/api/v1/users")).Body.GetProperty("users")[0].Value("id"));

        // It is a session's request, so a change needs the anti-forgery token, and is the person's.
        var current = AuthScenario.Ok(await proxied.GetAsync($"/api/v1/cis/{vm}"));
        Assert.True(ApiClient.IsAntiforgeryRefusal(await proxied.SendAsync(HttpMethod.Put, $"/api/v1/cis/{vm}", new { name = "app-erp-db02", attributes = new { } },
            antiforgery: false, ifMatch: current.ETag)));
        AuthScenario.Ok(await proxied.PutAsync($"/api/v1/cis/{vm}", new { name = "app-erp-db02", attributes = new { } }, current.ETag));
        Assert.Equal([$"{vm}|User|{adminPerson.Id:D}|{{\"type\":\"VirtualMachine\",\"name\":\"app-erp-db02\",\"fields\":[\"Name\"]}}"],
            await scenario.AuditAsync("ci.changed"));

        // With no session it is a request without credentials: 401, and no bearer challenge, since no API token was presented.
        var stranger = scenario.App.Client();
        stranger.Http.DefaultRequestHeaders.Authorization = proxys;
        var refused = await stranger.GetAsync("/api/v1/cis");
        AssertUnauthorized(refused);
        Assert.False(refused.Headers.ContainsKey("WWW-Authenticate"));

        // What starts as an API token is a token's request still, mistyped or unknown: 401 whatever session comes with it.
        foreach (var mistyped in new[] { "sxt_short", "SXT_" + new string('0', 43), "sxt_" + new string('0', 43) })
        {
            proxied.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mistyped);
            var answer = await proxied.GetAsync($"/api/v1/cis/{vm}");
            AssertUnauthorized(answer);
            Assert.Equal("Bearer error=\"invalid_token\"", answer.Headers["WWW-Authenticate"]);
        }
    }

    [Fact]
    public async Task A_token_with_cis_write_saves_part_of_a_CI_as_itself_without_an_antiforgery_token()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, _) = await scenario.SetUpAsync();
        var vm = await CreateAsync(admin, new { type = "VirtualMachine", name = "app-erp-db01" });
        var (syncId, syncSecret) = await CreateTokenAsync(admin, "owner sync", CisReadWrite);
        var (_, readerSecret) = await CreateTokenAsync(admin, "reporting read", CisRead);
        var path = $"/api/v1/cis/{vm.Value("id")}";
        var etag = $"\"{vm.Value("eTag")}\"";

        Assert.Equal(HttpStatusCode.Forbidden, (await TokenClient(scenario, readerSecret).PatchAsync(path, """{"name":"app-erp-db02"}""", etag, antiforgery: false)).Status);
        var patched = await TokenClient(scenario, syncSecret).PatchAsync(path, """{"name":"app-erp-db02"}""", etag, antiforgery: false);

        Assert.True(patched.Status == HttpStatusCode.OK, patched.ToString());
        AssertToken(patched.Body.GetProperty("changedBy"), syncId, "owner sync");
        Assert.Equal($"token:{syncId:D}", await sql.AdminScalarAsync<string>(scenario.Installation.Database,
            $"SELECT ChangedBy FROM cmdb.Ci WHERE Id = '{vm.Value("id")}';"));
        Assert.Equal([$"{vm.Value("id")}|Token|{syncId:D}|{{\"type\":\"VirtualMachine\",\"name\":\"app-erp-db02\",\"fields\":[\"Name\"]}}"],
            await scenario.AuditAsync("ci.changed"));
    }

    [Fact]
    public async Task Disabling_an_account_revokes_every_active_token_it_created_in_the_same_step_each_audited_with_the_reason()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var (sam, samPerson) = await SecondAdminAsync(scenario, admin);
        var db = scenario.Installation.Database;
        var (syncId, syncSecret) = await CreateTokenAsync(sam, "owner sync", CisRead);
        var (exportId, exportSecret) = await CreateTokenAsync(sam, "nightly export", CisRead);
        var (byHandId, _) = await CreateTokenAsync(sam, "old loader", CisRead);
        var (expiredId, _) = await CreateTokenAsync(sam, "reporting read", CisRead);
        var (ownId, ownSecret) = await CreateTokenAsync(admin, "pat's export", CisRead);
        Assert.Equal(HttpStatusCode.NoContent, (await sam.PostAsync($"/api/v1/tokens/{byHandId}/revoke")).Status);
        await sql.AsAdminAsync(db, $"UPDATE cmdb.ApiToken SET ExpiresAt = DATEADD(second, -1, SYSUTCDATETIME()) WHERE Id = '{expiredId}';");
        var disable = $"/api/v1/users/{samPerson.Id:D}/disable";

        // A lock ends Sam's sessions and stops the sign-in, not the tokens Sam created (DEC-048 item 16): unlocked, all is as it was.
        AuthScenario.Ok(await admin.PostAsync($"/api/v1/users/{samPerson.Id:D}/lock"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await sam.GetAsync("/api/v1/tokens")).Status);
        AuthScenario.Ok(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        AuthScenario.Ok(await admin.PostAsync($"/api/v1/users/{samPerson.Id:D}/unlock"));
        Assert.Single(await scenario.AuditAsync("token.revoked"));

        // One transaction: when the tokens can't be revoked, the account isn't disabled either.
        await sql.AsAdminAsync(db, "DENY UPDATE ON OBJECT::cmdb.ApiToken TO goldmark_runtime;");
        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.PostAsync(disable)).Status);
        await sql.AsAdminAsync(db, "REVOKE UPDATE ON OBJECT::cmdb.ApiToken FROM goldmark_runtime;");
        Assert.Equal("active", AuthScenario.Ok(await admin.GetAsync($"/api/v1/users/{samPerson.Id:D}")).Body.GetProperty("account").Value("state"));
        AuthScenario.Ok(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        Assert.Empty(await scenario.AuditAsync("user.disabled"));

        AuthScenario.Ok(await admin.PostAsync(disable));

        // Sam's active tokens stop working with their next request; the one revoked by hand and the expired one stay as
        // they were, and Pat's own token goes on.
        AssertUnauthorized(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        AssertUnauthorized(await TokenClient(scenario, exportSecret).GetAsync("/api/v1/cis"));
        AuthScenario.Ok(await TokenClient(scenario, ownSecret).GetAsync("/api/v1/cis"));
        var list = AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens"));
        Assert.All(new[] { syncId, exportId }, id => AssertRevokedBy(Token(list, id), adminPerson.Id));
        AssertRevokedBy(Token(list, byHandId), samPerson.Id);
        Assert.Equal(("expired", JsonValueKind.Null), (Token(list, expiredId).Value("status"), Token(list, expiredId).GetProperty("revokedBy").ValueKind));
        Assert.Equal("active", Token(list, ownId).Value("status"));

        // One "API token revoked" for each, by Pat, with the reason, after "Account disabled".
        Assert.Equal(
        [
            $"{syncId}|User|{adminPerson.Id:D}|{{\"name\":\"owner sync\",\"lastFour\":\"{syncSecret[^4..]}\",\"reason\":\"creator-disabled\"}}",
            $"{exportId}|User|{adminPerson.Id:D}|{{\"name\":\"nightly export\",\"lastFour\":\"{exportSecret[^4..]}\",\"reason\":\"creator-disabled\"}}",
        ], (await scenario.AuditAsync("token.revoked")).Skip(1));
        Assert.Equal("user.disabled,token.revoked,token.revoked", await sql.AdminScalarAsync<string>(db, """
            SELECT STRING_AGG(Action, ',') WITHIN GROUP (ORDER BY Id) FROM cmdb.AuditLog
            WHERE Action IN ('user.disabled', 'token.revoked') AND Id >= (SELECT Id FROM cmdb.AuditLog WHERE Action = 'user.disabled');
            """));

        // Enabled again, the account gets none of them back: a script needs a new token.
        AuthScenario.Ok(await admin.PostAsync($"/api/v1/users/{samPerson.Id:D}/enable"));
        AssertUnauthorized(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        Assert.Equal(3, (await scenario.AuditAsync("token.revoked")).Count);
    }

    [Fact]
    public async Task Taking_Admin_from_an_account_revokes_every_active_token_it_created_and_another_role_change_revokes_none()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var (sam, samPerson) = await SecondAdminAsync(scenario, admin);
        var db = scenario.Installation.Database;
        var (syncId, syncSecret) = await CreateTokenAsync(sam, "owner sync", CisReadWrite);
        var (exportId, exportSecret) = await CreateTokenAsync(sam, "nightly export", CisRead);
        var roles = $"/api/v1/users/{samPerson.Id:D}/roles";

        // A change that keeps Admin revokes nothing.
        AuthScenario.Ok(await admin.PutAsync(roles, new { roles = AdminEditorAuditor }, await UserETagAsync(admin, samPerson)));
        AuthScenario.Ok(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        Assert.Empty(await scenario.AuditAsync("token.revoked"));

        // One transaction: when the tokens can't be revoked, Admin stays.
        await sql.AsAdminAsync(db, "DENY UPDATE ON OBJECT::cmdb.ApiToken TO goldmark_runtime;");
        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.PutAsync(roles, new { roles = EditorOnly }, await UserETagAsync(admin, samPerson))).Status);
        await sql.AsAdminAsync(db, "REVOKE UPDATE ON OBJECT::cmdb.ApiToken FROM goldmark_runtime;");
        Assert.Contains("Admin", AuthScenario.Strings(AuthScenario.Ok(await admin.GetAsync($"/api/v1/users/{samPerson.Id:D}")).Body.GetProperty("roles")));

        AuthScenario.Ok(await admin.PutAsync(roles, new { roles = EditorOnly }, await UserETagAsync(admin, samPerson)));

        AssertUnauthorized(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        AssertUnauthorized(await TokenClient(scenario, exportSecret).GetAsync("/api/v1/cis"));
        var list = AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens"));
        Assert.All(new[] { syncId, exportId }, id => AssertRevokedBy(Token(list, id), adminPerson.Id));
        Assert.Equal(
        [
            $"{syncId}|User|{adminPerson.Id:D}|{{\"name\":\"owner sync\",\"lastFour\":\"{syncSecret[^4..]}\",\"reason\":\"creator-not-admin\"}}",
            $"{exportId}|User|{adminPerson.Id:D}|{{\"name\":\"nightly export\",\"lastFour\":\"{exportSecret[^4..]}\",\"reason\":\"creator-not-admin\"}}",
        ], await scenario.AuditAsync("token.revoked"));

        // Admin given back brings none of them back.
        AuthScenario.Ok(await admin.PutAsync(roles, new { roles = AdminAndEditor }, await UserETagAsync(admin, samPerson)));
        AssertUnauthorized(await TokenClient(scenario, syncSecret).GetAsync("/api/v1/cis"));
        Assert.Equal(2, (await scenario.AuditAsync("token.revoked")).Count);
    }

    [Fact]
    public async Task A_token_whose_creator_loses_Admin_while_the_request_runs_is_not_created()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, _) = await scenario.SetUpAsync();
        var (sam, samPerson) = await SecondAdminAsync(scenario, admin);
        var db = scenario.Installation.Database;
        var (syncId, _) = await CreateTokenAsync(sam, "owner sync", CisRead);

        // Another session holds the lock a new token's name takes, so Sam's request, authorized as an Admin's, waits there.
        await using var other = await sql.OpenAsync(SqlServerFixture.AdminUser, sql.AdminPassword, db);
        await using var transaction = (SqlTransaction)await other.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var session = await ExecuteAsync<short>(other, transaction, "SELECT @@SPID;");
        await ExecuteAsync<bool>(other, transaction, "SELECT CAST(COUNT(*) AS bit) FROM cmdb.ApiToken WITH (UPDLOCK, HOLDLOCK) WHERE NormalizedName = N'LATE TOKEN';");
        var creating = sam.PostAsync("/api/v1/tokens", new { name = "late token", scopes = CisRead, expiresInDays = 30 });
        for (var wait = 0; await sql.AdminScalarAsync<int>(db, $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {session};") == 0; wait++)
        {
            Assert.True(wait < 300, "Sam's request never waited for the other session's lock.");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        // Meanwhile Pat takes Admin from Sam, which revokes Sam's tokens; then the lock goes, and Sam's request is refused.
        AuthScenario.Ok(await admin.PutAsync($"/api/v1/users/{samPerson.Id:D}/roles", new { roles = EditorOnly }, await UserETagAsync(admin, samPerson)));
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        var created = await creating;

        Assert.True(created.Status == HttpStatusCode.Forbidden, created.ToString());
        Assert.Equal(0, await sql.AdminScalarAsync<int>(db, "SELECT COUNT(*) FROM cmdb.ApiToken WHERE NormalizedName = N'LATE TOKEN';"));
        Assert.Single(await scenario.AuditAsync("token.created"));
        Assert.Equal("revoked", Token(AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens")), syncId).Value("status"));
    }

    /// <summary>
    /// Pat takes Admin from Sam, who keeps Editor, in a transaction that takes its locks as UserEndpoints does: Sam's account and
    /// roles read, the enabled Admins counted under update locks, the Admin role deleted, then the account row updated by
    /// Identity. Sam's new token checks its creator between two of those steps, after the count or after the delete; either
    /// way it waits for the change rather than deadlocking with it (DEC-048 item 8), and is refused.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_created_while_its_creator_loses_Admin_waits_for_that_change_and_is_refused(bool roleDeletedFirst)
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, _) = await scenario.SetUpAsync();
        var (sam, samPerson) = await SecondAdminAsync(scenario, admin);
        var db = scenario.Installation.Database;
        var cancel = TestContext.Current.CancellationToken;
        var deleteAdmin = $"DELETE FROM cmdb.UserRole WHERE UserId = '{samPerson.Id}' AND Role = 'Admin'; SELECT @@ROWCOUNT;";

        // Another session holds the lock a new token's name takes, so Sam's request, authorized as an Admin's, waits there.
        await using var gate = await sql.OpenAsync(SqlServerFixture.AdminUser, sql.AdminPassword, db);
        await using var gated = (SqlTransaction)await gate.BeginTransactionAsync(cancel);
        var gateSession = await ExecuteAsync<short>(gate, gated, "SELECT @@SPID;");
        await ExecuteAsync<bool>(gate, gated, "SELECT CAST(COUNT(*) AS bit) FROM cmdb.ApiToken WITH (UPDLOCK, HOLDLOCK) WHERE NormalizedName = N'LATE TOKEN';");
        var creating = sam.PostAsync("/api/v1/tokens", new { name = "late token", scopes = CisRead, expiresInDays = 30 });
        await WaitUntilBlockedAsync(db, gateSession, "Sam's request never waited for the name's lock.");

        await using var change = await sql.OpenAsync(SqlServerFixture.AdminUser, sql.AdminPassword, db);
        await using var changing = (SqlTransaction)await change.BeginTransactionAsync(IsolationLevel.Serializable, cancel);
        var changeSession = await ExecuteAsync<short>(change, changing, "SELECT @@SPID;");
        Assert.Equal(2, await ExecuteAsync<int>(change, changing, $"""
            DECLARE @id uniqueidentifier, @roles nvarchar(200);
            SELECT @id = Id FROM cmdb.UserAccount WHERE Id = '{samPerson.Id}';
            SELECT @roles = STRING_AGG(Role, ',') FROM cmdb.UserRole WHERE UserId = '{samPerson.Id}';
            SELECT COUNT(*) FROM cmdb.UserRole AS r WITH (UPDLOCK, HOLDLOCK) JOIN cmdb.UserAccount AS u WITH (UPDLOCK, HOLDLOCK) ON u.Id = r.UserId
            WHERE r.Role = 'Admin' AND u.IsDisabled = 0 AND u.PasswordHash IS NOT NULL;
            """));
        if (roleDeletedFirst)
        {
            Assert.Equal(1, await ExecuteAsync<int>(change, changing, deleteAdmin));
        }

        // The name's lock goes: Sam's request checks its creator while the change is half done, and waits for the change.
        await gated.CommitAsync(cancel);
        await WaitUntilBlockedAsync(db, changeSession, "Sam's request never waited for the change.");

        // The change goes on to its end and commits; Sam's request then finds Sam no longer an Admin.
        if (!roleDeletedFirst)
        {
            Assert.Equal(1, await ExecuteAsync<int>(change, changing, deleteAdmin));
        }

        await ExecuteAsync<int?>(change, changing, $"UPDATE cmdb.UserAccount SET ConcurrencyStamp = CONVERT(nvarchar(36), NEWID()) WHERE Id = '{samPerson.Id}';");
        await changing.CommitAsync(cancel);
        var created = await creating;

        Assert.True(created.Status == HttpStatusCode.Forbidden, created.ToString());
        Assert.Equal(0, await sql.AdminScalarAsync<int>(db, "SELECT COUNT(*) FROM cmdb.ApiToken WHERE NormalizedName = N'LATE TOKEN';"));
        Assert.Empty(await scenario.AuditAsync("token.created"));
    }

    /// <summary>
    /// Pat revokes Sam's token by hand while another Admin disables Sam, whose transaction takes its locks as UserEndpoints does: Sam's
    /// account and roles read, the enabled Admins counted under update locks, the account row updated, then Sam's tokens revoked. When
    /// the disable has updated the account first, the revocation waits for it and then finds the token revoked already (409
    /// <c>not-active</c>), instead of holding the token's row while it reads the account and deadlocking with the disable (DEC-048 item 8).
    /// When the revocation has the token's row first (held at its audit entry by a table lock), the disable's count waits for it, and the
    /// revocation succeeds. The disable's session has the higher deadlock priority, so a deadlock would show as the revocation's 500.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revoking_a_token_by_hand_while_its_creator_is_disabled_queues_with_the_disable_and_does_not_deadlock(bool disableFirst)
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, adminPerson) = await scenario.SetUpAsync();
        var (sam, samPerson) = await SecondAdminAsync(scenario, admin);
        var db = scenario.Installation.Database;
        var cancel = TestContext.Current.CancellationToken;
        var (tokenId, _) = await CreateTokenAsync(sam, "owner sync", CisRead);
        var revokePath = $"/api/v1/tokens/{tokenId}/revoke";
        var countEnabledAdmins = """
            SELECT COUNT(*) FROM cmdb.UserRole AS r WITH (UPDLOCK, HOLDLOCK) JOIN cmdb.UserAccount AS u WITH (UPDLOCK, HOLDLOCK) ON u.Id = r.UserId
            WHERE r.Role = 'Admin' AND u.IsDisabled = 0 AND u.PasswordHash IS NOT NULL;
            """;
        var disableAccount = $"UPDATE cmdb.UserAccount SET IsDisabled = 1, ConcurrencyStamp = CONVERT(nvarchar(36), NEWID()) WHERE Id = '{samPerson.Id}'; SELECT @@ROWCOUNT;";
        var revokeCreated = $"""
            UPDATE cmdb.ApiToken SET RevokedAt = SYSUTCDATETIME(), RevokedBy = '{adminPerson.Id}'
            WHERE CreatedBy = '{samPerson.Id}' AND RevokedAt IS NULL AND ExpiresAt > SYSUTCDATETIME();
            SELECT @@ROWCOUNT;
            """;

        await using var change = await sql.OpenAsync(SqlServerFixture.AdminUser, sql.AdminPassword, db);
        await using var changing = (SqlTransaction)await change.BeginTransactionAsync(IsolationLevel.Serializable, cancel);
        var changeSession = await ExecuteAsync<short>(change, changing, "SELECT @@SPID;");
        await ExecuteAsync<int?>(change, changing, "SET DEADLOCK_PRIORITY HIGH;");
        Assert.NotNull(await ExecuteAsync<Guid?>(change, changing, $"SELECT Id FROM cmdb.UserAccount WHERE Id = '{samPerson.Id}';"));
        Assert.Equal(1, await ExecuteAsync<int>(change, changing, $"SELECT COUNT(*) FROM cmdb.UserRole WHERE UserId = '{samPerson.Id}' AND Role = 'Admin';"));
        Response revoked;
        if (disableFirst)
        {
            Assert.Equal(2, await ExecuteAsync<int>(change, changing, countEnabledAdmins));
            Assert.Equal(1, await ExecuteAsync<int>(change, changing, disableAccount));

            // The revocation reaches Sam's account while the disable holds it, and waits there.
            var revoking = admin.PostAsync(revokePath);
            await WaitUntilBlockedAsync(db, changeSession, "The revocation never waited for the disable.");
            Assert.Equal(1, await ExecuteAsync<int>(change, changing, revokeCreated));
            await changing.CommitAsync(cancel);
            revoked = await revoking;

            Assert.True(revoked.Status == HttpStatusCode.Conflict && revoked.Code == "not-active", revoked.ToString());
            Assert.Empty(await scenario.AuditAsync("token.revoked"));
        }
        else
        {
            // Another session holds the audit log, so the revocation waits at its audit entry with the token's row updated.
            await using var gate = await sql.OpenAsync(SqlServerFixture.AdminUser, sql.AdminPassword, db);
            await using var gated = (SqlTransaction)await gate.BeginTransactionAsync(cancel);
            var gateSession = await ExecuteAsync<short>(gate, gated, "SELECT @@SPID;");
            await ExecuteAsync<int>(gate, gated, "SELECT COUNT(*) FROM cmdb.AuditLog WITH (TABLOCKX, HOLDLOCK);");
            var revoking = admin.PostAsync(revokePath);
            await WaitUntilBlockedAsync(db, gateSession, "The revocation never waited for the audit log.");

            // The disable's count meets what the revocation holds, and waits for it.
            var counting = ExecuteAsync<int>(change, changing, countEnabledAdmins);
            for (var wait = 0; await sql.AdminScalarAsync<int>(db, $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {changeSession} AND blocking_session_id <> 0;") == 0; wait++)
            {
                Assert.True(wait < 300, "The disable never waited for the revocation.");
                await Task.Delay(100, cancel);
            }

            await gated.CommitAsync(cancel);
            revoked = await revoking;
            Assert.Equal(2, await counting);
            Assert.Equal(1, await ExecuteAsync<int>(change, changing, disableAccount));
            Assert.Equal(0, await ExecuteAsync<int>(change, changing, revokeCreated));
            await changing.CommitAsync(cancel);

            Assert.True(revoked.Status == HttpStatusCode.NoContent, revoked.ToString());
            Assert.Single(await scenario.AuditAsync("token.revoked"));
        }

        var list = AuthScenario.Ok(await admin.GetAsync("/api/v1/tokens"));
        AssertRevokedBy(Token(list, tokenId), adminPerson.Id);
    }

    [Fact]
    public async Task A_tokens_usage_and_the_audit_logs_actor_filter_seek_the_actor_index()
    {
        await using var scenario = await AuthScenario.StartAsync(sql);
        var (admin, _) = await scenario.SetUpAsync();
        var db = scenario.Installation.Database;
        var (id, _) = await CreateTokenAsync(admin, "owner sync", CisRead);

        // A log of some size, so that reading one actor's entries any other way costs more: 20,000 entries by people and 30
        // by the token. From here on Query Store keeps the plan of every statement, the app's own included.
        await sql.AsAdminAsync(db, $"""
            INSERT INTO cmdb.AuditLog (ActorType, ActorId, Action, TargetType, TargetId)
            SELECT TOP (20000) 'User', LOWER(CONVERT(nvarchar(36), NEWID())), 'ci.changed', 'Ci', LOWER(CONVERT(nvarchar(36), NEWID()))
            FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            INSERT INTO cmdb.AuditLog (ActorType, ActorId, Action, TargetType, TargetId)
            SELECT TOP (30) 'Token', N'{id:D}', 'ci.changed', 'Ci', LOWER(CONVERT(nvarchar(36), NEWID())) FROM sys.all_columns;
            ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);
            ALTER DATABASE CURRENT SET QUERY_STORE CLEAR;
            """);

        Assert.Equal(ApiTokenEndpoints.UsageEntries, AuthScenario.Ok(await admin.GetAsync($"/api/v1/tokens/{id}/usage")).Body.GetProperty("entries").GetArrayLength());
        Assert.Equal(30, AuthScenario.Ok(await admin.GetAsync($"/api/v1/audit?actor=token:{id:D}")).Body.GetProperty("total").GetInt64());
        Assert.Equal(30, AuthScenario.Ok(await admin.GetAsync($"/api/v1/audit?actor=token:{id:D}&from={DateTime.UtcNow.AddDays(-7):O}"))
            .Body.GetProperty("total").GetInt64());

        // Every plan those reads got, the page's and the count's, seeks IX_AuditLog_Actor on both its keys.
        var plans = await PlansAsync(scenario, "FROM cmdb.AuditLog AS a");
        Assert.Contains(plans, p => p.Text.Contains("SELECT TOP (@take)", StringComparison.Ordinal));
        Assert.Contains(plans, p => p.Text.Contains("COUNT_BIG(*)", StringComparison.Ordinal));
        Assert.All(plans, p => Assert.True(SeeksActorIndex(p.Plan), $"No seek of IX_AuditLog_Actor in the plan of: {p.Text}"));
    }

    /// <summary>
    /// A script's client: the token in every request's Authorization header, no cookies, no anti-forgery token, and the
    /// media type it accepts when <paramref name="accept"/> names one.
    /// </summary>
    private static ApiClient TokenClient(AuthScenario scenario, string secret, string? accept = null)
    {
        var http = scenario.App.CreateDefaultClient(new Uri("https://localhost"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        if (accept is not null)
        {
            http.DefaultRequestHeaders.Accept.ParseAdd(accept);
        }

        return new ApiClient(http, new CookieContainer());
    }

    private static async Task<(Guid Id, string Secret)> CreateTokenAsync(ApiClient admin, string name, string[] scopes)
    {
        var created = await admin.PostAsync("/api/v1/tokens", new { name, scopes, expiresInDays = 90 });
        Assert.True(created.Status == HttpStatusCode.Created, created.ToString());
        return (created.Body.GetProperty("id").GetGuid(), created.Value("secret"));
    }

    private static async Task<JsonElement> CreateAsync(ApiClient client, object ci)
    {
        var response = await client.PostAsync("/api/v1/cis", ci);
        Assert.True(response.Status == HttpStatusCode.Created, response.ToString());
        return response.Body;
    }

    /// <summary>A second Admin, who creates tokens of their own: invited as an Editor, signed in once, then given Admin.</summary>
    private static async Task<(ApiClient Client, Person Person)> SecondAdminAsync(AuthScenario scenario, ApiClient admin)
    {
        var (client, person) = await scenario.InviteAndAcceptAsync(admin, "sam.rivera", "Editor");
        AuthScenario.Ok(await admin.PutAsync($"/api/v1/users/{person.Id:D}/roles", new { roles = AdminAndEditor }, await UserETagAsync(admin, person)));
        return (client, person);
    }

    private static async Task<string?> UserETagAsync(ApiClient admin, Person person) => (await admin.GetAsync($"/api/v1/users/{person.Id:D}")).ETag;

    private static void AssertRevokedBy(JsonElement token, Guid by) =>
        Assert.Equal(("revoked", by), (token.Value("status"), token.GetProperty("revokedBy").GetProperty("id").GetGuid()));

    private static async Task<T?> ExecuteAsync<T>(SqlConnection connection, SqlTransaction transaction, string text)
    {
        await using var command = new SqlCommand(text, connection, transaction);
        return (T?)await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Waits until a request of the app waits for a lock that <paramref name="session"/> holds.</summary>
    private async Task WaitUntilBlockedAsync(string db, short session, string never)
    {
        for (var wait = 0; await sql.AdminScalarAsync<int>(db, $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {session};") == 0; wait++)
        {
            Assert.True(wait < 300, never);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The statements Query Store kept whose text holds <paramref name="statement"/>, each with its plan.</summary>
    private static async Task<List<(string Text, XDocument Plan)>> PlansAsync(AuthScenario scenario, string statement)
    {
        await using var connection = await scenario.Sql.OpenAsync(SqlServerFixture.AdminUser, scenario.Sql.AdminPassword, scenario.Installation.Database);
        await using var command = new SqlCommand("""
            EXEC sys.sp_query_store_flush_db;
            SELECT t.query_sql_text, p.query_plan
            FROM sys.query_store_plan AS p
            JOIN sys.query_store_query AS q ON q.query_id = p.query_id
            JOIN sys.query_store_query_text AS t ON t.query_text_id = q.query_text_id
            WHERE CHARINDEX(@statement, t.query_sql_text) > 0;
            """, connection);
        command.Parameters.AddWithValue("@statement", statement);
        var plans = new List<(string, XDocument)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            plans.Add((reader.GetString(0), XDocument.Parse(reader.GetString(1))));
        }

        return plans;
    }

    /// <summary>Whether the plan seeks IX_AuditLog_Actor on both of its keys, the actor's type and its ID.</summary>
    private static bool SeeksActorIndex(XDocument plan)
    {
        XNamespace showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        return plan.Descendants(showplan + "RelOp").Any(op => (string?)op.Attribute("PhysicalOp") == "Index Seek"
            && op.Element(showplan + "IndexScan") is { } seek
            && seek.Elements(showplan + "Object").Any(o => (string?)o.Attribute("Index") == "[IX_AuditLog_Actor]")
            && seek.Descendants(showplan + "SeekPredicates").Descendants(showplan + "ColumnReference")
                .Select(c => (string?)c.Attribute("Column")).ToHashSet() is var keys
            && keys.Contains("ActorType") && keys.Contains("ActorId"));
    }

    private static void AssertToken(JsonElement who, Guid id, string name) =>
        Assert.Equal((id, "token", name, JsonValueKind.Null),
            (who.GetProperty("id").GetGuid(), who.Value("kind"), who.Value("name"), who.GetProperty("displayName").ValueKind));

    private static void AssertUnauthorized(Response response)
    {
        Assert.True(response.Status == HttpStatusCode.Unauthorized, response.ToString());
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.True(response.Headers.ContainsKey("Content-Security-Policy"));
        Assert.Equal("no-store", response.CacheControl);
    }

    private static async Task<string> LastAsync(AuthScenario scenario, string action) => (await scenario.AuditAsync(action))[^1];

    private static JsonElement Token(Response list, Guid id) =>
        list.Body.GetProperty("tokens").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == id);

    private static Dictionary<string, string> Errors(Response response)
    {
        Assert.True(response.Status == HttpStatusCode.BadRequest, response.ToString());
        Assert.Equal("validation", response.Code);
        return response.Body.GetProperty("errors").EnumerateObject().ToDictionary(e => e.Name, e => e.Value[0].GetString()!);
    }

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
