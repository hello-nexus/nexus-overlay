using System;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelStayTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 5, 26, 50, DateTimeKind.Utc);
    private static readonly KioskBounds.Box PanelRect = new(7680, -1568, 8362, 992);
    private static readonly KioskBounds.Box MainRect = new(0, 0, 3840, 2160);

    private static WindowState Panel(string? skip = null, uint pid = 7) => new(WindowPlace.Panel, skip, PanelRect, pid);
    private static WindowState Away(uint pid = 7) => new(WindowPlace.Elsewhere, null, MainRect, pid);
    private static WindowState Hidden => new(WindowPlace.Unknown, "hidden", null, 7);

    // One check every 5 s from T0; a null entry is a check without the window.
    private static (PanelStay? Last, string Logged) Run(params WindowState?[] checks)
    {
        PanelStay? known = null;
        var logged = "";
        for (var i = 0; i < checks.Length; i++)
        {
            if (checks[i] is not { } seen) { known = null; logged += "."; continue; }
            var (next, log) = PanelStay.Step(known, seen, i == 0 ? null : T0.AddSeconds(5 * (i - 1)), T0.AddSeconds(5 * i));
            known = next;
            logged += log ? "L" : ".";
        }
        return (known, logged);
    }

    [Fact]
    public void AWindowIsLoggedOnTheSecondCheckInARowAndOncePerStay()
        => Assert.Equal("..L...", Run(Away(), Panel(), Panel(), Panel(), Panel(), Panel()).Logged);

    [Fact]
    public void OneCheckOnThePanelIsNotAStay()
        => Assert.Equal(".....", Run(Away(), Panel(), Away(), Panel(), Away()).Logged);

    [Fact]
    public void AWindowThatLeavesAndReturnsLogsAgain()
        => Assert.Equal(".L..L", Run(Panel(), Panel(), Away(), Panel(), Panel()).Logged);

    [Theory]
    [InlineData("minimized")]
    [InlineData("cloaked")]
    [InlineData("own")]
    [InlineData("filtered:toolwindow")]
    public void AWindowTheGuardWouldNotMoveIsNeverLogged(string skip)
        => Assert.Equal("...", Run(Panel(skip), Panel(skip), Panel(skip)).Logged);

    [Fact]
    public void TheLineBoundsWhenTheWindowArrived()
        => Assert.Equal(
            "firstSeen=12-22T05:27:00.000 checkBefore=12-22T05:26:55.000 was=elsewhere mon=0,0,3840x2160 lastElsewhere=12-22T05:26:55.000",
            Run(Away(), Away(), Panel(), Panel(), Panel()).Last!.Value.Describe());

    [Fact]
    public void AWindowRestoredOnThePanelSaysItWasMinimizedThere()
        => Assert.Equal(
            "firstSeen=12-22T05:27:00.000 checkBefore=12-22T05:26:55.000 was=panel/minimized mon=7680,-1568,682x2560 lastElsewhere=12-22T05:26:50.000",
            Run(Away(), Panel("minimized"), Panel(), Panel()).Last!.Value.Describe());

    [Fact]
    public void AHiddenWindowKeepsWhenItWasLastElsewhere()
        => Assert.Equal(
            "firstSeen=12-22T05:27:00.000 checkBefore=12-22T05:26:55.000 was=unknown/hidden mon=? lastElsewhere=12-22T05:26:50.000",
            Run(Away(), Hidden, Panel(), Panel()).Last!.Value.Describe());

    [Fact]
    public void AWindowThatWasNotThereSaysSo()
        => Assert.Equal(
            "firstSeen=12-22T05:26:55.000 checkBefore=12-22T05:26:50.000 was=not-seen lastElsewhere=none",
            Run(null, Panel(), Panel()).Last!.Value.Describe());

    [Fact]
    public void AReusedHandleIsANewWindow()
    {
        var (last, logged) = Run(Away(), Panel(), Panel(pid: 8));
        Assert.Equal("...", logged);
        Assert.Contains("was=not-seen lastElsewhere=none", last!.Value.Describe());
    }

    [Fact]
    public void AMoveByTheGuardBetweenChecksEndsTheStay()
    {
        var moved = Run(Panel()).Last!.Value.MovedAway(Away(), T0.AddSeconds(2));
        var (next, log) = PanelStay.Step(moved, Panel(), T0, T0.AddSeconds(5));
        Assert.False(log);
        Assert.Equal(T0.AddSeconds(2), next.LastElsewhere);
        Assert.True(PanelStay.Step(next, Panel(), T0.AddSeconds(5), T0.AddSeconds(10)).Log);
    }

    [Theory]
    [InlineData(0.1, false)]
    [InlineData(3.9, false)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(-60, true)]
    public void ChecksCloseTogetherCountAsOne(double seconds, bool due)
        => Assert.Equal(due, PanelStay.IsDue(T0, T0.AddSeconds(seconds)));

    [Fact]
    public void TheFirstCheckIsDue() => Assert.True(PanelStay.IsDue(null, T0));
}
