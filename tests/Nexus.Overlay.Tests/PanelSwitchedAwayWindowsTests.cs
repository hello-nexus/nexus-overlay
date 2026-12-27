using System;
using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelSwitchedAwayWindowsTests
{
    private static readonly IntPtr Window = 0x100;
    private const uint Pid = 7;

    private readonly PanelSwitchedAwayWindows _windows = new();

    private void Cloak(bool? onCurrentDesktop, IntPtr? hwnd = null)
    {
        _windows.Ask(hwnd ?? Window, Pid);
        _windows.Answer(_windows.NextQuestion()!, onCurrentDesktop, Pid);
    }

    [Fact]
    public void AWindowOnAnotherDesktopStaysOnce()
    {
        Cloak(onCurrentDesktop: false);
        Assert.True(_windows.TakeReturn(Window, Pid, 1000));
        Assert.False(_windows.TakeReturn(Window, Pid, 1001));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void WithoutAClearNoTheWindowIsMoved(bool? answer)
    {
        Cloak(answer);
        Assert.Equal(0, _windows.Count);
        Assert.False(_windows.TakeReturn(Window, Pid, 1000));
    }

    [Fact]
    public void AWindowThatWasNeverAskedAboutIsMoved()
        => Assert.False(_windows.TakeReturn(Window, Pid, 1000));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReturnBeforeTheAnswerIsMovedAndTheAnswerIsDropped(bool asking)
    {
        _windows.Ask(Window, Pid);
        var question = asking ? _windows.NextQuestion() : null;
        Assert.False(_windows.TakeReturn(Window, Pid, 1000));
        if (question is not null) _windows.Answer(question, false, Pid);
        Assert.Null(_windows.NextQuestion());
        Assert.False(_windows.TakeReturn(Window, Pid, 1001));
    }

    [Fact]
    public void AnAnswerToAnEarlierQuestionDoesNotCount()
    {
        _windows.Ask(Window, Pid);
        var first = _windows.NextQuestion()!;
        _windows.TakeReturn(Window, Pid, 1000);
        _windows.Ask(Window, Pid);
        _windows.Answer(first, false, Pid);
        Assert.False(_windows.TakeReturn(Window, Pid, 1001));
    }

    [Fact]
    public void EachWindowIsAskedAboutOnce()
    {
        _windows.Ask(1, Pid);
        _windows.Ask(2, Pid);
        Assert.Equal(1, _windows.NextQuestion()!.Hwnd);
        Assert.Equal(2, _windows.NextQuestion()!.Hwnd);
        Assert.Null(_windows.NextQuestion());
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(8u)]
    public void AHandleThatChangedOwnerDuringTheQuestionIsDropped(uint owner)
    {
        _windows.Ask(Window, Pid);
        _windows.Answer(_windows.NextQuestion()!, false, owner);
        Assert.Equal(0, _windows.Count);
    }

    [Fact]
    public void AHandleOfAnotherProcessIsMoved()
    {
        Cloak(onCurrentDesktop: false);
        Assert.False(_windows.TakeReturn(Window, 8, 1000));
        Assert.Equal(0, _windows.Count);
    }

    [Fact]
    public void ActivationRightAfterTheReturnBelongsToIt()
    {
        Cloak(onCurrentDesktop: false);
        Assert.False(_windows.IsReturning(Window, Pid, 999));
        _windows.TakeReturn(Window, Pid, 1000);
        Assert.True(_windows.IsReturning(Window, Pid, 1012));
        Assert.True(_windows.IsReturning(Window, Pid, 1000 + PanelSwitchedAwayWindows.ReturnMs));
        Assert.False(_windows.IsReturning(Window, Pid, 1001 + PanelSwitchedAwayWindows.ReturnMs));
        Assert.Equal(0, _windows.Count);
    }

    [Fact]
    public void AnotherWindowOrOwnerIsNotReturning()
    {
        Cloak(onCurrentDesktop: false);
        _windows.TakeReturn(Window, Pid, 1000);
        Assert.False(_windows.IsReturning(0x200, Pid, 1001));
        Assert.False(_windows.IsReturning(Window, 8, 1001));
    }

    [Fact]
    public void TheEventClockMayWrap()
    {
        Cloak(onCurrentDesktop: false);
        _windows.TakeReturn(Window, Pid, uint.MaxValue - 5);
        Assert.True(_windows.IsReturning(Window, Pid, 4));
    }

    [Fact]
    public void AForgottenWindowIsMoved()
    {
        Cloak(onCurrentDesktop: false);
        _windows.Forget(Window);
        Assert.False(_windows.TakeReturn(Window, Pid, 1000));
    }

    [Fact]
    public void PruneDropsGoneAndReusedHandles()
    {
        Cloak(false, 1);
        Cloak(false, 2);
        Cloak(false, 3);
        _windows.Prune(hwnd => hwnd == 1 ? Pid : hwnd == 2 ? 0u : 8u);
        Assert.Equal(1, _windows.Count);
        Assert.True(_windows.TakeReturn(1, Pid, 1000));
    }

    [Fact]
    public void TheOldestWindowGoesWhenFull()
    {
        for (var i = 1; i <= PanelSwitchedAwayWindows.Capacity + 1; i++) Cloak(false, i);
        Assert.Equal(PanelSwitchedAwayWindows.Capacity, _windows.Count);
        Assert.False(_windows.TakeReturn(1, Pid, 1000));
        Assert.True(_windows.TakeReturn(2, Pid, 1000));
    }

    [Fact]
    public void AnAnswerAfterClearIsDropped()
    {
        _windows.Ask(Window, Pid);
        var question = _windows.NextQuestion()!;
        _windows.Clear();
        _windows.Answer(question, false, Pid);
        Assert.Equal(0, _windows.Count);
    }
}
