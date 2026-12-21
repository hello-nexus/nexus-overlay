using System;
using System.Collections.Generic;

namespace Nexus.Overlay;

/// <summary>
/// Geometry for <see cref="PanelMonitorGuard"/>: whether a window is on the
/// panel monitor, and where to drop it when evicted. No Win32
/// dependency, so unit-testable on any platform.
/// </summary>
internal static class PanelGuardGeometry
{
    /// <summary>Whether a window's monitor is the panel; null when Windows reports no monitor.</summary>
    public static bool IsOnPanel(KioskBounds.Box? windowMonitor, KioskBounds.Box panel)
        => windowMonitor == panel;

    /// <summary>
    /// Index of the monitor evicted windows go to: the primary, else the first
    /// other one, never a guarded monitor (guards would bounce windows between
    /// each other). -1 when every monitor is guarded.
    /// </summary>
    public static int FallbackIndex(
        IReadOnlyList<(KioskBounds.Box Bounds, bool Primary)> monitors, IReadOnlyCollection<KioskBounds.Box> guarded)
    {
        var first = -1;
        for (var i = 0; i < monitors.Count; i++)
        {
            var isGuarded = false;
            foreach (var g in guarded) isGuarded |= g == monitors[i].Bounds;
            if (isGuarded) continue;
            if (monitors[i].Primary) return i;
            if (first < 0) first = i;
        }
        return first;
    }

    /// <summary>
    /// Returns the top-left at which to place a window of size
    /// <paramref name="winW"/> × <paramref name="winH"/> so it sits fully
    /// inside the work area. Clamps to the nearest work-area edge, keeping it
    /// on the side it came from. A window larger than the work area in a
    /// dimension pins to that edge's origin.
    /// </summary>
    public static (int Left, int Top) ClampTopLeft(
        int winLeft, int winTop, int winW, int winH,
        int workLeft, int workTop, int workRight, int workBottom)
    {
        int workW = workRight - workLeft;
        int workH = workBottom - workTop;
        int left = winW <= workW ? Math.Clamp(winLeft, workLeft, workRight - winW) : workLeft;
        int top = winH <= workH ? Math.Clamp(winTop, workTop, workBottom - winH) : workTop;
        return (left, top);
    }
}
