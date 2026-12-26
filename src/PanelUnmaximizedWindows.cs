using System;
using System.Collections.Generic;

namespace Nexus.Overlay;

/// <summary>
/// Windows <see cref="PanelMonitorGuard"/> moved off the panel and left
/// unmaximized because they were not active. When the user restores a
/// maximized window, its restore event can be handled before its foreground
/// event; the foreground event then maximizes it again. No Win32 dependency,
/// so unit-testable on any platform.
/// </summary>
internal sealed class PanelUnmaximizedWindows
{
    public const int Capacity = 16;

    private readonly List<(IntPtr Hwnd, uint Pid, KioskBounds.Box Rect)> _windows = new();

    public int Count => _windows.Count;

    /// <param name="rect">Where the guard left the window.</param>
    public void Remember(IntPtr hwnd, uint pid, KioskBounds.Box rect)
    {
        Forget(hwnd);
        if (_windows.Count == Capacity) _windows.RemoveAt(0);
        _windows.Add((hwnd, pid, rect));
    }

    public void Forget(IntPtr hwnd) => _windows.RemoveAll(w => w.Hwnd == hwnd);

    public void Clear() => _windows.Clear();

    /// <summary>Whether to maximize the window on its foreground event. Either
    /// way it is forgotten. A handle can be reused, so the process must match
    /// too; another position or size means it was moved since. A window that
    /// lost the foreground again is left, because maximizing activates.</summary>
    public bool TakeForMaximize(
        IntPtr hwnd, uint pid, KioskBounds.Box rect, bool isActive, bool isMinimized, bool isOnPanel)
    {
        var i = _windows.FindIndex(w => w.Hwnd == hwnd);
        if (i < 0) return false;
        var left = _windows[i];
        _windows.RemoveAt(i);
        return left.Pid == pid && left.Rect == rect && isActive && !isMinimized && !isOnPanel;
    }
}
