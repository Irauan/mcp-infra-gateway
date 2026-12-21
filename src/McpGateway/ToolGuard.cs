using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpGateway;

/// <summary>The one path every tool listing and tool call goes through.</summary>
public sealed class ToolGuard(AccessPolicy policy, CallLimiter limiter, AuditLog audit, ILogger<ToolGuard> logger)
{
    /// <summary>Shows only the caller's tools, and in each one only the caller's environments.</summary>
    public async ValueTask<ListToolsResult> ListAsync(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next,
        RequestContext<ListToolsRequestParams> context,
        CancellationToken cancellationToken)
    {
        var result = await next(context, cancellationToken);
        result.Tools = [.. result.Tools
            .Select(tool => (Tool: tool, Environments: policy.EnvironmentsFor(context.User, tool.Name)))
            .Where(entry => entry.Environments.Length > 0)
            .Select(entry => WithEnvironments(entry.Tool, entry.Environments))];
        return result;
    }

    /// <summary>Decide, audit the decision, run, audit the outcome. No audit record, no call and no result.</summary>
    public async ValueTask<CallToolResult> CallAsync(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken)
    {
        var tool = context.Params?.Name;
        var arguments = context.Params?.Arguments;
        var environment = arguments is not null && arguments.TryGetValue("environment", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var user = context.User;
        var userId = user?.FindFirst("sub")?.Value;
        // Counted before the role check, so probing for access is limited too.
        var deniedReason = !limiter.TryAcquire(userId) ? "rate_limit"
            : !policy.IsAllowed(user, tool, environment) ? "role"
            : null;
        var call = new AuditedCall(
            Guid.NewGuid(), userId, user?.Identity?.Name, user?.FindFirst("azp")?.Value,
            Short(tool), Short(environment), deniedReason);

        // Past the limit the row leaves the parameters out (and names are cut above), so a flood cannot fill the trail with 64 KB rows.
        if (!await TryAuditAsync(call, () => audit.DecisionAsync(call, deniedReason == "rate_limit" ? null : arguments)))
            return Error("Call refused: the audit trail is unavailable. Nothing was executed.");

        // A tool error, not HTTP 403 insufficient_scope: signing in again would not add the missing role.
        if (deniedReason == "role")
            return Error($"Access denied: your roles do not allow '{tool}' in '{environment}'.");
        if (deniedReason is not null)
            return Error("Call limit reached. Wait a minute and try again.");

        var started = Stopwatch.GetTimestamp();
        CallToolResult? result = null;
        ExceptionDispatchInfo? failure = null;
        try
        {
            result = await next(context, cancellationToken);
        }
        catch (Exception e)
        {
            // Held back, so failed and cancelled calls get an outcome too.
            failure = ExceptionDispatchInfo.Capture(e);
        }

        var duration = Stopwatch.GetElapsedTime(started);
        if (!await TryAuditAsync(call, () => audit.OutcomeAsync(call, result is { IsError: not true }, duration)))
            return Error("Result withheld: the call ran, but its outcome could not be audited.");

        failure?.Throw();
        return result!;
    }

    private async Task<bool> TryAuditAsync(AuditedCall call, Func<Task> write)
    {
        try
        {
            await write();
            return true;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Audit write failed for call {CallId}", call.Id);
            return false;
        }
    }

    private static Tool WithEnvironments(Tool tool, string[] environments)
    {
        // Copy first: the SDK hands every caller the same Tool instance.
        var copy = JsonSerializer.SerializeToNode(tool, McpJsonUtilities.DefaultOptions)!;
        copy["inputSchema"]!["properties"]!["environment"]!["enum"] =
            new JsonArray([.. environments.Select(environment => JsonValue.Create(environment))]);
        return copy.Deserialize<Tool>(McpJsonUtilities.DefaultOptions)!;
    }

    // Longer than any real tool or environment name, which the caller is free to invent.
    private static string? Short(string? name) => name is { Length: > 100 } ? name[..100] : name;

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
