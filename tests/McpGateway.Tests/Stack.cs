using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpGateway.Tests;

/// <summary>
/// Talks to the running Compose stack. Adds test-only OAuth clients through Keycloak's admin API,
/// so the demo realm never ships a client that accepts the password grant.
/// </summary>
public sealed class Stack : IAsyncLifetime
{
    public const string Mcp = "http://localhost:5080/mcp";
    private const string Keycloak = "http://localhost:8080";

    public HttpClient Http { get; } = new();

    /// <summary>New in each run, so the test that spends a whole call limit starts from zero and hurts no other test.</summary>
    public string Flooder { get; } = $"flooder-{Guid.NewGuid():N}";

    public async ValueTask InitializeAsync()
    {
        var admin = await RequestTokenAsync("master", "admin-cli", "admin",
            Environment.GetEnvironmentVariable("KEYCLOAK_ADMIN_PASSWORD") ?? "local-only", null);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Keycloak}/admin/realms/mcp-gateway/partialImport")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", admin) },
            Content = JsonContent.Create(new
            {
                ifResourceExists = "OVERWRITE",
                clients = new object[]
                {
                    TestClient("tests", ["mcp:tools"]),
                    TestClient("tests-short-lived", ["mcp:tools"], lifespanSeconds: 1),
                    TestClient("tests-other-audience", [], audience: "http://localhost:9999/other-api"),
                },
                users = new[]
                {
                    new
                    {
                        username = Flooder, enabled = true, firstName = "F", lastName = "F", email = $"{Flooder}@example.com", emailVerified = true,
                        credentials = new[] { new { type = "password", value = Flooder, temporary = false } },
                        realmRoles = new[] { "developer" },
                    },
                },
            }),
        };
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    public Task<string> TokenAsync(string user, string client = "tests") =>
        RequestTokenAsync("mcp-gateway", client, user, user, client == "tests-other-audience" ? null : "mcp:tools");

    // Shares Http: on Windows each new connection to "localhost" loses about 2 s trying ::1 first.
    public async Task<McpClient> ConnectAsync(string token) =>
        await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(Mcp),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
        }, Http, ownsHttpClient: false));

    public async Task<CallToolResult> QueryAsync(string user, string sql, string environment = "dev", string database = "shop")
    {
        await using var client = await ConnectAsync(await TokenAsync(user));
        return await client.CallToolAsync("query_database",
            new Dictionary<string, object?> { ["environment"] = environment, ["database"] = database, ["sql"] = sql },
            cancellationToken: TestContext.Current.CancellationToken);
    }

    public async Task<CallToolResult> CallAsync(string user, string tool, Dictionary<string, object?> arguments)
    {
        await using var client = await ConnectAsync(await TokenAsync(user));
        return await client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>Runs SQL in the audit database as its administrator, which the gateway cannot do.</summary>
    public static async Task<(int ExitCode, string Output)> AuditSqlAsync(params string[] statements)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "exec", "mcp-gateway-postgres-audit-1", "psql", "-U", "postgres", "-d", "audit", "-qAt", "-v", "ON_ERROR_STOP=1" }
                     .Concat(statements.SelectMany(statement => new[] { "-c", statement })))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, (await output + await error).Trim());
    }

    public async Task<HttpResponseMessage> PostAsync(string? token, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Mcp)
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "tests", version = "1" } },
            }),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await Http.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Http.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<string> RequestTokenAsync(string realm, string client, string user, string password, string? scope)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "password", ["client_id"] = client, ["username"] = user, ["password"] = password,
        };
        if (scope is not null) form["scope"] = scope;
        using var response = await Http.PostAsync($"{Keycloak}/realms/{realm}/protocol/openid-connect/token", new FormUrlEncodedContent(form));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.IsSuccessStatusCode, $"Token request failed: {body}");
        return body.GetProperty("access_token").GetString()!;
    }

    private static object TestClient(string id, string[] scopes, int? lifespanSeconds = null, string? audience = null) => new
    {
        clientId = id,
        publicClient = true,
        standardFlowEnabled = false,
        directAccessGrantsEnabled = true,
        optionalClientScopes = scopes,
        attributes = lifespanSeconds is null
            ? new Dictionary<string, string>()
            : new() { ["access.token.lifespan"] = $"{lifespanSeconds}" },
        protocolMappers = audience is null ? [] : new object[]
        {
            new
            {
                name = "other-audience", protocol = "openid-connect", protocolMapper = "oidc-audience-mapper",
                config = new Dictionary<string, string> { ["included.custom.audience"] = audience, ["access.token.claim"] = "true" },
            },
        },
    };
}

internal static class ResultExtensions
{
    public static string Text(this CallToolResult result) =>
        string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    public static void AssertError(this CallToolResult result, string expected)
    {
        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text());
    }
}
