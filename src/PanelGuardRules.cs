using System;

namespace Nexus.Overlay;

/// <summary>What made <see cref="PanelMonitorGuard"/> look at a window. The names appear in the log.</summary>
internal enum PanelGuardTrigger { Start, Show, Foreground, MoveEnd, Unlock, DisplayChange, MinimizeEnd, Uncloaked, Cloaked }

/// <summary>
/// Which windows <see cref="PanelMonitorGuard"/> leaves on the panel. No Win32
/// dependency, so unit-testable on any platform.
/// </summary>
internal static class PanelGuardRules
{
    // Shell-owned surfaces that must never be relocated. Moving the desktop,
    // a taskbar, the Start/Search/Task-View UI, or a transient menu/tooltip
    // either breaks the shell or produces a visible glitch; the shell also
    // pins most of these to the primary monitor regardless.
    private static readonly string[] ShellClasses =
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "ForegroundStaging", "MultitaskingViewFrame",
        "#32768" /* menus */, "tooltips_class32", "ComboLBox",
    };

    public static bool IsShellClass(ReadOnlySpan<char> windowClass)
    {
        foreach (var skip in ShellClasses)
            if (windowClass.SequenceEqual(skip)) return true;
        return false;
    }

    public static bool IsLockScreenProcess(string? name)
        => string.Equals(name, "LockApp.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "LogonUI.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the window covers its whole monitor without a frame, as
    /// a fullscreen game does. A maximized app also covers a panel that has no
    /// taskbar, but keeps its frame styles.</summary>
    public static bool IsFullscreen(KioskBounds.Box window, KioskBounds.Box monitor, bool hasFrame)
        => !hasFrame
            && window.Left <= monitor.Left && window.Top <= monitor.Top
            && window.Right >= monitor.Right && window.Bottom >= monitor.Bottom;

    // Restored from minimized or uncloaked. Both can happen without the user
    // touching the window, hence the extra limits below.
    public static bool IsReturn(PanelGuardTrigger trigger)
        => trigger is PanelGuardTrigger.MinimizeEnd or PanelGuardTrigger.Uncloaked;

    /// <summary>Whether the trigger may move this window. A return moves only
    /// app windows: no popup, no helper of another window, nothing fullscreen.</summary>
    public static bool MayMove(
        PanelGuardTrigger trigger, bool hasOwner, bool noActivate, bool isFullscreen, string windowClass)
        => !IsReturn(trigger)
            || (!hasOwner && !noActivate && !isFullscreen
                && !windowClass.Equals("Xaml_WindowedPopupClass", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a maximized window must be moved without activating it.
    /// It then stays unmaximized, because maximizing activates; see <see cref="PanelUnmaximizedWindows"/>.</summary>
    public static bool KeepInactive(PanelGuardTrigger trigger, bool isActive)
        => IsReturn(trigger) && !isActive;
}
