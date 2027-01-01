using System.Collections.Generic;

namespace Nexus.Overlay;

/// <summary>Paces the dashboard's page rebuilds after its WebView2 process exits, and stops them when it keeps exiting.</summary>
internal sealed class DashboardRecovery
{
    public const int MaxAttempts = 4;
    public const long WindowMs = 600_000;
    public const long BaseDelayMs = 1_000;

    private readonly Queue<long> _attempts = new();

    /// <summary>Delay before the next rebuild, or null once <see cref="MaxAttempts"/> were used within <see cref="WindowMs"/>.</summary>
    public long? NextDelayMs(long nowMs)
    {
        while (_attempts.Count > 0 && nowMs - _attempts.Peek() >= WindowMs) _attempts.Dequeue();
        if (_attempts.Count >= MaxAttempts) return null;
        var delay = BaseDelayMs << _attempts.Count;
        _attempts.Enqueue(nowMs);
        return delay;
    }
}
