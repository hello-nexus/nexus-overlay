using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Overlay;

/// <summary>Whether a legacy state item can be copied by the current user.</summary>
internal enum LegacyAccess
{
    Ready,
    Absent,
    /// <summary>Holds an entry another account owns, or a link; never copied.</summary>
    Refused,
}

/// <summary>
/// Makes one legacy state item under the locked %ProgramData%\Nexus readable for
/// the current user again. The lock removes the user's inherited access but not
/// their ownership, and Windows lets an owner change an object's permissions, so
/// this needs no help from the service: it runs with the user's own rights and
/// cannot reach anything the user does not own.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LegacyProfileAccess
{
    private const int FileGenericRead = 0x00120089;
    private const int ReadControl = 0x00020000;
    private const int WriteDac = 0x00040000;
    private const int OwnerSecurityInformation = 1;
    private const int DaclSecurityInformation = 4;
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);

    /// <summary>
    /// Grants the current user read on <paramref name="path"/> and everything
    /// inside it, one object at a time and only where read is missing. Any other
    /// failure throws, so the caller keeps the old data and retries.
    /// </summary>
    internal static LegacyAccess Restore(string path)
    {
        var access = RestoreOne(path);
        if (access != LegacyAccess.Ready || !Directory.Exists(path)) return access;
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return LegacyAccess.Refused;
            if (ProfileMigration.IsLockFile(entry.Name)) continue;
            if (Restore(entry.FullName) == LegacyAccess.Refused) return LegacyAccess.Refused;
        }
        return LegacyAccess.Ready;
    }

    private static LegacyAccess RestoreOne(string path)
    {
        var status = Open(path, FileGenericRead, out var handle);
        using (handle)
        {
            if (status >= 0) return IsAt(handle, path) && IsOwnerTrusted(handle) ? LegacyAccess.Ready : LegacyAccess.Refused;
        }
        if (status is StatusObjectNameNotFound or StatusObjectPathNotFound) return LegacyAccess.Absent;
        if (status != StatusAccessDenied) throw new IOException($"legacy state open failed: 0x{status:X8}");

        // Without read access, WRITE_DAC is granted only to the object's owner.
        status = Open(path, ReadControl | WriteDac, out handle);
        using (handle)
        {
            if (status == StatusAccessDenied) return LegacyAccess.Refused;
            if (status < 0) throw new IOException($"legacy state open failed: 0x{status:X8}");
            if (!IsAt(handle, path) || !IsOwnerTrusted(handle)) return LegacyAccess.Refused;
            GrantSelfRead(handle);
        }
        return LegacyAccess.Ready;
    }

    /// <summary>
    /// Adds one non-inheriting read entry for the current user and keeps every
    /// other entry. Set on the open handle, so nothing propagates to children and
    /// the object cannot be swapped between the check and the change.
    /// </summary>
    private static void GrantSelfRead(SafeFileHandle handle)
    {
        using var me = WindowsIdentity.GetCurrent();
        var descriptor = Read(handle, DaclSecurityInformation);
        // No DACL already means full access for everyone; replacing it is not this code's job.
        if (descriptor.DiscretionaryAcl is not { } acl) return;
        acl.InsertAce(0, new CommonAce(
            AceFlags.None, AceQualifier.AccessAllowed, (int)FileSystemRights.ReadAndExecute | (int)FileSystemRights.Synchronize,
            me.User!, false, null));
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        if (!SetKernelObjectSecurity(handle, DaclSecurityInformation, bytes)) ThrowLast();
    }

    /// <summary>
    /// The current user's own object, or one an elevated process made. Another
    /// account could have planted anything else for this user's dashboard to load.
    /// </summary>
    private static bool IsOwnerTrusted(SafeFileHandle handle)
    {
        using var me = WindowsIdentity.GetCurrent();
        return Read(handle, OwnerSecurityInformation).Owner is { } owner
            && (owner == me.User
                || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    private static RawSecurityDescriptor Read(SafeFileHandle handle, int information)
    {
        GetKernelObjectSecurity(handle, information, null, 0, out var size);
        var bytes = new byte[size];
        if (!GetKernelObjectSecurity(handle, information, bytes, size, out _)) ThrowLast();
        return new RawSecurityDescriptor(bytes, 0);
    }

    /// <summary>
    /// True when the handle's real location is the path it was opened by: a link
    /// or junction anywhere along the path resolves somewhere else.
    /// </summary>
    private static bool IsAt(SafeFileHandle handle, string path)
    {
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, 0);
        if (length == 0) ThrowLast();
        return length < buffer.Length
            && string.Equals(new string(buffer, 0, length), @"\\?\" + Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
    }

    // CreateFile always asks for FILE_READ_ATTRIBUTES and SYNCHRONIZE, which an
    // owner without an access entry does not hold; NtOpenFile asks for exactly
    // the rights given.
    private static int Open(string path, int access, out SafeFileHandle handle)
    {
        const int objCaseInsensitive = 0x40;
        const int shareAll = 7;
        const int openForBackupIntent = 0x4000;
        var name = Marshal.StringToHGlobalUni(@"\??\" + Path.GetFullPath(path));
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            var bytes = (Path.GetFullPath(path).Length + 4) * sizeof(char);
            Marshal.StructureToPtr(new UnicodeString { Length = checked((ushort)bytes), MaximumLength = checked((ushort)(bytes + 2)), Buffer = name }, unicode, false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), ObjectName = unicode, Attributes = objCaseInsensitive };
            var status = NtOpenFile(out var raw, access, ref attributes, out _, shareAll, openForBackupIntent);
            handle = new SafeFileHandle(status >= 0 ? raw : IntPtr.Zero, ownsHandle: true);
            return status;
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(name);
        }
    }

    private static void ThrowLast() => throw new IOException($"legacy state access failed: {Marshal.GetLastPInvokeError()}");

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public int Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtOpenFile(out IntPtr handle, int access, ref ObjectAttributes attributes, out IoStatusBlock status, int share, int options);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, int length, int flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, int information, [Out] byte[]? descriptor, int length, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, int information, byte[] descriptor);
}
