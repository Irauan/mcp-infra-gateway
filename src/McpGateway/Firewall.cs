using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpGateway;

public sealed record FirewallRule(string Id, string Environment, string Ip, DateTimeOffset ExpiresAt, string RequestedBy);

/// <summary>Opens access to one environment for one address until a time. The Azure version is described in the README.</summary>
public interface IFirewall
{
    Task<FirewallRule> OpenAsync(string environment, IPAddress ip, DateTimeOffset expiresAt, string requestedBy, CancellationToken cancellationToken);
}

/// <summary>Keeps rules in memory and logs them: nothing on the network changes.</summary>
public sealed class FakeFirewall(ILogger<FakeFirewall> logger) : IFirewall
{
    private readonly ConcurrentDictionary<string, FirewallRule> _rules = new();

    public Task<FirewallRule> OpenAsync(string environment, IPAddress ip, DateTimeOffset expiresAt, string requestedBy, CancellationToken cancellationToken)
    {
        // Expired rules go when the next one is added; a real firewall must remove them on time, without a request.
        foreach (var expired in _rules.Values.Where(rule => rule.ExpiresAt <= DateTimeOffset.UtcNow))
            _rules.TryRemove(expired.Id, out _);

        var rule = new FirewallRule($"mcp-{environment}-{Guid.NewGuid():N}"[..20], environment, ip.ToString(), expiresAt, requestedBy);
        _rules[rule.Id] = rule;
        logger.LogInformation("Fake firewall rule {Id}: {Ip} into {Environment} until {ExpiresAt}, for {User}",
            rule.Id, rule.Ip, environment, expiresAt, requestedBy);
        return Task.FromResult(rule);
    }
}

[McpServerToolType]
public sealed class FirewallTool(IFirewall firewall, IConfiguration configuration)
{
    [McpServerTool(Name = "open_firewall_rule", UseStructuredContent = true, Destructive = false, Idempotent = false)]
    [Description("Opens an environment's firewall to a single IP address for a limited time. Address ranges are refused.")]
    public async Task<FirewallRule> OpenAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Target environment, for example dev.")] string environment,
        [Description("One IPv4 or IPv6 address, for example 203.0.113.7. No ranges.")] string ip,
        [Description("Minutes until the rule expires. Required; the maximum depends on the environment.")] int? expiresInMinutes,
        CancellationToken cancellationToken)
    {
        var address = SingleAddress(ip);
        var maximum = configuration.GetValue<int?>($"Firewall:MaxMinutes:{environment}")
            ?? throw new McpException($"No firewall is configured for '{environment}'.");
        // Nullable so a missing expiry is our refusal, not a default: a rule without an end is what we must prevent.
        if (expiresInMinutes is not { } minutes || minutes < 1 || minutes > maximum)
            throw new McpException($"expiresInMinutes is required, from 1 to {maximum} in '{environment}'.");

        return await firewall.OpenAsync(environment, address, DateTimeOffset.UtcNow.AddMinutes(minutes),
            context.User?.Identity?.Name ?? "unknown", cancellationToken);
    }

    /// <summary>Accepts one address, written the standard way, that a firewall cannot read as "everyone".</summary>
    public static IPAddress SingleAddress(string ip)
    {
        // Comparing with the standard spelling refuses ranges ("/24"), short forms ("10.1" is 10.0.0.1) and padding.
        if (!IPAddress.TryParse(ip, out var address) || address.ToString() != ip
            || (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0))
            throw new McpException("ip must be one IPv4 or IPv6 address in standard form, without a range.");
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        // Some firewalls read 0.0.0.0 or :: as "any"; broadcast and multicast reach many hosts.
        if (plain.Equals(IPAddress.Any) || plain.Equals(IPAddress.IPv6Any) || plain.Equals(IPAddress.Broadcast)
            || plain.IsIPv6Multicast || (plain.AddressFamily == AddressFamily.InterNetwork && plain.GetAddressBytes()[0] is >= 224))
            throw new McpException("ip must address one host: unspecified, broadcast and multicast addresses are refused.");
        return address;
    }
}
