using System;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelGuardHistoryTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 5, 26, 50, DateTimeKind.Utc);
    private static readonly KioskBounds.Box PanelRect = new(7680, -1568, 8362, 992);
    private static readonly KioskBounds.Box MainRect = new(0, 0, 3840, 2160);
    private const string OnPanel = " mon=7680,-1568,682x2560";
    private const string OnMain = " mon=0,0,3840x2160";

    private static WindowState Panel(string? skip = null, uint pid = 7) => new(WindowPlace.Panel, skip, PanelRect, pid);
    private static WindowState Away(string? skip = null, uint pid = 7) => new(WindowPlace.Elsewhere, skip, MainRect, pid);

    [Fact]
    public void AMoveAloneShowsAsNoEventAfterASweepThatSawTheWindowElsewhere()
    {
        var h = new PanelGuardHistory(8);
        h.NoteEvent(1, GuardEvent.Show, Away(), T0.AddMinutes(-5));
        h.NoteSweep(1, "Unlock", Away(), false, T0);

        Assert.Equal(
            $"lastEvent=Show@12-22T05:21:50.000 was=elsewhere/movable{OnMain} lastSweep=Unlock@12-22T05:26:50.000 was=elsewhere/movable{OnMain} Show@12-22T05:21:50.000",
            h.Describe(1, 7));
    }

    [Fact]
    public void ARestoreShowsAsAMinimizeEndAfterTheSweep()
    {
        var h = new PanelGuardHistory(8);
        h.NoteSweep(1, "Unlock", Panel("minimized"), false, T0);
        h.NoteEvent(1, GuardEvent.Foreground, Panel("minimized"), T0.AddSeconds(1));
        h.NoteEvent(1, GuardEvent.MinimizeEnd, Panel(), T0.AddSeconds(2));

        var line = h.Describe(1, 7);
        Assert.StartsWith($"lastEvent=MinimizeEnd@12-22T05:26:52.000 was=panel/movable{OnPanel} lastSweep=Unlock@12-22T05:26:50.000 was=panel/minimized{OnPanel}", line);
        Assert.Contains(" Foreground@12-22T05:26:51.000", line);
    }

    [Fact]
    public void AMovedWindowSaysSoAndWhereItEndedUp()
    {
        var h = new PanelGuardHistory(8);
        h.NoteMove(1, "Unlock", Away(), T0);
        h.NoteSweep(1, "Unlock", Panel(), true, T0);

        var line = h.Describe(1, 7);
        Assert.Contains($"lastSweep=Unlock@12-22T05:26:50.000 was=panel/movable{OnPanel} moved", line);
        Assert.Contains($"lastMove=Unlock@12-22T05:26:50.000 after=elsewhere/movable{OnMain}", line);
    }

    [Fact]
    public void AnUnseenWindowSaysNoneWhileNothingWasDropped()
        => Assert.Equal("lastEvent=none lastSweep=none", new PanelGuardHistory(8).Describe(1, 7));

    [Theory]
    [InlineData("hidden")]
    [InlineData("filtered:toolwindow")]
    [InlineData("filtered:shell")]
    public void PopupsOffThePanelNeverPushOutAnAppWindow(string skip)
    {
        var h = new PanelGuardHistory(2);
        h.NoteEvent(1, GuardEvent.Show, Away(), T0);
        for (var i = 0; i < 1000; i++)
            h.NoteEvent(100 + i, GuardEvent.Show, Away(skip), T0.AddSeconds(i));

        Assert.Equal(1, h.Count);
        Assert.StartsWith("lastEvent=Show@12-22T05:26:50.000", h.Describe(1, 7));
        Assert.DoesNotContain("windowsDropped", h.Describe(1, 7));
    }

    [Theory]
    [InlineData("hidden", GuardEvent.Show)]
    [InlineData("cloaked", GuardEvent.Uncloaked)]
    [InlineData("minimized", GuardEvent.MinimizeEnd)]
    public void AnAppWindowIsKeptOnceItAppears(string first, object laterKind)
    {
        var later = (GuardEvent)laterKind;
        var h = new PanelGuardHistory(8);
        h.NoteSweep(1, "Unlock", Away(first), false, T0);
        h.NoteEvent(1, later, Away(), T0.AddSeconds(1));
        Assert.StartsWith($"lastEvent={later}@12-22T05:26:51.000 was=elsewhere/movable", h.Describe(1, 7));
    }

    [Fact]
    public void ATrackedWindowThatHidesIsStillUpdated()
    {
        var h = new PanelGuardHistory(8);
        h.NoteEvent(1, GuardEvent.Show, Away(), T0);
        h.NoteSweep(1, "Unlock", Away("hidden"), false, T0.AddSeconds(1));
        Assert.Contains("lastSweep=Unlock@12-22T05:26:51.000 was=elsewhere/hidden", h.Describe(1, 7));
    }

    [Fact]
    public void ADroppedWindowReadsLostNotNone()
    {
        var h = new PanelGuardHistory(2);
        h.NoteEvent(1, GuardEvent.Show, Away(), T0);
        h.NoteEvent(2, GuardEvent.Show, Away(), T0.AddSeconds(1));
        h.NoteSweep(1, "Unlock", Away(), false, T0.AddSeconds(2));
        h.NoteEvent(3, GuardEvent.Show, Away(), T0.AddSeconds(3));

        Assert.Equal(2, h.Count);
        Assert.Equal("lastEvent=lost lastSweep=lost windowsDropped=1", h.Describe(2, 7));
        Assert.Contains("lastEvent=Show", h.Describe(1, 7));
        // Window 3 came after the drop, so an earlier sweep of it may be gone too.
        Assert.Contains("lastSweep=lost", h.Describe(3, 7));
    }

    [Fact]
    public void AReusedHandleStartsOver()
    {
        var h = new PanelGuardHistory(8);
        h.NoteEvent(1, GuardEvent.Uncloaked, Away(pid: 7), T0);
        Assert.Equal("lastEvent=none lastSweep=none", h.Describe(1, 8));

        h.NoteSweep(1, "Unlock", Away(pid: 8), false, T0.AddSeconds(1));
        Assert.StartsWith("lastEvent=none lastSweep=Unlock", h.Describe(1, 8));
        Assert.DoesNotContain("Uncloaked", h.Describe(1, 8));
    }

    [Fact]
    public void AVanishedWindowKeepsItsHistory()
    {
        var h = new PanelGuardHistory(8);
        h.NoteEvent(1, GuardEvent.Uncloaked, Away(), T0);
        h.NoteEvent(1, GuardEvent.Show, new(WindowPlace.Unknown, "hidden", null, 0), T0.AddSeconds(1));
        Assert.Contains("was=unknown/hidden mon=?", h.Describe(1, 7));
        Assert.Contains("Uncloaked@", h.Describe(1, 7));
    }

    [Fact]
    public void OneWindowCannotUseUpTheLinesOfAnother()
    {
        var b = new LineBudget(perWindow: 2, total: 10);
        Assert.Equal(LineVerdict.Write, b.Take(1));
        Assert.Equal(LineVerdict.WriteLast, b.Take(1));
        Assert.Equal(LineVerdict.Drop, b.Take(1));
        Assert.Equal(LineVerdict.Write, b.Take(2));
    }

    [Fact]
    public void TheTotalStopsEveryWindow()
    {
        var b = new LineBudget(perWindow: 5, total: 2);
        Assert.Equal(LineVerdict.Write, b.Take(1));
        Assert.Equal(LineVerdict.WriteLast, b.Take(2));
        Assert.Equal(LineVerdict.Drop, b.Take(1));
        Assert.Equal(LineVerdict.Drop, b.Take(3));
    }
}
