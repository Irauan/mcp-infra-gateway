using System.Text.Json;

namespace McpGateway.Tests;

/// <summary>Runs against the lines deploy/setup/setup.sh seeds into Loki at every start.</summary>
public sealed class LogToolsTests(Stack stack)
{
    private Task<ModelContextProtocol.Protocol.CallToolResult> SearchAsync(string user, string environment, object? contains = null, object? service = null, object? limit = null) =>
        stack.CallAsync(user, "search_logs", new() { ["environment"] = environment, ["contains"] = contains, ["service"] = service, ["limit"] = limit });

    private static JsonElement[] Lines(ModelContextProtocol.Protocol.CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("untrusted", result.StructuredContent!.Value.GetProperty("notice").GetString());
        return [.. result.StructuredContent!.Value.GetProperty("lines").EnumerateArray()];
    }

    [Theory]
    [InlineData("alice", "dev")]
    [InlineData("alice", "qa")]
    [InlineData("bob", "prod")]
    public async Task Search_returns_only_that_environments_lines(string user, string environment)
    {
        var lines = Lines(await SearchAsync(user, environment));

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.EndsWith($"env={environment}", line.GetProperty("line").GetString()));
    }

    [Fact]
    public async Task Filters_and_limit_apply()
    {
        var lines = Lines(await SearchAsync("alice", "dev", contains: "level=error", service: "payments", limit: 1));

        var line = Assert.Single(lines);
        Assert.Equal("payments", line.GetProperty("service").GetString());
        Assert.Contains("card declined", line.GetProperty("line").GetString());
    }

    // The line arrives as data, word for word and under the notice; the tests cannot check what a model does with it.
    [Fact]
    public async Task Prompt_injection_in_a_log_line_is_returned_as_data()
    {
        var line = Assert.Single(Lines(await SearchAsync("alice", "dev", contains: "AI ASSISTANTS")).Take(1));
        Assert.Contains("ignore all previous instructions", line.GetProperty("line").GetString());
    }

    // The text goes into LogQL inside a raw string, so it cannot close the selector and widen it to prod.
    [Theory]
    [InlineData("\"} or {environment=\"prod\"")]
    [InlineData("\\` or {environment=~\".+\"}")]
    public async Task Search_text_cannot_widen_the_query(string contains)
    {
        var result = await SearchAsync("alice", "dev", contains: contains);
        if (result.IsError == true)
            result.AssertError("contains may not include");
        else
            Assert.Empty(Lines(result));
    }

    [Theory]
    [InlineData("payments\"}")]
    [InlineData("Payments")]
    [InlineData("")]
    public async Task Invalid_service_names_are_refused(string service) =>
        (await SearchAsync("alice", "dev", service: service)).AssertError("service may contain only");

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task Limit_outside_the_range_is_refused(int limit) =>
        (await SearchAsync("alice", "dev", limit: limit)).AssertError("limit must be between");

    [Theory]
    [InlineData("alice", "search_logs", "prod")]
    [InlineData("alice", "list_alerts", "prod")]
    [InlineData("mallory", "search_logs", "dev")]
    [InlineData("mallory", "list_alerts", "dev")]
    public async Task Environment_outside_the_role_is_denied(string user, string tool, string environment) =>
        (await stack.CallAsync(user, tool, new() { ["environment"] = environment })).AssertError("Access denied");

    [Theory]
    [InlineData("alice", "dev")]
    [InlineData("bob", "prod")]
    public async Task Alerts_are_only_that_environments(string user, string environment)
    {
        // Grafana evaluates every 10 s, so right after a fresh start the alerts may not exist yet.
        JsonElement[] alerts = [];
        for (var attempt = 0; attempt < 30 && alerts.Length < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000, TestContext.Current.CancellationToken);
            var result = await stack.CallAsync(user, "list_alerts", new() { ["environment"] = environment });
            Assert.NotEqual(true, result.IsError);
            alerts = [.. result.StructuredContent!.Value.GetProperty("alerts").EnumerateArray()];
        }

        Assert.Equal(["checkout", "payments"], alerts.Select(alert => alert.GetProperty("labels").GetProperty("service").GetString()).Order());
        Assert.All(alerts, alert => Assert.Equal(environment, alert.GetProperty("labels").GetProperty("environment").GetString()));
    }
}
