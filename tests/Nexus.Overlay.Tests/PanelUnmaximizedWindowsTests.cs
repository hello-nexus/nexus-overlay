using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelUnmaximizedWindowsTests
{
    private const uint Pid = 7;
    private const long Moved = 50_000;
    private static readonly IntPtr Window = 0x1234;
    private static readonly PanelUnmaximizedWindows.State Active =
        new(Pid, IsActive: true, IsMinimized: false, IsOnPanel: false, ButtonHeld: false);

    private static PanelUnmaximizedWindows AfterReturn(long at = Moved)
    {
        var windows = new PanelUnmaximizedWindows();
        windows.Remember(Window, Pid, at);
        return windows;
    }

    private static void AssertRefusedOnce(PanelUnmaximizedWindows windows, long now, PanelUnmaximizedWindows.State state, string reason)
    {
        Assert.False(windows.TakeForMaximize(Window, now, state, out var refused));
        Assert.Equal(reason, refused);
        Assert.False(windows.TakeForMaximize(Window, now, Active, out refused));
        Assert.Null(refused);
    }

    // The size is not an input: an app that resizes itself for another display
    // scale is still maximized.
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(2000)]
    public void ForegroundWithinTwoSeconds_MaximizesOnce(long later)
    {
        var windows = AfterReturn();
        Assert.True(windows.TakeForMaximize(Window, Moved + later, Active, out var refused));
        Assert.Null(refused);
        Assert.False(windows.TakeForMaximize(Window, Moved + later, Active, out _));
        Assert.Equal(0, windows.Count);
    }

    [Theory]
    [InlineData(2001)]
    [InlineData(3_600_000)]
    [InlineData((1L << 32) + 10)]
    public void ForegroundLater_IsRefusedAndForgotten(long later)
        => AssertRefusedOnce(AfterReturn(), Moved + later, Active, "expired");

    [Theory]
    [InlineData((long)int.MaxValue)]
    [InlineData((long)uint.MaxValue)]
    public void The32BitTickLimits_ChangeNothing(long limit)
    {
        Assert.True(AfterReturn(limit - 500).TakeForMaximize(Window, limit + 500, Active, out _));
        AssertRefusedOnce(AfterReturn(limit - 500), limit + 1501, Active, "expired");
    }

    [Fact]
    public void OtherConditions_AreRefusedAndForgotten()
    {
        AssertRefusedOnce(AfterReturn(), Moved, Active with { Pid = Pid + 1 }, "other-process");
        AssertRefusedOnce(AfterReturn(), Moved, Active with { IsActive = false }, "inactive");
        AssertRefusedOnce(AfterReturn(), Moved, Active with { IsMinimized = true }, "minimized");
        AssertRefusedOnce(AfterReturn(), Moved, Active with { IsOnPanel = true }, "on-panel");
        AssertRefusedOnce(AfterReturn(), Moved, Active with { ButtonHeld = true }, "button-held");
    }

    [Fact]
    public void ForegroundWithoutAReturn_DoesNothingAndGivesNoReason()
    {
        Assert.False(new PanelUnmaximizedWindows().TakeForMaximize(Window, Moved, Active, out var refused));
        Assert.Null(refused);
    }

    [Fact]
    public void AnotherWindowsForeground_KeepsTheEntry()
    {
        var windows = AfterReturn();
        Assert.False(windows.TakeForMaximize(0x9999, Moved, Active, out var refused));
        Assert.Null(refused);
        Assert.True(windows.TakeForMaximize(Window, Moved, Active, out _));
    }

    [Fact]
    public void MoveOrResizeEnd_Forgets()
    {
        var windows = AfterReturn();
        windows.Forget(Window);
        Assert.False(windows.TakeForMaximize(Window, Moved, Active, out var refused));
        Assert.Null(refused);
    }

    [Fact]
    public void ReturningAgain_StartsTheTimeAgain()
    {
        var windows = AfterReturn();
        windows.Remember(Window, Pid, Moved + 5000);
        Assert.Equal(1, windows.Count);
        Assert.True(windows.TakeForMaximize(Window, Moved + 6000, Active, out _));
    }

    [Fact]
    public void Memory_IsBoundedAndDropsTheOldest()
    {
        var windows = AfterReturn();
        for (var i = 1; i <= PanelUnmaximizedWindows.Capacity; i++) windows.Remember(0x9000 + i, Pid, Moved);
        Assert.Equal(PanelUnmaximizedWindows.Capacity, windows.Count);
        Assert.False(windows.TakeForMaximize(Window, Moved, Active, out _));
        windows.Clear();
        Assert.Equal(0, windows.Count);
    }
}
