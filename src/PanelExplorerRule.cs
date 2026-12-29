using System;

namespace Nexus.Overlay;

/// <summary>
/// Which explorer.exe windows <see cref="PanelMonitorGuard"/> may move.
/// Explorer also owns the shell's own surfaces (Alt+Tab, Task View, flyouts,
/// popups), whose class names change between Windows builds, so only the
/// windows it opens for the user are listed and every other class is left
/// alone. No Win32 dependency, so unit-testable on any platform.
/// </summary>
internal static class PanelExplorerRule
{
    private static readonly string[] UserWindowClasses =
    {
        "CabinetWClass", "ExploreWClass" /* folders, Control Panel */,
        "OperationStatusWindow" /* copy, move, delete progress */,
        "#32770" /* Run, Properties and other dialogs */,
    };

    /// <summary>Whether to leave the window in place. An unknown process or
    /// class is not taken for a shell surface.</summary>
    public static bool IsShellSurface(string? processName, string windowClass)
    {
        if (!string.Equals(processName, "explorer.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (windowClass.Length == 0) return false;
        foreach (var c in UserWindowClasses)
            if (windowClass.Equals(c, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}
