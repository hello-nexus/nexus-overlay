using System;
using System.Collections.Generic;

namespace Nexus.Overlay;

/// <summary>
/// Windows <see cref="PanelMonitorGuard"/> moved off the panel and left
/// unmaximized because they were not active. When the user restores a
/// maximized window, its restore event can be handled before its foreground
/// event; that foreground event then maximizes it again. No Win32 dependency,
/// so unit-testable on any platform.
/// </summary>
internal sealed class PanelUnmaximizedWindows
{
    public const int Capacity = 16;

    /// <summary>Long enough for the foreground event of the same restore, too
    /// short for a later click on the window.</summary>
    public const long LifetimeMs = 2000;

    private readonly List<(IntPtr Hwnd, uint Pid, long At)> _windows = new();

    public int Count => _windows.Count;

    /// <param name="now">Milliseconds on a 64-bit monotonic clock, which does not wrap.</param>
    public void Remember(IntPtr hwnd, uint pid, long now)
    {
        Forget(hwnd);
        if (_windows.Count == Capacity) _windows.RemoveAt(0);
        _windows.Add((hwnd, pid, now));
    }

    public void Forget(IntPtr hwnd) => _windows.RemoveAll(w => w.Hwnd == hwnd);

    public void Clear() => _windows.Clear();

    /// <summary>The window at the moment its foreground event is handled.</summary>
    public readonly record struct State(uint Pid, bool IsActive, bool IsMinimized, bool IsOnPanel, bool ButtonHeld);

    /// <summary>Whether to maximize the window on its foreground event. Either
    /// way it is forgotten. <paramref name="refused"/> is the reason when a
    /// remembered window is left as it is, else null.</summary>
    public bool TakeForMaximize(IntPtr hwnd, long now, State state, out string? refused)
    {
        refused = null;
        var i = _windows.FindIndex(w => w.Hwnd == hwnd);
        if (i < 0) return false;
        var left = _windows[i];
        _windows.RemoveAt(i);
        refused = now - left.At > LifetimeMs ? "expired"
            : left.Pid != state.Pid ? "other-process" // the handle was reused
            : !state.IsActive ? "inactive" // maximizing would take the foreground
            : state.IsMinimized ? "minimized"
            : state.IsOnPanel ? "on-panel"
            : state.ButtonHeld ? "button-held" // it would maximize under a drag
            : null;
        return refused is null;
    }
}
