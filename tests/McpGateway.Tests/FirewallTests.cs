using ModelContextProtocol.Protocol;

namespace McpGateway.Tests;

public sealed class FirewallTests(Stack stack)
{
    private Task<CallToolResult> OpenAsync(string user, string environment, string ip, object? minutes) =>
        stack.CallAsync(user, "open_firewall_rule", new() { ["environment"] = environment, ["ip"] = ip, ["expiresInMinutes"] = minutes });

    [Theory]
    [InlineData("alice", "dev", "203.0.113.7", 480)]
    [InlineData("bob", "qa", "2001:db8::7", 30)]
    [InlineData("bob", "prod", "198.51.100.7", 60)]
    public async Task Opens_one_address_until_the_expiry(string user, string environment, string ip, int minutes)
    {
        var result = await OpenAsync(user, environment, ip, minutes);

        Assert.NotEqual(true, result.IsError);
        var rule = result.StructuredContent!.Value;
        Assert.Equal(ip, rule.GetProperty("ip").GetString());
        Assert.Equal(environment, rule.GetProperty("environment").GetString());
        Assert.Equal(user, rule.GetProperty("requestedBy").GetString());
        var expected = DateTimeOffset.UtcNow.AddMinutes(minutes);
        Assert.InRange(rule.GetProperty("expiresAt").GetDateTimeOffset(), expected.AddMinutes(-1), expected.AddSeconds(5));
    }

    [Theory]
    [InlineData("alice", "qa")]
    [InlineData("alice", "prod")]
    [InlineData("mallory", "dev")]
    public async Task Environment_outside_the_role_is_denied(string user, string environment) =>
        (await OpenAsync(user, environment, "203.0.113.7", 30)).AssertError("Access denied");

    [Fact]
    public async Task Developers_see_the_firewall_in_dev_only()
    {
        await using var client = await stack.ConnectAsync(await stack.TokenAsync("alice"));
        var tool = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Single(t => t.Name == "open_firewall_rule");

        var environments = tool.JsonSchema.GetProperty("properties").GetProperty("environment").GetProperty("enum");
        Assert.Equal(["dev"], environments.EnumerateArray().Select(item => item.GetString()));
    }

    [Theory]
    [InlineData("203.0.113.0/24")]
    [InlineData("203.0.113.7/32")]
    [InlineData("2001:db8::/64")]
    [InlineData("203.0.113.1-203.0.113.9")]
    [InlineData("10.1")]
    [InlineData("010.0.0.1")]
    [InlineData(" 203.0.113.7")]
    [InlineData("*")]
    [InlineData("any")]
    [InlineData("fe80::1%1")]
    public async Task Anything_but_one_address_is_refused(string ip) =>
        (await OpenAsync("bob", "dev", ip, 30)).AssertError("ip must be one IPv4 or IPv6 address");

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("ff02::1")]
    public async Task Addresses_that_reach_many_hosts_are_refused(string ip) =>
        (await OpenAsync("bob", "dev", ip, 30)).AssertError("ip must address one host");

    // .NET writes this one differently, so it is refused as non-standard before the check above.
    [Fact]
    public async Task Mapped_unspecified_address_is_refused() =>
        (await OpenAsync("bob", "dev", "::ffff:0.0.0.0", 30)).AssertError("ip must");

    [Theory]
    [InlineData("dev", null)]
    [InlineData("dev", 0)]
    [InlineData("dev", -5)]
    [InlineData("dev", 481)]
    [InlineData("prod", 61)]
    [InlineData("prod", 100000)]
    public async Task Missing_or_too_long_expiry_is_refused(string environment, int? minutes) =>
        (await OpenAsync("bob", environment, "203.0.113.7", minutes)).AssertError("expiresInMinutes is required");

    [Fact]
    public async Task Omitted_expiry_is_refused()
    {
        var result = await stack.CallAsync("bob", "open_firewall_rule", new() { ["environment"] = "dev", ["ip"] = "203.0.113.7" });
        Assert.True(result.IsError);
        Assert.DoesNotContain("expiresAt", result.Text());
    }
}
