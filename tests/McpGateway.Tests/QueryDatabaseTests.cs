using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpGateway.Tests;

public sealed class QueryDatabaseTests(Stack stack)
{
    private async Task<CallToolResult> QueryAsync(string user, string sql, string environment = "dev", string database = "shop")
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync(user));
        return await client.CallToolAsync("query_database",
            new Dictionary<string, object?> { ["environment"] = environment, ["database"] = database, ["sql"] = sql },
            cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Developer_sees_the_tool_and_can_query_dev()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync("alice"));
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["query_database"], tools.Select(tool => tool.Name));

        var result = await QueryAsync("alice", "SELECT id, name, ';' AS semicolon FROM customers ORDER BY id LIMIT 1");
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("""["1","Customer 1",";"]""", result.StructuredContent!.Value.GetProperty("rows")[0].GetRawText());
    }

    [Fact]
    public async Task User_without_a_role_sees_nothing_and_is_denied()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync("mallory"));
        Assert.Empty(await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));

        AssertError("Access denied", await QueryAsync("mallory", "SELECT 1"));
    }

    [Theory]
    [InlineData("prod")]
    [InlineData("DEV")]
    [InlineData("")]
    public async Task Environment_outside_the_role_is_denied(string environment) =>
        AssertError("Access denied", await QueryAsync("alice", "SELECT 1", environment));

    [Fact]
    public async Task Unknown_database_is_an_error() =>
        AssertError("Unknown database", await QueryAsync("alice", "SELECT 1", database: "nope"));

    // The SQLSTATE proves PostgreSQL refused, not a filter in front of it.
    [Theory]
    [InlineData("INSERT INTO customers VALUES (999, 'x', 'x')", "42501")]
    [InlineData("CREATE TABLE t (id int)", "42501")]
    [InlineData("CREATE TEMP TABLE t (id int)", "42501")]
    [InlineData("SELECT lo_from_bytea(0, 'x')", "42501")]
    [InlineData("SELECT 1; DELETE FROM customers", "42601")]
    [InlineData("SELECT 1; SELECT 2", "42601")]
    public async Task PostgreSQL_refuses_writes_and_multiple_statements(string sql, string sqlState) =>
        AssertError($"PostgreSQL {sqlState}", await QueryAsync("alice", sql));

    private static void AssertError(string expected, CallToolResult result)
    {
        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text());
    }
}
