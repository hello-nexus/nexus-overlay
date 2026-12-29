using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace Nexus.Overlay.Tests;

/// <summary>
/// Real permission checks, so they only do work on Windows. Each one locks a
/// folder the way the service does, then migrates out of it.
/// </summary>
public sealed class LegacyProfileAccessTests : IDisposable
{
    private static readonly string LocalStorage = Path.Combine("EBWebView", "Default", "Local Storage");
    private readonly string _root = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "nexus-lpa-" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(_root, "Nexus");
    private string Legacy => Path.Combine(Data, "DesktopWebView2");
    private string Dest => Path.Combine(_root, "new");

    public LegacyProfileAccessTests()
    {
        Write(Path.Combine(Legacy, LocalStorage, "leveldb", "000003.log"), "token");
        Write(Path.Combine(Legacy, "EBWebView", "Default", "Cache", "x"), "cache");
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) { try { Directory.Delete(_root, true); } catch { } return; }
        // The test user owns everything here, so a reset always gets it back.
        Run("icacls.exe", Data, "/reset", "/T", "/C", "/Q", "/L");
        Run("cmd.exe", "/c", "rd", "/s", "/q", _root);
    }

    [Fact]
    public void The_owner_gets_their_state_back_and_nothing_else_opens_up()
    {
        if (!OperatingSystem.IsWindows()) return;
        Lock();
        if (CanRead(Path.Combine(Legacy, LocalStorage, "leveldb", "000003.log"))) return; // elevated run: nothing is locked out

        Assert.True(Migrate());

        Assert.Equal("token", File.ReadAllText(Path.Combine(Dest, LocalStorage, "leveldb", "000003.log")));
        Assert.True(File.Exists(Path.Combine(Dest, ProfileMigration.MarkerName)));
        Assert.True(CanRead(Path.Combine(Legacy, LocalStorage, "leveldb", "000003.log"))); // old data stays
        Assert.False(CanRead(Path.Combine(Legacy, "EBWebView", "Default", "Cache", "x")));
        Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(Data));
        Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(Legacy));
        Assert.Equal(OnlyMeAdded(), Grantees(Path.Combine(Legacy, LocalStorage, "leveldb", "000003.log")));
    }

    [Theory]
    [InlineData(@"DesktopWebView2")]
    [InlineData(@"DesktopWebView2\EBWebView\Default")]
    [InlineData(@"DesktopWebView2\EBWebView\Default\Local Storage")]
    [InlineData(@"DesktopWebView2\EBWebView\Default\Local Storage\leveldb")]
    public void A_junction_anywhere_on_the_way_is_refused_and_its_target_is_untouched(string junction)
    {
        if (!OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(_root, "outside");
        var link = Path.Combine(Data, junction);
        Directory.Move(link, outside);
        Run("cmd.exe", "/c", "mklink", "/J", link, outside);
        var before = Grantees(outside);
        Lock();

        Migrate();

        Assert.False(Directory.Exists(Path.Combine(Dest, LocalStorage)));
        Assert.Equal(before, Grantees(outside));
    }

    private bool Migrate() =>
        ProfileMigration.Run(Legacy, Dest, ProfileMigration.UiState, null, null,
            OperatingSystem.IsWindows() ? LegacyProfileAccess.Restore : null);

    // Same entries and inheritance as the service's ProtectPrivateDirectory.
    [SupportedOSPlatform("windows")]
    private void Lock()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Data).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static string OnlyMeAdded()
    {
        using var me = WindowsIdentity.GetCurrent();
        return string.Join(",", new[] { "S-1-5-18", "S-1-5-32-544", me.User!.Value }.Order(StringComparer.Ordinal));
    }

    [SupportedOSPlatform("windows")]
    private static string Grantees(string path)
    {
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        return string.Join(",", security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value).Distinct().Order(StringComparer.Ordinal));
    }

    private static bool CanRead(string path)
    {
        try { using var _ = File.OpenRead(path); return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void Run(string exe, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
    }
}
