using System.IO;
using Xunit;

namespace Nexus.Overlay.Tests;

public sealed class UserDataPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-udp-" + Guid.NewGuid().ToString("N"));

    public UserDataPathsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static readonly ProfileMigration.StateItem[] Ui = ProfileMigration.UiState;
    private static readonly ProfileMigration.StateItem[] Widget = ProfileMigration.WidgetState;

    [Fact]
    public void LogsDir_is_under_the_nexus_root()
        => Assert.Equal(Path.Combine("x", "Nexus", "logs"), UserDataPaths.LogsDir("x"));

    [Fact]
    public void Only_the_widget_set_carries_cookies_and_the_crypt_key()
    {
        var local = Path.Combine("EBWebView", "Local State");
        var net = Path.Combine("EBWebView", "Default", "Network");
        Assert.DoesNotContain(Ui, i => i.Rel == local || i.Rel == net);
        Assert.Contains(Widget, i => i.Rel == local && i.RequiresDecryptableKey);
        Assert.Contains(Widget, i => i.Rel == net && i.After == local);
    }

    [Fact]
    public void Migration_copies_state_dirs_and_skips_lock_and_caches()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        var ls = Path.Combine("EBWebView", "Default", "Local Storage", "leveldb");
        Write(Path.Combine(legacy, ls, "000003.log"), "token");
        Write(Path.Combine(legacy, ls, "LOCK"), "");
        Write(Path.Combine(legacy, "EBWebView", "Default", "IndexedDB", "a", "1.ldb"), "idb");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Cache", "x"), "cache");

        Assert.True(ProfileMigration.Run(legacy, dest, Ui));

        Assert.Equal("token", File.ReadAllText(Path.Combine(dest, ls, "000003.log")));
        Assert.Equal("idb", File.ReadAllText(Path.Combine(dest, "EBWebView", "Default", "IndexedDB", "a", "1.ldb")));
        Assert.False(File.Exists(Path.Combine(dest, ls, "LOCK")));
        Assert.False(Directory.Exists(Path.Combine(dest, "EBWebView", "Default", "Cache")));
        Assert.True(File.Exists(Path.Combine(dest, ProfileMigration.MarkerName)));
        Assert.True(Directory.Exists(legacy));
    }

    [Fact]
    public void Migration_restores_each_item_before_copying_it()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        var hidden = Path.Combine(_root, "hidden");
        var ls = Path.Combine("EBWebView", "Default", "Local Storage");
        Write(Path.Combine(hidden, ls, "a"), "token");

        // The locked folder reads as missing until the item is restored.
        LegacyAccess Restore(string src)
        {
            if (!src.EndsWith("Local Storage", StringComparison.Ordinal)) return LegacyAccess.Absent;
            Directory.CreateDirectory(Path.GetDirectoryName(src)!);
            Directory.Move(Path.Combine(hidden, ls), src);
            return LegacyAccess.Ready;
        }

        Assert.True(ProfileMigration.Run(legacy, dest, Ui, null, null, Restore));
        Assert.Equal("token", File.ReadAllText(Path.Combine(dest, ls, "a")));
        Assert.True(File.Exists(Path.Combine(dest, ProfileMigration.MarkerName)));
    }

    [Fact]
    public void A_refused_item_is_skipped_once_and_logged_without_paths()
    {
        var dest = Path.Combine(_root, "new");
        var log = new List<string>();
        var calls = 0;
        LegacyAccess Restore(string src) { calls++; return LegacyAccess.Refused; }

        Assert.True(ProfileMigration.Run(Path.Combine(_root, "legacy"), dest, Ui, log.Add, null, Restore));
        Assert.False(ProfileMigration.Run(Path.Combine(_root, "legacy"), dest, Ui, log.Add, null, Restore));

        Assert.Equal(Ui.Length, calls);
        Assert.Equal(Ui.Length, log.Count(l => l.Contains("skipped")));
        Assert.DoesNotContain(log, l => l.Contains(_root));
    }

    [Fact]
    public void No_legacy_state_leaves_no_marker_and_a_failed_restore_retries()
    {
        var dest = Path.Combine(_root, "new");
        var marker = Path.Combine(dest, ProfileMigration.MarkerName);

        Assert.False(ProfileMigration.Run(Path.Combine(_root, "legacy"), dest, Ui, null, null, _ => LegacyAccess.Absent));
        Assert.False(File.Exists(marker));
        Assert.False(ProfileMigration.Run(Path.Combine(_root, "legacy"), dest, Ui, null, null, _ => throw new IOException("busy")));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Nothing_is_restored_for_an_item_the_new_profile_already_has()
    {
        var dest = Path.Combine(_root, "new");
        foreach (var item in Ui) Write(Path.Combine(dest, item.Rel, "a"), "new");

        var calls = 0;

        ProfileMigration.Run(Path.Combine(_root, "legacy"), dest, Ui, null, null, _ => { calls++; return LegacyAccess.Ready; });

        Assert.Equal(0, calls);
    }

    [Fact]
    public void Widget_migration_copies_local_state_file_and_network_cookies()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        Write(Path.Combine(legacy, "EBWebView", "Local State"), "crypt-key");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Network", "Cookies"), "jar");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Network", "Cookies-journal"), "j");

        Assert.True(ProfileMigration.Run(legacy, dest, Widget));

        Assert.Equal("crypt-key", File.ReadAllText(Path.Combine(dest, "EBWebView", "Local State")));
        Assert.Equal("jar", File.ReadAllText(Path.Combine(dest, "EBWebView", "Default", "Network", "Cookies")));
        Assert.True(File.Exists(Path.Combine(dest, "EBWebView", "Default", "Network", "Cookies-journal")));
    }

    [Fact]
    public void Cookies_are_not_copied_when_the_crypt_key_cannot_be_decrypted()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        Write(Path.Combine(legacy, "EBWebView", "Local State"), "key");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Network", "Cookies"), "jar");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Local Storage", "a"), "ls");

        Assert.True(ProfileMigration.Run(legacy, dest, Widget, null, _ => false));

        Assert.False(File.Exists(Path.Combine(dest, "EBWebView", "Local State")));
        Assert.False(Directory.Exists(Path.Combine(dest, "EBWebView", "Default", "Network")));
        Assert.True(File.Exists(Path.Combine(dest, "EBWebView", "Default", "Local Storage", "a")));
    }

    [Fact]
    public void Cookies_are_not_copied_when_local_state_already_exists_at_the_destination()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        Write(Path.Combine(legacy, "EBWebView", "Local State"), "old-key");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Network", "Cookies"), "jar");
        Write(Path.Combine(dest, "EBWebView", "Local State"), "new-key");

        Assert.True(ProfileMigration.Run(legacy, dest, Widget));

        Assert.Equal("new-key", File.ReadAllText(Path.Combine(dest, "EBWebView", "Local State")));
        Assert.False(Directory.Exists(Path.Combine(dest, "EBWebView", "Default", "Network")));
    }

    [Fact]
    public void Leftover_temp_items_are_removed_even_when_the_destination_exists()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        var ls = Path.Combine("EBWebView", "Default", "Local Storage");
        Write(Path.Combine(legacy, ls, "a"), "old");
        Write(Path.Combine(dest, ls, "a"), "live");
        Write(Path.Combine(dest, ls + ".migrating", "junk"), "half");

        ProfileMigration.Run(legacy, dest, Ui);

        Assert.False(Directory.Exists(Path.Combine(dest, ls + ".migrating")));
        Assert.Equal("live", File.ReadAllText(Path.Combine(dest, ls, "a")));
    }

    [Fact]
    public void Migration_does_nothing_once_the_marker_exists()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Local Storage", "a"), "old");
        Write(Path.Combine(dest, ProfileMigration.MarkerName), "");

        Assert.False(ProfileMigration.Run(legacy, dest, Ui));
        Assert.False(Directory.Exists(Path.Combine(dest, "EBWebView")));
    }

    [Fact]
    public void Migration_retries_when_the_destination_dir_exists_without_marker_but_never_overwrites_items()
    {
        var legacy = Path.Combine(_root, "legacy");
        var dest = Path.Combine(_root, "new");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Local Storage", "a"), "old-ls");
        Write(Path.Combine(legacy, "EBWebView", "Default", "IndexedDB", "b"), "old-idb");
        // The browser already created Local Storage here; the caller made the dir after a failed first attempt.
        Write(Path.Combine(dest, "EBWebView", "Default", "Local Storage", "a"), "live");

        Assert.True(ProfileMigration.Run(legacy, dest, Ui));

        Assert.Equal("live", File.ReadAllText(Path.Combine(dest, "EBWebView", "Default", "Local Storage", "a")));
        Assert.Equal("old-idb", File.ReadAllText(Path.Combine(dest, "EBWebView", "Default", "IndexedDB", "b")));
        Assert.True(File.Exists(Path.Combine(dest, ProfileMigration.MarkerName)));
    }

    [Fact]
    public void Migration_without_legacy_creates_nothing()
    {
        var dest = Path.Combine(_root, "new");
        Assert.False(ProfileMigration.Run(Path.Combine(_root, "none"), dest, Ui));
        Assert.False(Directory.Exists(dest));
    }

    [Fact]
    public void Migration_failure_leaves_no_marker_so_the_next_launch_retries()
    {
        var legacy = Path.Combine(_root, "legacy");
        Write(Path.Combine(legacy, "EBWebView", "Default", "Local Storage", "a"), "x");
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "");
        var dest = Path.Combine(blocker, "new");

        Assert.False(ProfileMigration.Run(legacy, dest, Ui));
        Assert.False(Directory.Exists(dest));

        // Once the obstacle is gone the same call succeeds.
        File.Delete(blocker);
        Assert.True(ProfileMigration.Run(legacy, dest, Ui));
        Assert.Equal("x", File.ReadAllText(Path.Combine(dest, "EBWebView", "Default", "Local Storage", "a")));
    }

    [Fact]
    public void LogFallback_uses_primary_when_writable()
    {
        var primary = Path.Combine(_root, "p");
        var fallback = Path.Combine(_root, "f");
        LogFallback.Append(primary, fallback, "o.log", "a\n");
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(primary, "o.log")));
        Assert.False(Directory.Exists(fallback));
    }

    [Fact]
    public void LogFallback_uses_fallback_when_primary_is_unwritable()
    {
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "");
        var fallback = Path.Combine(_root, "f");
        LogFallback.Append(Path.Combine(blocker, "logs"), fallback, "o.log", "a\n");
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(fallback, "o.log")));
    }

    [Fact]
    public void LogFallback_stops_retrying_a_failed_primary_for_the_process()
    {
        var primary = Path.Combine(_root, "later");
        var blocker = Path.Combine(_root, "blocker2");
        File.WriteAllText(blocker, "");
        var bad = Path.Combine(blocker, "logs");
        var fallback = Path.Combine(_root, "f2");
        LogFallback.Append(bad, fallback, "o.log", "1\n");
        File.Delete(blocker);
        LogFallback.Append(bad, fallback, "o.log", "2\n");
        Assert.Equal("1\n2\n", File.ReadAllText(Path.Combine(fallback, "o.log")));
        Assert.False(Directory.Exists(bad));
    }

    private static string LocalStateJson(byte[] dpapiBlob)
    {
        var raw = System.Text.Encoding.ASCII.GetBytes("DPAPI").Concat(dpapiBlob).ToArray();
        return "{\"os_crypt\":{\"encrypted_key\":\"" + Convert.ToBase64String(raw) + "\"}}";
    }

    [Fact]
    public void ExtractEncryptedKey_strips_the_dpapi_prefix_and_rejects_bad_documents()
    {
        Assert.Equal(new byte[] { 1, 2, 3 }, ProfileMigration.ExtractEncryptedKey(LocalStateJson(new byte[] { 1, 2, 3 })));
        Assert.Null(ProfileMigration.ExtractEncryptedKey("{}"));
        Assert.Null(ProfileMigration.ExtractEncryptedKey("not json"));
        Assert.Null(ProfileMigration.ExtractEncryptedKey("{\"os_crypt\":{\"encrypted_key\":\"AAAA\"}}"));
    }

    [Fact]
    public void CanDecryptCryptKey_fails_safe_for_missing_or_garbage_state()
    {
        Assert.False(ProfileMigration.CanDecryptCryptKey(Path.Combine(_root, "none")));
        var garbage = Path.Combine(_root, "Local State");
        File.WriteAllText(garbage, LocalStateJson(new byte[] { 9, 9, 9, 9 }));
        Assert.False(ProfileMigration.CanDecryptCryptKey(garbage));
    }

    [Fact]
    public void CanDecryptCryptKey_accepts_a_key_protected_for_the_current_user()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var path = Path.Combine(_root, "Local State");
        File.WriteAllText(path, LocalStateJson(Protect(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 })));
        Assert.True(ProfileMigration.CanDecryptCryptKey(path));
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Blob
    {
        public uint cb;
        public IntPtr pb;
    }

    [System.Runtime.InteropServices.DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob inp, IntPtr desc, IntPtr ent, IntPtr res, IntPtr prompt, uint flags, out Blob outp);

    private static byte[] Protect(byte[] data)
    {
        var inp = new Blob { cb = (uint)data.Length, pb = System.Runtime.InteropServices.Marshal.AllocHGlobal(data.Length) };
        System.Runtime.InteropServices.Marshal.Copy(data, 0, inp.pb, data.Length);
        Assert.True(CryptProtectData(ref inp, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var outp));
        var result = new byte[outp.cb];
        System.Runtime.InteropServices.Marshal.Copy(outp.pb, result, 0, result.Length);
        return result;
    }
}
