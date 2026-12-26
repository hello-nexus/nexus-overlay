using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelGuardRulesTests
{
    private const string AppClass = "WinUIDesktopWin32WindowClass";
    private const string PopupClass = "Xaml_WindowedPopupClass";
    private static readonly KioskBounds.Box Panel = new(2560, 0, 3660, 3840);

    private static bool MayMove(
        string trigger, bool hasOwner = false, bool noActivate = false, bool isFullscreen = false, string windowClass = AppClass)
        => PanelGuardRules.MayMove(Enum.Parse<PanelGuardTrigger>(trigger), hasOwner, noActivate, isFullscreen, windowClass);

    [Theory]
    [InlineData("MinimizeEnd")]
    [InlineData("Uncloaked")]
    public void Return_MovesOnlyAppWindows(string trigger)
    {
        Assert.True(MayMove(trigger));
        Assert.True(MayMove(trigger, windowClass: ""));
        Assert.False(MayMove(trigger, hasOwner: true));
        Assert.False(MayMove(trigger, noActivate: true));
        Assert.False(MayMove(trigger, windowClass: PopupClass));
        Assert.False(MayMove(trigger, windowClass: "xaml_windowedpopupclass"));
    }

    [Theory]
    [InlineData("MinimizeEnd")]
    [InlineData("Uncloaked")]
    public void Return_LeavesAFullscreenGame(string trigger)
        => Assert.False(MayMove(trigger, isFullscreen: PanelGuardRules.IsFullscreen(Panel, Panel, hasFrame: false)));

    [Theory]
    [InlineData("MinimizeEnd")]
    [InlineData("Uncloaked")]
    public void Return_MovesAMaximizedApp(string trigger)
    {
        var maximized = new KioskBounds.Box(Panel.Left - 8, Panel.Top - 8, Panel.Right + 8, Panel.Bottom + 8);
        Assert.True(MayMove(trigger, isFullscreen: PanelGuardRules.IsFullscreen(maximized, Panel, hasFrame: true)));
    }

    [Fact]
    public void Fullscreen_NeedsTheWholeMonitor()
    {
        Assert.True(PanelGuardRules.IsFullscreen(new(Panel.Left - 1, -1, Panel.Right + 1, Panel.Bottom + 1), Panel, false));
        Assert.False(PanelGuardRules.IsFullscreen(new(Panel.Left + 1, 0, Panel.Right, Panel.Bottom), Panel, false));
        Assert.False(PanelGuardRules.IsFullscreen(new(Panel.Left, 1, Panel.Right, Panel.Bottom), Panel, false));
        Assert.False(PanelGuardRules.IsFullscreen(new(Panel.Left, 0, Panel.Right - 1, Panel.Bottom), Panel, false));
        Assert.False(PanelGuardRules.IsFullscreen(new(Panel.Left, 0, Panel.Right, Panel.Bottom - 1), Panel, false));
    }

    [Theory]
    [InlineData("MinimizeEnd")]
    [InlineData("Uncloaked")]
    public void Return_KeepsAnInactiveWindowInactive(string name)
    {
        var trigger = Enum.Parse<PanelGuardTrigger>(name);
        Assert.True(PanelGuardRules.KeepInactive(trigger, isActive: false));
        Assert.False(PanelGuardRules.KeepInactive(trigger, isActive: true));
    }

    [Theory]
    [InlineData("Start")]
    [InlineData("Show")]
    [InlineData("Foreground")]
    [InlineData("MoveEnd")]
    [InlineData("Unlock")]
    [InlineData("DisplayChange")]
    public void OtherTriggers_AreNotLimited(string name)
    {
        Assert.True(MayMove(name, hasOwner: true, noActivate: true, isFullscreen: true, windowClass: PopupClass));
        Assert.False(PanelGuardRules.KeepInactive(Enum.Parse<PanelGuardTrigger>(name), isActive: false));
    }

    // These two hold for every trigger.
    [Theory]
    [InlineData("Progman", true)]
    [InlineData("WorkerW", true)]
    [InlineData("Shell_TrayWnd", true)]
    [InlineData("Shell_SecondaryTrayWnd", true)]
    [InlineData("NotifyIconOverflowWindow", true)]
    [InlineData("Windows.UI.Core.CoreWindow", true)]
    [InlineData("XamlExplorerHostIslandWindow", true)]
    [InlineData("ForegroundStaging", true)]
    [InlineData("MultitaskingViewFrame", true)]
    [InlineData("#32768", true)]
    [InlineData("tooltips_class32", true)]
    [InlineData("ComboLBox", true)]
    [InlineData(AppClass, false)]
    [InlineData("", false)]
    public void MenusTooltipsAndShellWindows_AreLeft(string windowClass, bool left)
        => Assert.Equal(left, PanelGuardRules.IsShellClass(windowClass));

    [Theory]
    [InlineData("LockApp.exe", true)]
    [InlineData("logonui.exe", true)]
    [InlineData("Photos.exe", false)]
    [InlineData(null, false)]
    public void LockScreen_IsLeft(string? process, bool left)
        => Assert.Equal(left, PanelGuardRules.IsLockScreenProcess(process));
}
