using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;

namespace McpGateway;

public sealed record AuditedCall(
    Guid Id, string? UserId, string? Username, string? Client, string? Tool, string? Environment, string? DeniedReason);

/// <summary>Writes the append-only trail. Failures throw: the caller must then refuse the call.</summary>
public sealed partial class AuditLog(NpgsqlDataSource dataSource)
{
    public Task DecisionAsync(AuditedCall call, IDictionary<string, JsonElement>? arguments) =>
        InsertAsync(call, "decision", Mask(arguments), null, null);

    public Task OutcomeAsync(AuditedCall call, bool succeeded, TimeSpan duration) =>
        InsertAsync(call, "outcome", null, succeeded, (int)duration.TotalMilliseconds);

    // Takes no cancellation token on purpose: a client that disconnects must not erase its own trail.
    private async Task InsertAsync(AuditedCall call, string phase, string? parameters, bool? succeeded, int? durationMs)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO audit_log (call_id, phase, user_id, username, client, tool, environment, parameters, allowed, denied_reason, succeeded, duration_ms)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9, $10, $11, $12)
            """);
        foreach (var value in new object?[]
                 { call.Id, phase, call.UserId, call.Username, call.Client, call.Tool, call.Environment, parameters, call.DeniedReason is null, call.DeniedReason, succeeded, durationMs })
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Masks arguments named like a secret, and secret-looking text inside the other values.</summary>
    // shortcut: pattern based, so INSERT INTO users (password) VALUES ('x') passes unmasked; needs a SQL parser to close.
    public static string Mask(IDictionary<string, JsonElement>? arguments)
    {
        var masked = new JsonObject();
        foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>())
            masked[name] = SecretName().IsMatch(name) ? "***" : MaskNode(JsonNode.Parse(value.GetRawText()));
        return masked.ToJsonString();
    }

    private static JsonNode? MaskNode(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p =>
            KeyValuePair.Create(p.Key, SecretName().IsMatch(p.Key) ? "***" : MaskNode(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(MaskNode)]),
        JsonValue v when v.TryGetValue<string>(out var text) => SecretText().Replace(text, "***"),
        _ => node?.DeepClone(),
    };

    private const string Names = "passw(?:or)?d|pwd|secret|token|api_?-?key|credential";

    [GeneratedRegex(Names, RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    // The timeout stops a crafted parameter from burning CPU; it throws, so the call is refused.
    // password = 'x' | PASSWORD 'x' | password=x | "password": "x" | Bearer x | scheme://user:x@host | a JWT
    [GeneratedRegex(
        $@"(?<=(?:{Names})\w*[""']?\s*(?:=|:|<>|!=|\blike\b|\s)\s*[eE]?)'(?:[^']|'')*'?" +
        $@"|(?<=(?:{Names})\w*[""']?\s*[=:]\s*)(?:""[^""]*""?|[^\s'"";,)]+)" +
        @"|(?<=\bbearer\s+)[^\s'""]+|(?<=://[^\s:/@]*:)[^\s@]+(?=@)|\beyJ[\w-]+\.[\w-]+\.[\w-]*",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex SecretText();
}
