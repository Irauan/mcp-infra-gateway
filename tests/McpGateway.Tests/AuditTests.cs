using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace McpGateway.Tests;

public sealed class AuditTests(Stack stack)
{
    // Unique text in the SQL finds this test's rows, and lets a fault hit only this test's calls.
    private readonly string _marker = $"m{Guid.NewGuid():N}";

    [Fact]
    public async Task Allowed_call_leaves_a_masked_decision_and_an_outcome()
    {
        await stack.QueryAsync("bob", $"SELECT id FROM customers WHERE name = 'x' AND 'password=hunter2' <> '{_marker}'", "prod");

        var rows = await RowsAsync();
        Assert.Equal(["decision", "outcome"], rows.Select(row => row.GetProperty("phase").GetString()));
        foreach (var row in rows)
        {
            Assert.Equal("bob", row.GetProperty("username").GetString());
            Assert.Equal("tests", row.GetProperty("client").GetString());
            Assert.Equal("query_database", row.GetProperty("tool").GetString());
            Assert.Equal("prod", row.GetProperty("environment").GetString());
            Assert.True(row.GetProperty("allowed").GetBoolean());
            Assert.NotEmpty(row.GetProperty("user_id").GetString()!);
        }
        Assert.DoesNotContain("hunter2", rows[0].GetRawText());
        Assert.True(rows[1].GetProperty("succeeded").GetBoolean());
        Assert.True(rows[1].GetProperty("duration_ms").GetInt32() >= 0);
    }

    [Fact]
    public async Task Failed_call_records_an_unsuccessful_outcome()
    {
        await stack.QueryAsync("bob", $"DELETE FROM customers -- {_marker}", "prod");

        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.False(rows[1].GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task Denied_call_leaves_one_denied_decision()
    {
        await stack.QueryAsync("alice", $"SELECT 1 -- {_marker}", "prod");

        var row = Assert.Single(await RowsAsync());
        Assert.Equal("alice", row.GetProperty("username").GetString());
        Assert.Equal("role", row.GetProperty("denied_reason").GetString());
        Assert.False(row.GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Unknown_tool_is_denied_and_audited()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync("bob"));
        var result = await client.CallToolAsync("drop_everything", new Dictionary<string, object?> { ["environment"] = "dev", ["sql"] = _marker },
            cancellationToken: TestContext.Current.CancellationToken);

        result.AssertError("Access denied");
        Assert.Equal("drop_everything", Assert.Single(await RowsAsync()).GetProperty("tool").GetString());
    }

    [Fact]
    public async Task Invented_long_names_are_cut_in_the_trail()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync("bob"));
        await client.CallToolAsync(new string('t', 5000), new Dictionary<string, object?> { ["environment"] = new string('e', 5000), ["sql"] = _marker },
            cancellationToken: TestContext.Current.CancellationToken);

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(100, row.GetProperty("tool").GetString()!.Length);
        Assert.Equal(100, row.GetProperty("environment").GetString()!.Length);
    }

    [Fact]
    public async Task Call_is_refused_unexecuted_when_the_decision_cannot_be_written()
    {
        await AdminAsync($"ALTER TABLE audit_log ADD CONSTRAINT {_marker} CHECK (parameters->>'sql' NOT LIKE '%{_marker}%')");
        try
        {
            var started = Stopwatch.GetTimestamp();
            var result = await stack.QueryAsync("alice", $"SELECT pg_sleep(5) -- {_marker}");

            result.AssertError("Call refused");
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5), "The query ran.");
        }
        finally
        {
            await AdminAsync($"ALTER TABLE audit_log DROP CONSTRAINT {_marker}");
        }
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Result_is_withheld_when_the_outcome_cannot_be_written()
    {
        // Outcome rows carry no SQL, so the fault looks the marker up in the matching decision row.
        await AdminAsync($"""
            CREATE FUNCTION {_marker}() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$ BEGIN
              IF NEW.phase = 'outcome' AND EXISTS (SELECT FROM audit_log WHERE call_id = NEW.call_id AND parameters->>'sql' LIKE '%{_marker}%')
              THEN RAISE 'injected fault'; END IF;
              RETURN NEW; END $$;
            CREATE TRIGGER {_marker} BEFORE INSERT ON audit_log FOR EACH ROW EXECUTE FUNCTION {_marker}();
            """);
        try
        {
            var result = await stack.QueryAsync("alice", $"SELECT 'the data' -- {_marker}");

            result.AssertError("Result withheld");
            Assert.DoesNotContain("the data", result.Text());
            Assert.Null(result.StructuredContent);
        }
        finally
        {
            await AdminAsync($"DROP FUNCTION {_marker} CASCADE");
        }
        Assert.Equal("decision", Assert.Single(await RowsAsync()).GetProperty("phase").GetString());
    }

    [Theory]
    [InlineData("UPDATE audit_log SET allowed = true")]
    [InlineData("DELETE FROM audit_log")]
    [InlineData("TRUNCATE audit_log")]
    [InlineData("SELECT * FROM audit_log")]
    [InlineData("ALTER TABLE audit_log DISABLE TRIGGER ALL")]
    [InlineData("INSERT INTO audit_log (at, call_id, phase, user_id, username, client, tool, allowed) VALUES ('2020-01-01', gen_random_uuid(), 'decision', 'x', 'x', 'x', 'x', true)")]
    public async Task Gateway_login_can_only_append(string sql)
    {
        var (exitCode, output) = await Stack.AuditSqlAsync("SET ROLE audit_writer", sql);

        Assert.NotEqual(0, exitCode);
        Assert.Matches("permission denied|must be owner", output);
    }

    private static async Task AdminAsync(string sql)
    {
        var (exitCode, output) = await Stack.AuditSqlAsync(sql);
        Assert.True(exitCode == 0, output);
    }

    private async Task<JsonElement[]> RowsAsync()
    {
        var (exitCode, output) = await Stack.AuditSqlAsync($"""
            SELECT coalesce(json_agg(a ORDER BY id), '[]') FROM audit_log a WHERE call_id IN
              (SELECT call_id FROM audit_log WHERE parameters->>'sql' LIKE '%{_marker}%')
            """);
        Assert.True(exitCode == 0, output);
        return [.. JsonDocument.Parse(output).RootElement.EnumerateArray()];
    }
}
