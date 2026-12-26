using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelUnmaximizedWindowsTests
{
    private const uint Pid = 7;
    private static readonly IntPtr Window = 0x1234;
    private static readonly KioskBounds.Box Rect = new(100, 100, 900, 700);

    private static PanelUnmaximizedWindows AfterReturn()
    {
        var windows = new PanelUnmaximizedWindows();
        windows.Remember(Window, Pid, Rect);
        return windows;
    }

    private static bool Foreground(
        PanelUnmaximizedWindows windows, uint pid = Pid, KioskBounds.Box? rect = null,
        bool isActive = true, bool isMinimized = false, bool isOnPanel = false)
        => windows.TakeForMaximize(Window, pid, rect ?? Rect, isActive, isMinimized, isOnPanel);

    [Fact]
    public void ReturnThenForeground_MaximizesOnce()
    {
        var windows = AfterReturn();
        Assert.True(Foreground(windows));
        Assert.False(Foreground(windows));
        Assert.Equal(0, windows.Count);
    }

    [Fact]
    public void ForegroundWithoutAReturn_DoesNothing()
        => Assert.False(Foreground(new PanelUnmaximizedWindows()));

    [Fact]
    public void AnotherWindowsForeground_KeepsTheEntry()
    {
        var windows = AfterReturn();
        Assert.False(windows.TakeForMaximize(0x9999, Pid, Rect, isActive: true, isMinimized: false, isOnPanel: false));
        Assert.True(Foreground(windows));
    }

    [Fact]
    public void MovedOrResizedInBetween_IsLeftAndForgotten()
    {
        foreach (var rect in new KioskBounds.Box[] { new(101, 100, 901, 700), new(100, 100, 901, 700), new(100, 100, 900, 701) })
        {
            var windows = AfterReturn();
            Assert.False(Foreground(windows, rect: rect));
            Assert.False(Foreground(windows));
        }
    }

    [Fact]
    public void MoveEndInBetween_Forgets_EvenAtTheSamePlace()
    {
        var windows = AfterReturn();
        windows.Forget(Window);
        Assert.False(Foreground(windows));
    }

    [Fact]
    public void ReusedHandle_IsLeftAndForgotten()
    {
        var windows = AfterReturn();
        Assert.False(Foreground(windows, pid: Pid + 1));
        Assert.False(Foreground(windows));
    }

    [Fact]
    public void InactiveMinimizedOrBackOnThePanel_IsLeftAndForgotten()
    {
        var windows = AfterReturn();
        Assert.False(Foreground(windows, isActive: false));
        Assert.False(Foreground(windows));

        windows = AfterReturn();
        Assert.False(Foreground(windows, isMinimized: true));
        Assert.False(Foreground(windows));

        windows = AfterReturn();
        Assert.False(Foreground(windows, isOnPanel: true));
        Assert.False(Foreground(windows));
    }

    [Fact]
    public void ReturningAgain_ReplacesTheEntry()
    {
        var windows = AfterReturn();
        var later = new KioskBounds.Box(0, 0, 800, 600);
        windows.Remember(Window, Pid, later);
        Assert.Equal(1, windows.Count);
        Assert.True(Foreground(windows, rect: later));
    }

    [Fact]
    public void Memory_IsBoundedAndDropsTheOldest()
    {
        var windows = AfterReturn();
        for (var i = 1; i <= PanelUnmaximizedWindows.Capacity; i++) windows.Remember(0x9000 + i, Pid, Rect);
        Assert.Equal(PanelUnmaximizedWindows.Capacity, windows.Count);
        Assert.False(Foreground(windows));
        windows.Clear();
        Assert.Equal(0, windows.Count);
    }
}
