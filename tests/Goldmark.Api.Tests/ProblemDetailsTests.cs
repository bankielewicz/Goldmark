using System.Text.Json;
using Goldmark.Api.Tests.Infrastructure;

namespace Goldmark.Api.Tests;

/// <summary>
/// An error answer is Problem Details whatever the request's <c>Accept</c> says: an error may ignore it, and a 406 would
/// hide the real status. A script asking for CSV whose token is refused, or which is over a limit, gets the 401 or 429
/// with its headers and the body a request for JSON gets, never an empty 500; so does an unexpected error. A token's 403
/// and its own limit need a database: <c>ApiTokenTests</c>.
/// </summary>
public sealed class ProblemDetailsTests(GoldmarkFactory factory) : IClassFixture<GoldmarkFactory>
{
    private static readonly string[] NotJson = ["text/csv", "text/plain"];

    public static TheoryData<string> TokenReachable =>
        [.. EndpointInventoryTests.Inventory.Where(p => p.Value.Scope is not null).Select(p => p.Key)];

    [Theory]
    [MemberData(nameof(TokenReachable))]
    public async Task A_401_is_the_same_Problem_Details_whatever_the_request_accepts(string name)
    {
        using var client = factory.CreateClient();
        var (methods, pattern, _, _) = EndpointInventoryTests.Inventory[name];

        foreach (var method in methods.Split(','))
        {
            foreach (var authorization in new[] { null, "Bearer sxt_short" })
            {
                var json = await SendAsync(client, method, EndpointInventoryTests.Url(pattern), authorization, "application/json");
                Assert.Equal((401, "application/problem+json"), (json.Status, json.ContentType));
                Assert.Equal(authorization is null ? "" : "Bearer error=\"invalid_token\"", json.WwwAuthenticate);

                foreach (var accept in NotJson)
                {
                    Assert.Equal(json, await SendAsync(client, method, EndpointInventoryTests.Url(pattern), authorization, accept));
                }
            }
        }
    }

    [Fact]
    public async Task A_429_is_the_same_Problem_Details_with_Retry_After_whatever_the_request_accepts()
    {
        await using var limited = new GoldmarkFactory();
        limited.Settings["Goldmark:Auth:RequestsPerMinute"] = "1";
        using var client = limited.CreateClient();
        Assert.Equal(400, (await SendAsync(client, "POST", "/api/v1/auth/sign-in", null, "text/csv")).Status); // no anti-forgery token

        var json = await SendAsync(client, "POST", "/api/v1/auth/sign-in", null, "application/json");
        Assert.Equal((429, "application/problem+json", true), (json.Status, json.ContentType, json.RetryAfter));
        Assert.Contains("code=\"rate-limited\"", json.Members, StringComparison.Ordinal);

        foreach (var accept in NotJson)
        {
            Assert.Equal(json, await SendAsync(client, "POST", "/api/v1/auth/sign-in", null, accept));
        }
    }

    [Fact]
    public async Task An_unexpected_error_is_the_same_Problem_Details_whatever_the_request_accepts()
    {
        await using var throwing = new ThrowingGoldmarkFactory();
        using var client = throwing.CreateClient();

        var json = await SendAsync(client, "GET", ThrowingGoldmarkFactory.Path, null, "application/json");
        Assert.Equal((500, "application/problem+json"), (json.Status, json.ContentType));

        foreach (var accept in NotJson)
        {
            Assert.Equal(json, await SendAsync(client, "GET", ThrowingGoldmarkFactory.Path, null, accept));
        }
    }

    private static async Task<Answer> SendAsync(HttpClient client, string method, string path, string? authorization, string accept)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = EndpointInventoryTests.Json(method) };
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var members = text.Length == 0 ? "(no body)" : string.Join("; ", JsonDocument.Parse(text).RootElement.EnumerateObject()
            .Select(p => p.Name == "traceId" ? "traceId" : $"{p.Name}={p.Value.GetRawText()}"));
        return new Answer((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, string.Join(", ", response.Headers.WwwAuthenticate),
            response.Headers.RetryAfter?.Delta?.TotalSeconds is >= 1 and <= 60, response.Headers.CacheControl?.ToString(), members);
    }

    /// <summary>
    /// What a client sees of an answer: its status, content type, <c>WWW-Authenticate</c>, whether it has a <c>Retry-After</c>
    /// of 1 to 60 seconds, its <c>Cache-Control</c>, and its body's members, with their values but the per-request trace ID's.
    /// </summary>
    private sealed record Answer(int Status, string? ContentType, string WwwAuthenticate, bool RetryAfter, string? CacheControl, string Members);
}
