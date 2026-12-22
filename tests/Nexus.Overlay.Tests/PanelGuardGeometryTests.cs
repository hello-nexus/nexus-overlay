using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelGuardGeometryTests
{
    // Fallback work area: a 1920x1040 primary (taskbar at the bottom) at the origin.
    private const int WorkLeft = 0, WorkTop = 0, WorkRight = 1920, WorkBottom = 1040;

    [Fact]
    public void ClampTopLeft_WindowFromMonitorToTheRight_PinsToRightEdge()
    {
        // A 800x600 window sitting on a panel to the right (x=2200) of the
        // fallback. Clamp pulls it just inside the right edge, same side it came from.
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            2200, 100, 800, 600, WorkLeft, WorkTop, WorkRight, WorkBottom);
        Assert.Equal(1920 - 800, left);
        Assert.Equal(100, top);
    }

    [Fact]
    public void ClampTopLeft_WindowFromMonitorToTheLeft_PinsToLeftEdge()
    {
        // Panel to the left at negative coords.
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            -1500, 200, 800, 600, WorkLeft, WorkTop, WorkRight, WorkBottom);
        Assert.Equal(0, left);
        Assert.Equal(200, top);
    }

    [Fact]
    public void ClampTopLeft_AlreadyInside_LeftUnchanged()
    {
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            300, 250, 400, 300, WorkLeft, WorkTop, WorkRight, WorkBottom);
        Assert.Equal(300, left);
        Assert.Equal(250, top);
    }

    [Fact]
    public void ClampTopLeft_TallWindowClampedSoBottomStaysInside()
    {
        // 400x1000 window dropped near the bottom; top is pulled up so the
        // 1000px height fits within the 1040px work height.
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            500, 900, 400, 1000, WorkLeft, WorkTop, WorkRight, WorkBottom);
        Assert.Equal(500, left);
        Assert.Equal(1040 - 1000, top);
    }

    [Fact]
    public void ClampTopLeft_WindowWiderThanWorkArea_PinsToOrigin()
    {
        // 2200px wide window can't fit in 1920px; pin to the left edge instead
        // of producing a negative/over-clamped coordinate.
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            3000, 50, 2200, 500, WorkLeft, WorkTop, WorkRight, WorkBottom);
        Assert.Equal(0, left);
        Assert.Equal(50, top);
    }

    [Fact]
    public void ClampTopLeft_NonZeroOriginWorkArea_RespectsOffset()
    {
        // Fallback work area offset (e.g. taskbar on the left: x starts at 80).
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            5000, 5000, 300, 300, 80, 40, 1620, 940);
        Assert.Equal(1620 - 300, left);
        Assert.Equal(940 - 300, top);
    }

    // The Y70 above and to the right of two identical 4K monitors.
    private static readonly KioskBounds.Box PanelRect = new(7680, -1568, 8362, 992);
    private const string PanelId = "RTK409A-5-abc-0-UID4353";
    private static readonly PanelGuardGeometry.GuardedPanel Panel = new(PanelRect, PanelId);
    private static readonly PanelGuardGeometry.LiveMonitor LivePanel = new(PanelRect, PanelId, false);
    private static readonly PanelGuardGeometry.LiveMonitor Left = new(new(0, 0, 3840, 2160), "GSM5CE2-5-abc-0-UID4354", true);
    private static readonly PanelGuardGeometry.LiveMonitor Right = new(new(3840, 0, 7680, 2160), "GSM5CE2-5-abc-0-UID4355", false);

    private static int Target(KioskBounds.Box? window, PanelGuardGeometry.LiveMonitor[] live, params PanelGuardGeometry.GuardedPanel[] others)
        => PanelGuardGeometry.EvictionTarget(window, Panel, live, [Panel, .. others]);

    [Fact]
    public void EvictionTarget_SamePanelReenumerated_StillEvicts()
    {
        // Same bounds and id: the enumeration order does not matter.
        Assert.Equal(0, Target(PanelRect, [Left, Right, LivePanel]));
        Assert.Equal(1, Target(PanelRect, [LivePanel, Left, Right]));
    }

    [Fact]
    public void EvictionTarget_OtherMonitorOnThePanelsOldRect_MovesNothing()
        => Assert.Equal(-1, Target(PanelRect, [Left, Right with { Bounds = PanelRect }]));

    [Fact]
    public void EvictionTarget_PanelAbsent_MovesNothing()
    {
        Assert.Equal(-1, Target(PanelRect, [Left, Right]));
        Assert.Equal(-1, Target(Right.Bounds, [Left, Right]));
    }

    [Fact]
    public void EvictionTarget_PanelAtNewBounds_MovesNothingUntilTheGuardIsRestarted()
    {
        var moved = LivePanel with { Bounds = new(-682, 0, 0, 2560) };
        Assert.Equal(-1, Target(moved.Bounds, [Left, moved]));
        Assert.Equal(-1, Target(PanelRect, [Left, moved, Right with { Bounds = PanelRect }]));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"\\.\DISPLAY3")]
    [InlineData("display3")]
    [InlineData("display-unknown")]
    public void EvictionTarget_NoHardwareId_MovesNothing(string id)
    {
        // Even when both sides agree: DISPLAY3 can be another monitor by now.
        var live = new[] { Left, LivePanel with { Id = id } };
        Assert.Equal(-1, PanelGuardGeometry.EvictionTarget(PanelRect, new(PanelRect, id), live, []));
        Assert.Equal(-1, Target(PanelRect, live));
    }

    [Fact]
    public void EvictionTarget_WindowWithoutMonitor_MovesNothing()
        => Assert.Equal(-1, Target(null, [Left, LivePanel]));

    [Fact]
    public void EvictionTarget_WindowOnAnotherMonitor_MovesNothing()
        => Assert.Equal(-1, Target(Right.Bounds, [Left, Right, LivePanel]));

    [Fact]
    public void EvictionTarget_PrimaryGuarded_TakesFirstUnguarded()
        => Assert.Equal(1, Target(PanelRect, [Left, Right, LivePanel], new PanelGuardGeometry.GuardedPanel(Left.Bounds, Left.Id)));

    [Fact]
    public void EvictionTarget_EveryMonitorGuarded_NoneUntilADisplayAppears()
    {
        Assert.Equal(-1, Target(PanelRect, [LivePanel]));
        Assert.Equal(1, Target(PanelRect, [LivePanel, Left]));
    }

    [Fact]
    public void EvictionTarget_MonitorOnAnAbsentPanelsRect_IsAValidTarget()
        => Assert.Equal(0, Target(PanelRect, [Left, LivePanel], new PanelGuardGeometry.GuardedPanel(Left.Bounds, "DEL41B7-5-abc-0-UID1")));

    [Fact]
    public void EvictionTarget_GuardedMonitorWithUnreadableId_IsNotATarget()
        => Assert.Equal(-1, Target(PanelRect, [Left with { Id = "" }, LivePanel], new PanelGuardGeometry.GuardedPanel(Left.Bounds, Left.Id)));

    [Fact]
    public void WhyNoTarget_NamesTheMissingPiece()
    {
        PanelGuardGeometry.GuardedPanel[] guarded = [Panel];
        Assert.Null(PanelGuardGeometry.WhyNoTarget(Panel, [Left, LivePanel], guarded));
        Assert.Equal("no-target", PanelGuardGeometry.WhyNoTarget(Panel, [LivePanel], guarded));
        Assert.Equal("panel-id-not-confirmed", PanelGuardGeometry.WhyNoTarget(Panel, [Left, LivePanel with { Id = Right.Id }], guarded));
        Assert.Equal("panel-has-no-hardware-id", PanelGuardGeometry.WhyNoTarget(Panel with { Id = "" }, [Left, LivePanel], guarded));
    }
}
