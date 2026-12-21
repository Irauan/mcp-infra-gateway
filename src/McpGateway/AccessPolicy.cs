using System.Security.Claims;

namespace McpGateway;

/// <summary>
/// Role -> tool -> environments, read from the "Policy" section. Anything not listed is denied.
/// tools/list and tools/call both ask this class, so they cannot disagree.
/// </summary>
public sealed class AccessPolicy(IConfiguration configuration)
{
    private readonly Dictionary<string, Dictionary<string, string[]>> _grants =
        configuration.GetSection("Policy").Get<Dictionary<string, Dictionary<string, string[]>>>() ?? [];

    public bool IsAllowed(ClaimsPrincipal? user, string? tool, string? environment) =>
        environment is not null && EnvironmentsFor(user, tool).Contains(environment, StringComparer.Ordinal);

    public string[] EnvironmentsFor(ClaimsPrincipal? user, string? tool) =>
        user is null || tool is null
            ? []
            : [.. _grants
                .Where(role => user.IsInRole(role.Key))
                .SelectMany(role => role.Value.GetValueOrDefault(tool, []))
                .Distinct()];
}
