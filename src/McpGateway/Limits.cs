using System.Threading.RateLimiting;

namespace McpGateway;

public sealed record Limits(int Rows, int Characters, int QuerySeconds, int CallsPerMinute);

/// <summary>Counts tool calls per user, whichever client or token they come through.</summary>
// shortcut: counts in memory, so each gateway instance has its own limit; use a shared store before running two.
public sealed class CallLimiter(Limits limits) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(userId =>
        RateLimitPartition.GetSlidingWindowLimiter(userId, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = limits.CallsPerMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6,
        }));

    public bool TryAcquire(string? userId)
    {
        using var lease = _limiter.AttemptAcquire(userId ?? "");
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
