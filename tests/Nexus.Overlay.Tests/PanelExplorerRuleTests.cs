using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PanelExplorerRuleTests
{
    [Theory]
    [InlineData("CabinetWClass")]
    [InlineData("ExploreWClass")]
    [InlineData("OperationStatusWindow")]
    [InlineData("#32770")]
    public void WindowsExplorerOpensForTheUser_AreMoved(string windowClass)
        => Assert.False(PanelExplorerRule.IsShellSurface("explorer.exe", windowClass));

    [Theory]
    [InlineData("XamlExplorerHostIslandWindow_WASDK")]
    [InlineData("Xaml_WindowedPopupClass")]
    [InlineData("SomeFutureShellSurface")]
    [InlineData("CabinetWClass2")]
    public void OtherExplorerWindows_AreLeft(string windowClass)
        => Assert.True(PanelExplorerRule.IsShellSurface("explorer.exe", windowClass));

    [Theory]
    [InlineData("chrome.exe", "Chrome_WidgetWin_1")]
    [InlineData("notepad.exe", "Xaml_WindowedPopupClass")]
    [InlineData("myexplorer.exe", "SomeFutureShellSurface")]
    public void OtherProcesses_AreMoved_WhateverTheClass(string process, string windowClass)
        => Assert.False(PanelExplorerRule.IsShellSurface(process, windowClass));

    [Fact]
    public void Names_AreComparedIgnoringCase()
    {
        Assert.True(PanelExplorerRule.IsShellSurface("Explorer.EXE", "SomeFutureShellSurface"));
        Assert.False(PanelExplorerRule.IsShellSurface("Explorer.EXE", "cabinetwclass"));
    }

    [Fact]
    public void UnreadableProcessOrClass_IsMoved()
    {
        Assert.False(PanelExplorerRule.IsShellSurface(null, "SomeFutureShellSurface"));
        Assert.False(PanelExplorerRule.IsShellSurface("explorer.exe", ""));
    }
}
