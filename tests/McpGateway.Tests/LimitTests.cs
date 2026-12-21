using System.Diagnostics;
using ModelContextProtocol.Client;

namespace McpGateway.Tests;

/// <summary>The numbers come from "Limits" in appsettings.json.</summary>
public sealed class LimitTests(Stack stack)
{
    [Fact]
    public async Task Results_up_to_the_limits_are_returned_whole()
    {
        var rows = await stack.QueryAsync("alice", "SELECT generate_series(1, 200)");
        Assert.Equal(200, rows.StructuredContent!.Value.GetProperty("rows").GetArrayLength());

        var characters = await stack.QueryAsync("alice", "SELECT repeat('x', 49999), NULL, 'y'");
        var row = characters.StructuredContent!.Value.GetProperty("rows")[0];
        Assert.Equal(49_999, row[0].GetString()!.Length);
        Assert.Null(row[1].GetString());
        Assert.Equal("y", row[2].GetString());
    }

    [Theory]
    [InlineData("SELECT generate_series(1, 201)")]
    [InlineData("SELECT generate_series(1, 1000000000)")]
    [InlineData("SELECT repeat('x', 50001)")]
    [InlineData("SELECT repeat('x', 25000), repeat('x', 25001)")]
    [InlineData("SELECT repeat('x', 1000) FROM generate_series(1, 51)")]
    public async Task Larger_results_are_refused(string sql) =>
        (await stack.QueryAsync("alice", sql)).AssertError("Result too large");

    [Fact]
    public async Task A_write_with_too_large_a_result_is_rolled_back()
    {
        (await stack.QueryAsync("alice", "UPDATE orders SET total = -1 RETURNING id")).AssertError("Result too large");

        var changed = await stack.QueryAsync("alice", "SELECT count(*) FROM orders WHERE total = -1");
        Assert.Equal("0", changed.StructuredContent!.Value.GetProperty("rows")[0][0].GetString());
    }

    [Fact]
    public async Task Slow_queries_are_cancelled_and_the_caller_cannot_lift_the_limit()
    {
        var started = Stopwatch.GetTimestamp();
        // Leaves the setting behind on a pooled connection, which a later call may get.
        await stack.QueryAsync("alice", "SELECT set_config('statement_timeout', '0', false)", "qa");
        var results = await Task.WhenAll(
            stack.QueryAsync("alice", "SELECT pg_sleep(30)", "qa"),
            stack.QueryAsync("alice", "SELECT set_config('statement_timeout', '0', false), pg_sleep(30)", "qa"));

        Assert.All(results, result => result.AssertError("PostgreSQL 57014"));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(12));
    }

    [Fact]
    public async Task Calls_past_the_limit_are_refused_and_audited_without_parameters()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync(stack.Flooder));
        async Task<string> CallAsync() => (await client.CallToolAsync("query_database",
            new Dictionary<string, object?> { ["environment"] = "prod", ["database"] = "shop", ["sql"] = "SELECT 1" },
            cancellationToken: TestContext.Current.CancellationToken)).Text();

        // Denied calls count too, so nobody can probe for access without limit.
        var results = await Task.WhenAll(Enumerable.Range(0, 125).Select(_ => CallAsync()));

        Assert.Equal(120, results.Count(text => text.StartsWith("Access denied")));
        Assert.Equal(5, results.Count(text => text.StartsWith("Call limit reached")));
        Assert.NotEqual(true, (await stack.QueryAsync("alice", "SELECT 1")).IsError);

        var (_, output) = await Stack.AuditSqlAsync($"""
            SELECT denied_reason, count(*), count(*) FILTER (WHERE parameters ? 'sql') FROM audit_log
            WHERE username = '{stack.Flooder}' AND NOT allowed GROUP BY 1 ORDER BY 1
            """);
        Assert.Equal(["rate_limit|5|0", "role|120|120"], output.Split('\n', StringSplitOptions.TrimEntries));
    }
}
