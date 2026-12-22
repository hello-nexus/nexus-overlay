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

    public readonly record struct LiveMonitor(KioskBounds.Box Bounds, string Id, bool Primary);

    public readonly record struct GuardedPanel(KioskBounds.Box Bounds, string Id);

    /// <summary>
    /// Index in <paramref name="live"/> of the monitor a window on
    /// <paramref name="windowMonitor"/> is evicted to, or -1 to leave it alone.
    /// Bounds alone do not prove the window is on the panel: when a panel goes
    /// away, Windows can shift another monitor onto its old rect. So the live
    /// monitor at the panel's bounds must also carry the panel's hardware id.
    /// The target is the primary, else the first other monitor, never a guarded
    /// one (guards would bounce windows between each other).
    /// </summary>
    public static int EvictionTarget(
        KioskBounds.Box? windowMonitor, GuardedPanel panel,
        IReadOnlyList<LiveMonitor> live, IReadOnlyCollection<GuardedPanel> guarded)
    {
        if (!IsOnPanel(windowMonitor, panel.Bounds) || !DisplayIdentity.IsHardwareId(panel.Id)) return -1;

        var confirmed = false;
        var target = -1;
        for (var i = 0; i < live.Count; i++)
        {
            var m = live[i];
            if (m.Bounds == panel.Bounds && m.Id == panel.Id) confirmed = true;
            if (IsGuarded(m, panel) || AnyGuards(m, guarded)) continue;
            if (target < 0 || (m.Primary && !live[target].Primary)) target = i;
        }
        return confirmed ? target : -1;
    }

    /// <summary>For the log: why <see cref="EvictionTarget"/> leaves a window on the panel, or null when it has a target.</summary>
    public static string? WhyNoTarget(GuardedPanel panel, IReadOnlyList<LiveMonitor> live, IReadOnlyCollection<GuardedPanel> guarded)
    {
        if (!DisplayIdentity.IsHardwareId(panel.Id)) return "panel-has-no-hardware-id";
        if (EvictionTarget(panel.Bounds, panel, live, guarded) >= 0) return null;
        foreach (var m in live)
            if (m.Bounds == panel.Bounds && m.Id == panel.Id) return "no-target";
        return "panel-id-not-confirmed";
    }

    private static bool AnyGuards(LiveMonitor m, IReadOnlyCollection<GuardedPanel> guarded)
    {
        foreach (var g in guarded) if (IsGuarded(m, g)) return true;
        return false;
    }

    // Bounds decide only when an id is missing: an absent panel's old rect must
    // not rule out the monitor that took it over.
    private static bool IsGuarded(LiveMonitor m, GuardedPanel g)
        => m.Id == g.Id
            || (m.Bounds == g.Bounds && !(DisplayIdentity.IsHardwareId(m.Id) && DisplayIdentity.IsHardwareId(g.Id)));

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
