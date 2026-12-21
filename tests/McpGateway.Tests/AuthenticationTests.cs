using System.Net;
using System.Text.Json;

namespace McpGateway.Tests;

public sealed class AuthenticationTests(Stack stack)
{
    [Fact]
    public async Task Missing_token_is_challenged_with_resource_metadata()
    {
        using var response = await stack.PostAsync(token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        const string metadata = "http://localhost:5080/.well-known/oauth-protected-resource/mcp";
        Assert.Contains($"resource_metadata=\"{metadata}\"", response.Headers.WwwAuthenticate.ToString());

        var document = JsonDocument.Parse(await stack.Http.GetStringAsync(metadata, TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(Stack.Mcp, document.GetProperty("resource").GetString());
        Assert.Equal("http://localhost:8080/realms/mcp-gateway", document.GetProperty("authorization_servers")[0].GetString());
    }

    [Fact]
    public async Task Token_for_another_audience_is_rejected()
    {
        // Same Keycloak, same user, same signing key: only the audience differs from a token that works.
        using var accepted = await stack.PostAsync(await stack.TokenAsync("alice"));
        using var rejected = await stack.PostAsync(await stack.TokenAsync("alice", "tests-other-audience"));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public async Task Token_stops_working_once_expired()
    {
        // One-second lifetime plus the gateway's five seconds of clock skew.
        var token = await stack.TokenAsync("alice", "tests-short-lived");
        using var fresh = await stack.PostAsync(token);
        await Task.Delay(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        using var expired = await stack.PostAsync(token);

        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task Tampered_token_is_rejected()
    {
        var parts = (await stack.TokenAsync("alice")).Split('.');
        var claims = Convert.FromBase64String(parts[1].Replace('-', '+').Replace('_', '/').PadRight((parts[1].Length + 3) / 4 * 4, '='));
        var forged = System.Text.Encoding.UTF8.GetString(claims).Replace("alice", "admin");
        parts[1] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(forged)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        using var response = await stack.PostAsync(string.Join('.', parts));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Foreign_origin_is_rejected_even_with_a_valid_token()
    {
        using var response = await stack.PostAsync(await stack.TokenAsync("alice"), origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
