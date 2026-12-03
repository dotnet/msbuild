// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
#if FEATURE_WINDOWSINTEROP
using Windows.Win32;
#endif

namespace Microsoft.Build.Shared;

/// <summary>
/// The filesystems on which the directory cache may reuse a folder's listing instead of enumerating the folder again.
/// Folders on any other filesystem are always enumerated.
/// </summary>
/// <remarks>
/// <para>
/// The cache trusts the change journal on Windows, and a folder's change and modification times on Linux and macOS. Add a
/// filesystem here only together with native test coverage on it (<c>DirectoryJournal_Tests</c> on Windows,
/// <c>DirectoryChangeTime_Tests.NativeFilesystemInvalidatesMembershipAndReplacement</c> on Linux and macOS). Being listed
/// is an admission policy, not a proof that every change is seen.
/// </para>
/// <para>
/// Each operating system identifies a filesystem differently, so there is one list per operating system. On Windows the
/// drive must also be a fixed disk and the volume must keep a change journal; on macOS the volume must be local. Linux
/// needs no extra check, because network filesystems report their own types there.
/// </para>
/// <para>
/// The <c>ClassifyUnsupportedOn*</c> methods only name the kind of a rejected filesystem for telemetry; they don't change
/// what is allowed. Windows doesn't classify: every filesystem it rejects is reported as
/// <see cref="DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem"/>.
/// </para>
/// </remarks>
internal static class SupportedFileSystems
{
#if FEATURE_WINDOWSINTEROP
    // Windows: the names reported by GetVolumeInformationByHandle.
    private const string Ntfs = "NTFS";
    private const string ReFS = "ReFS";
#endif

    // Linux: the f_type reported by statfs, as defined in linux/magic.h.
    private const uint Ext = 0xEF53;        // EXT4_SUPER_MAGIC, shared by ext2, ext3 and ext4
    private const uint Xfs = 0x58465342;    // XFS_SUPER_MAGIC
    private const uint Btrfs = 0x9123683E;  // BTRFS_SUPER_MAGIC
    private const uint Tmpfs = 0x01021994;  // TMPFS_MAGIC

    // macOS: the f_fstypename reported by statfs, and the f_flags bit of a local volume.
    private static ReadOnlySpan<byte> Apfs => "apfs"u8;
    private static ReadOnlySpan<byte> Hfs => "hfs"u8;
    private const uint MacOSLocalVolume = 0x1000; // MNT_LOCAL

#if FEATURE_WINDOWSINTEROP
    /// <summary>
    /// Whether a Windows drive is a fixed disk (<c>DRIVE_FIXED</c>); every other drive type is rejected. Removable drives
    /// can be changed by another computer or operating system that doesn't write the journal, network drives keep their
    /// journal on the server, and optical and RAM disks haven't been tested.
    /// </summary>
    /// <param name="driveType">The drive type reported by <c>GetDriveType</c>.</param>
    internal static bool IsSupportedWindowsDrive(uint driveType) => driveType == PInvoke.DRIVE_FIXED;

    /// <summary>
    /// Whether a Windows volume is NTFS or ReFS and keeps a change journal. Another filesystem is rejected even when it
    /// reports a change journal, because the cache hasn't been tested on it.
    /// </summary>
    /// <param name="name">The filesystem name reported by <c>GetVolumeInformationByHandle</c>.</param>
    /// <param name="flags">The volume's <c>FILE_*</c> capability flags.</param>
    internal static bool IsSupportedOnWindows(ReadOnlySpan<char> name, uint flags)
        => (flags & PInvoke.FILE_SUPPORTS_USN_JOURNAL) != 0
            && (name.Equals(Ntfs.AsSpan(), StringComparison.OrdinalIgnoreCase) || name.Equals(ReFS.AsSpan(), StringComparison.OrdinalIgnoreCase));
#endif

    /// <summary>
    /// Whether a Linux filesystem is ext2, ext3, ext4, XFS, Btrfs or tmpfs.
    /// </summary>
    /// <param name="type">The filesystem type (<c>f_type</c>) reported by <c>statfs</c>.</param>
    internal static bool IsSupportedOnLinux(uint type) => type is Ext or Xfs or Btrfs or Tmpfs;

    /// <summary>
    /// Whether a macOS volume is local and is APFS or HFS+.
    /// </summary>
    /// <param name="name">The filesystem name (<c>f_fstypename</c>) reported by <c>statfs</c>, without its terminator.</param>
    /// <param name="flags">The mount flags (<c>f_flags</c>) reported by <c>statfs</c>.</param>
    internal static bool IsSupportedOnMacOS(ReadOnlySpan<byte> name, uint flags)
        => (flags & MacOSLocalVolume) != 0 && (name.SequenceEqual(Apfs) || name.SequenceEqual(Hfs));

    /// <summary>
    /// Which kind of filesystem a Linux filesystem that failed <see cref="IsSupportedOnLinux"/> is, for telemetry.
    /// </summary>
    /// <param name="type">The filesystem type (<c>f_type</c>) reported by <c>statfs</c>.</param>
    internal static DirectoryCacheCounter ClassifyUnsupportedOnLinux(uint type) => type switch
    {
        0x794C7630 => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemOverlay, // OVERLAYFS_SUPER_MAGIC
        0x01021997 => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemPlan9, // V9FS_MAGIC
        0x65735546 => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFuse, // FUSE_SUPER_MAGIC
        0x4D44 // MSDOS_SUPER_MAGIC
            or 0x2011BAB0 // EXFAT_SUPER_MAGIC
            => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFat,
        0x6969 // NFS_SUPER_MAGIC
            or 0xFE534D42 // SMB2_SUPER_MAGIC
            or 0xFF534D42 // CIFS_SUPER_MAGIC
            or 0x517B // SMB_SUPER_MAGIC
            or 0x00C36400 // CEPH_SUPER_MAGIC
            or 0x5346414F // AFS_SUPER_MAGIC
            or 0x6B414653 // AFS_FS_MAGIC
            => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork,
        _ => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem,
    };

    /// <summary>
    /// Which kind of filesystem a macOS volume that failed <see cref="IsSupportedOnMacOS"/> is, for telemetry. A volume
    /// that isn't local counts as a network filesystem, whatever its name.
    /// </summary>
    /// <param name="name">The filesystem name (<c>f_fstypename</c>) reported by <c>statfs</c>.</param>
    /// <param name="flags">The mount flags (<c>f_flags</c>) reported by <c>statfs</c>.</param>
    internal static DirectoryCacheCounter ClassifyUnsupportedOnMacOS(ReadOnlySpan<byte> name, uint flags)
    {
        if ((flags & MacOSLocalVolume) == 0 || name.SequenceEqual("smbfs"u8) || name.SequenceEqual("nfs"u8)
            || name.SequenceEqual("afpfs"u8) || name.SequenceEqual("webdav"u8))
        {
            return DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork;
        }

        if (name.SequenceEqual("msdos"u8) || name.SequenceEqual("exfat"u8))
        {
            return DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFat;
        }

        return name.IndexOf("fuse"u8) >= 0
            ? DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFuse
            : DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem;
    }
}
