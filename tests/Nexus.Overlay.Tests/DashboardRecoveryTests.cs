using Xunit;

namespace Nexus.Overlay.Tests;

public class DashboardRecoveryTests
{
    [Fact]
    public void Delays_double_and_stop_after_the_limit()
    {
        var r = new DashboardRecovery();
        Assert.Equal(1_000, r.NextDelayMs(0));
        Assert.Equal(2_000, r.NextDelayMs(1_000));
        Assert.Equal(4_000, r.NextDelayMs(3_000));
        Assert.Equal(8_000, r.NextDelayMs(7_000));
        Assert.Null(r.NextDelayMs(15_000));
    }

    [Fact]
    public void An_attempt_leaves_the_window_after_its_full_length()
    {
        var r = new DashboardRecovery();
        for (var i = 0; i < DashboardRecovery.MaxAttempts; i++) r.NextDelayMs(i);
        Assert.Null(r.NextDelayMs(DashboardRecovery.WindowMs - 1));
        Assert.Equal(8_000, r.NextDelayMs(DashboardRecovery.WindowMs));
        Assert.Null(r.NextDelayMs(DashboardRecovery.WindowMs));
    }

    [Fact]
    public void A_late_failure_starts_over_at_the_shortest_delay()
    {
        var r = new DashboardRecovery();
        r.NextDelayMs(0);
        r.NextDelayMs(1_000);
        Assert.Equal(1_000, r.NextDelayMs(1_000 + DashboardRecovery.WindowMs));
    }
}
