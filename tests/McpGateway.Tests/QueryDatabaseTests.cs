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
        var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("query_database", tool.Name);
        var schema = tool.JsonSchema.GetProperty("properties").GetProperty("environment").GetProperty("enum");
        Assert.Equal(environments, schema.EnumerateArray().Select(item => item.GetString()));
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

    // The SQLSTATE proves PostgreSQL refused, not a filter in front of it.
    [Theory]
    [InlineData("INSERT INTO customers VALUES (999, 'x', 'x')", "42501")]
    [InlineData("CREATE TABLE t (id int)", "42501")]
    [InlineData("CREATE TEMP TABLE t (id int)", "42501")]
    [InlineData("SELECT lo_from_bytea(0, 'x')", "42501")]
    [InlineData("SELECT 1; DELETE FROM customers", "42601")]
    [InlineData("SELECT 1; SELECT 2", "42601")]
    public async Task PostgreSQL_refuses_writes_and_multiple_statements_in_prod(string sql, string sqlState) =>
        (await stack.QueryAsync("bob", sql, "prod")).AssertError($"PostgreSQL {sqlState}");
}
