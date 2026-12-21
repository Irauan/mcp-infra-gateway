using System.Text.Json;
using System.Text.RegularExpressions;

namespace McpGateway.Tests;

public sealed class MaskTests
{
    [Theory]
    [InlineData("SELECT * FROM users WHERE password = 's3cr3t'")]
    [InlineData("SELECT * FROM users WHERE api_key='s3cr3t' AND id = 1")]
    [InlineData("ALTER ROLE x PASSWORD 's3cr3t'")]
    [InlineData("ALTER ROLE x PASSWORD 'it''s3cr3t'")]
    [InlineData("SELECT 'Host=db;Password=s3cr3t;Port=1'")]
    [InlineData("SELECT '{\"token\": \"s3cr3t\"}'")]
    [InlineData("SELECT 'Authorization: Bearer s3cr3t'")]
    [InlineData("SELECT 'postgres://app:s3cr3t@db/shop'")]
    [InlineData("SELECT 'eyJhbGciOi.s3cr3t.sig'")]
    public void Secrets_in_sql_are_masked(string sql) =>
        Assert.DoesNotContain("s3cr3t", Mask(new { sql }));

    [Fact]
    public void Secret_named_arguments_are_masked_at_any_depth() =>
        Assert.DoesNotContain("s3cr3t", Mask(new { password = "s3cr3t", nested = new { clientSecret = new[] { "s3cr3t" } } }));

    [Fact]
    public void Ordinary_sql_is_kept_whole()
    {
        const string sql = "SELECT name, password FROM customers WHERE name = 'Ann' AND id > 3";
        Assert.Equal(sql, JsonDocument.Parse(Mask(new { sql })).RootElement.GetProperty("sql").GetString());
    }

    [Fact]
    public void Input_crafted_to_stall_masking_throws_instead() =>
        Assert.Throws<RegexMatchTimeoutException>(() => Mask(new { sql = "password " + new string(' ', 60_000) + "x" }));

    private static string Mask(object arguments) =>
        AuditLog.Mask(JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => p.Value));
}
