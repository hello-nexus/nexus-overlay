using System;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelGuardHistoryTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 5, 26, 50, DateTimeKind.Utc);
    private static readonly WindowState Movable = new(WindowPlace.Panel, null);
    private static readonly WindowState Away = new(WindowPlace.Elsewhere, null);

    [Fact]
    public void AMoveAloneShowsAsNoEventAfterASweepThatSawTheWindowElsewhere()
    {
        var h = new PanelGuardHistory(8);
        h.NoteEvent(1, GuardEvent.Show, Away, T0.AddMinutes(-5));
        h.NoteSweep(1, "Unlock", Away, T0);

        Assert.Equal(
            "lastEvent=Show@12-22T05:21:50.000 was=elsewhere/movable lastSweep=Unlock@12-22T05:26:50.000 was=elsewhere/movable Show@12-22T05:21:50.000",
            h.Describe(1));
    }

    [Fact]
    public void ARestoreShowsAsAMinimizeEndAfterTheSweep()
    {
        var h = new PanelGuardHistory(8);
        h.NoteSweep(1, "Unlock", new(WindowPlace.Panel, "minimized"), T0);
        h.NoteEvent(1, GuardEvent.Foreground, new(WindowPlace.Panel, "minimized"), T0.AddSeconds(1));
        h.NoteEvent(1, GuardEvent.MinimizeEnd, Movable, T0.AddSeconds(2));

        var line = h.Describe(1);
        Assert.StartsWith("lastEvent=MinimizeEnd@12-22T05:26:52.000 was=panel/movable lastSweep=Unlock@12-22T05:26:50.000 was=panel/minimized", line);
        Assert.Contains(" Foreground@12-22T05:26:51.000", line);
    }

    [Fact]
    public void ACloakedWindowKeepsTheReasonTheSweepSkippedItFor()
    {
        var h = new PanelGuardHistory(8);
        h.NoteSweep(1, "Start", new(WindowPlace.Panel, "cloaked"), T0);
        Assert.Contains("was=panel/cloaked", h.Describe(1));
        Assert.StartsWith("lastEvent=none", h.Describe(1));
    }

    [Fact]
    public void AnUnseenWindowSaysSo()
        => Assert.Equal("lastEvent=none lastSweep=none", new PanelGuardHistory(8).Describe(1));

    [Fact]
    public void TheWindowSeenLongestAgoIsDroppedFirst()
    {
        var h = new PanelGuardHistory(2);
        h.NoteEvent(1, GuardEvent.Show, Away, T0);
        h.NoteEvent(2, GuardEvent.Show, Away, T0.AddSeconds(1));
        h.NoteSweep(1, "Unlock", Away, T0.AddSeconds(2));
        h.NoteEvent(3, GuardEvent.Show, Away, T0.AddSeconds(3));

        Assert.Equal(2, h.Count);
        Assert.Equal("lastEvent=none lastSweep=none", h.Describe(2));
        Assert.Contains("lastEvent=Show", h.Describe(1));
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
