using System;
using System.Collections.Generic;

namespace Nexus.Overlay;

/// <summary>
/// Windows that sat on the panel when the user switched to another virtual
/// desktop. <see cref="PanelMonitorGuard"/> leaves them there when they come
/// back. A cloaked window counts only on a clear answer that it is on another
/// desktop; an app that went to the background is still on the current one.
/// No Win32 dependency, so unit-testable on any platform.
/// </summary>
internal sealed class PanelSwitchedAwayWindows
{
    public const int Capacity = 32;

    /// <summary>The foreground event of the window Windows activates, and the
    /// child shows of a packaged app, follow the return within this time.</summary>
    public const int ReturnMs = 1000;

    private enum State { Asked, Asking, Away, Back }

    private sealed class Entry
    {
        public required IntPtr Hwnd;
        public required uint Pid;
        public State State;
        public uint BackAt;
    }

    /// <summary>One question; a later one about the same window is another.</summary>
    public sealed class Question
    {
        internal required object Entry;
        public required IntPtr Hwnd;
        public required uint Pid;
    }

    private readonly List<Entry> _windows = new();

    public int Count => _windows.Count;

    public void Ask(IntPtr hwnd, uint pid)
    {
        Forget(hwnd);
        if (_windows.Count == Capacity) _windows.RemoveAt(0);
        _windows.Add(new Entry { Hwnd = hwnd, Pid = pid });
    }

    public Question? NextQuestion()
    {
        if (_windows.Find(w => w.State == State.Asked) is not { } entry) return null;
        entry.State = State.Asking;
        return new Question { Entry = entry, Hwnd = entry.Hwnd, Pid = entry.Pid };
    }

    /// <param name="onCurrentDesktop">Null when unknown.</param>
    /// <param name="ownerPid">Who owns the handle now, 0 for nobody.</param>
    public void Answer(Question question, bool? onCurrentDesktop, uint ownerPid)
    {
        // Gone when the window came back, or was asked about again, meanwhile.
        var i = _windows.FindIndex(w => ReferenceEquals(w, question.Entry));
        if (i < 0) return;
        if (onCurrentDesktop == false && ownerPid == question.Pid) _windows[i].State = State.Away;
        else _windows.RemoveAt(i);
    }

    /// <summary>Whether to leave the window where it is on its uncloak event.</summary>
    /// <param name="at">Event time: 32-bit milliseconds, which wrap.</param>
    public bool TakeReturn(IntPtr hwnd, uint pid, uint at)
    {
        var i = _windows.FindIndex(w => w.Hwnd == hwnd);
        if (i < 0) return false;
        var window = _windows[i];
        if (window.State != State.Away || window.Pid != pid)
        {
            _windows.RemoveAt(i);
            return false;
        }
        window.State = State.Back;
        window.BackAt = at;
        return true;
    }

    /// <summary>Whether an event still belongs to the window's return.</summary>
    public bool IsReturning(IntPtr hwnd, uint pid, uint at)
    {
        var i = _windows.FindIndex(w => w.Hwnd == hwnd && w.State == State.Back);
        if (i < 0) return false;
        var since = unchecked((int)(at - _windows[i].BackAt));
        if (_windows[i].Pid == pid && since is >= -ReturnMs and <= ReturnMs) return true;
        _windows.RemoveAt(i);
        return false;
    }

    public void Forget(IntPtr hwnd) => _windows.RemoveAll(w => w.Hwnd == hwnd);

    /// <summary>Drops windows whose handle is gone or belongs to another process.</summary>
    public void Prune(Func<IntPtr, uint> ownerPid) => _windows.RemoveAll(w => ownerPid(w.Hwnd) != w.Pid);

    public void Clear() => _windows.Clear();
}
