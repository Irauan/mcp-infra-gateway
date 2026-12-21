using ModelContextProtocol.Client;

namespace McpGateway.Tests;

public sealed class QueryDatabaseTests(Stack stack)
{
    [Theory]
    [InlineData("alice", new[] { "dev", "qa" })]
    [InlineData("bob", new[] { "dev", "qa", "prod" })]
    public async Task Listing_shows_only_the_callers_environments(string user, string[] environments)
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync(user));
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["list_alerts", "open_firewall_rule", "query_database", "search_logs"], tools.Select(tool => tool.Name).Order());
        // FirewallTests checks the firewall's own environments.
        foreach (var tool in tools.Where(tool => tool.Name != "open_firewall_rule"))
        {
            var schema = tool.JsonSchema.GetProperty("properties").GetProperty("environment").GetProperty("enum");
            Assert.Equal(environments, schema.EnumerateArray().Select(item => item.GetString()));
        }
    }

    [Theory]
    [InlineData("alice", "dev")]
    [InlineData("alice", "qa")]
    [InlineData("bob", "dev")]
    [InlineData("bob", "qa")]
    [InlineData("bob", "prod")]
    public async Task Allowed_role_reads_that_environments_own_data(string user, string environment)
    {
        var result = await stack.QueryAsync(user, "SELECT id, name, ';' AS semicolon FROM customers ORDER BY id LIMIT 1", environment);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal($"""["1","{environment} customer 1",";"]""", result.StructuredContent!.Value.GetProperty("rows")[0].GetRawText());
    }

    [Theory]
    [InlineData("alice", "prod")]
    [InlineData("alice", "DEV")]
    [InlineData("alice", "")]
    [InlineData("mallory", "dev")]
    [InlineData("mallory", "prod")]
    public async Task Environment_outside_the_role_is_denied(string user, string environment) =>
        (await stack.QueryAsync(user, "SELECT 1", environment)).AssertError("Access denied");

    [Fact]
    public async Task User_without_a_role_sees_no_tools()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync("mallory"));
        Assert.Empty(await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Unknown_database_is_an_error() =>
        (await stack.QueryAsync("alice", "SELECT 1", database: "nope")).AssertError("Unknown database");

    [Theory]
    [InlineData("dev")]
    [InlineData("qa")]
    public async Task Writes_are_kept_in_dev_and_qa(string environment)
    {
        var id = Random.Shared.Next(1_000_000, int.MaxValue);

        var insert = await stack.QueryAsync("alice", $"INSERT INTO customers VALUES ({id}, 'new', 'new@example.com')", environment);
        Assert.Equal(1, insert.StructuredContent!.Value.GetProperty("rowsAffected").GetInt32());

        var delete = await stack.QueryAsync("alice", $"DELETE FROM customers WHERE id = {id} RETURNING name", environment);
        Assert.Equal("""[["new"]]""", delete.StructuredContent!.Value.GetProperty("rows").GetRawText());
    }

    // The SQLSTATE proves PostgreSQL refused, not a filter in front of it.
    [Theory]
    [InlineData("INSERT INTO customers VALUES (999, 'x', 'x')", "42501")]
    [InlineData("UPDATE customers SET name = 'x'", "42501")]
    [InlineData("WITH d AS (DELETE FROM customers RETURNING id) SELECT * FROM d", "42501")]
    [InlineData("SELECT 1 AS id INTO t", "42501")]
    [InlineData("SELECT 1 AS id INTO TEMP t", "42501")]
    [InlineData("CREATE TABLE t (id int)", "42601")]
    [InlineData("SELECT lo_from_bytea(0, 'x')", "42501")]
    [InlineData("SELECT 1; DELETE FROM customers", "42601")]
    [InlineData("SELECT 1; SELECT 2", "42601")]
    public async Task PostgreSQL_refuses_writes_and_multiple_statements_in_prod(string sql, string sqlState) =>
        (await stack.QueryAsync("bob", sql, "prod")).AssertError($"PostgreSQL {sqlState}");

    // Grants cannot stop these: any login may change its own password and defaults, or its own session.
    [Theory]
    [InlineData("ALTER ROLE CURRENT_USER PASSWORD 'x'")]
    [InlineData("DO $$ BEGIN EXECUTE 'ALTER ROLE CURRENT_USER SET work_mem = 64'; END $$")]
    [InlineData("SET statement_timeout = 0")]
    [InlineData("COMMIT")]
    [InlineData("CREATE TEMP TABLE t AS SELECT 1 AS id")]
    // Its query would run at COMMIT, past the time limit.
    [InlineData("DECLARE c CURSOR WITH HOLD FOR SELECT pg_sleep(30)")]
    [InlineData("SELECT 1; ALTER ROLE CURRENT_USER PASSWORD 'x'")]
    public async Task Only_queries_and_data_changes_run(string sql) =>
        (await stack.QueryAsync("alice", sql)).AssertError("PostgreSQL 42601");

    // What the check above lets through must still not reach the login, other sessions or new tables.
    [Theory]
    [InlineData("SELECT query_to_xml('ALTER ROLE CURRENT_USER PASSWORD ''x''', true, true, '')", "0A000")]
    [InlineData("SELECT query FROM pg_stat_activity", "42501")]
    [InlineData("SELECT 1 AS id INTO t", "42501")]
    [InlineData("SELECT 1 AS id INTO TEMP t", "42501")]
    [InlineData("SELECT pg_terminate_backend(1)", "42501")]
    public async Task Queries_cannot_reach_the_login_other_sessions_or_new_tables(string sql, string sqlState) =>
        (await stack.QueryAsync("alice", sql)).AssertError($"PostgreSQL {sqlState}");
}
