// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Text;
using Microsoft.Build.Shared;
using Shouldly;
#if FEATURE_WINDOWSINTEROP
using Windows.Win32;
#endif
using Xunit;

namespace Microsoft.Build.UnitTests;

public sealed class SupportedFileSystems_Tests
{
#if FEATURE_WINDOWSINTEROP
    [Theory]
    [InlineData("NTFS", true, true)]
    [InlineData("ReFS", true, true)]
    [InlineData("refs", true, true)]
    [InlineData("NTFS", false, false)]
    [InlineData("ReFS", false, false)]
    [InlineData("FAT32", true, false)]
    [InlineData("", true, false)]
    public void WindowsAdmissionRequiresNtfsOrReFSWithAChangeJournal(string fileSystem, bool journalSupported, bool expected)
    {
        uint flags = journalSupported ? PInvoke.FILE_SUPPORTS_USN_JOURNAL : 0;
        SupportedFileSystems.IsSupportedOnWindows(fileSystem.AsSpan(), flags).ShouldBe(expected);
    }
#endif

    [Theory]
    [InlineData(0xEF53u, true)] // EXT4_SUPER_MAGIC
    [InlineData(0x58465342u, true)] // XFS_SUPER_MAGIC
    [InlineData(0x9123683Eu, true)] // BTRFS_SUPER_MAGIC
    [InlineData(0x01021994u, true)] // TMPFS_MAGIC
    [InlineData(0x6969u, false)] // NFS_SUPER_MAGIC
    [InlineData(0x65735546u, false)] // FUSE_SUPER_MAGIC
    [InlineData(0x794C7630u, false)] // OVERLAYFS_SUPER_MAGIC
    [InlineData(0x9FA0u, false)] // PROC_SUPER_MAGIC
    public void LinuxAdmissionCoversLocalFamiliesAndRejectsUnsupportedProviders(uint fileSystem, bool expected)
        => SupportedFileSystems.IsSupportedOnLinux(fileSystem).ShouldBe(expected);

    [Theory]
    [InlineData(0x794C7630u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemOverlay))] // OVERLAYFS_SUPER_MAGIC
    [InlineData(0x01021997u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemPlan9))] // V9FS_MAGIC
    [InlineData(0x65735546u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFuse))] // FUSE_SUPER_MAGIC
    [InlineData(0x4D44u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFat))] // MSDOS_SUPER_MAGIC
    [InlineData(0x6969u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork))] // NFS_SUPER_MAGIC
    [InlineData(0xFE534D42u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork))] // SMB2_SUPER_MAGIC
    [InlineData(0x6B414653u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork))] // AFS_FS_MAGIC
    [InlineData(0x9FA0u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem))] // PROC_SUPER_MAGIC
    public void LinuxUnsupportedFileSystemsReportTheirKind(uint fileSystem, string expected)
        => SupportedFileSystems.ClassifyUnsupportedOnLinux(fileSystem).ToString().ShouldBe(expected);

    [Theory]
    [InlineData("apfs", 0u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork))] // not MNT_LOCAL
    [InlineData("smbfs", 0x1000u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemNetwork))]
    [InlineData("exfat", 0x1000u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFat))]
    [InlineData("macfuse", 0x1000u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemFuse))]
    [InlineData("udf", 0x1000u, nameof(DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem))]
    public void MacOSUnsupportedFileSystemsReportTheirKind(string fileSystem, uint flags, string expected)
        => SupportedFileSystems.ClassifyUnsupportedOnMacOS(Encoding.UTF8.GetBytes(fileSystem), flags).ToString().ShouldBe(expected);

    [Theory]
    [InlineData("apfs", 0x1000u, true)] // 0x1000 is MNT_LOCAL
    [InlineData("hfs", 0x1000u, true)]
    [InlineData("apfs", 0u, false)]
    [InlineData("hfs", 0u, false)]
    [InlineData("nfs", 0x1000u, false)]
    [InlineData("smbfs", 0x1000u, false)]
    [InlineData("webdav", 0x1000u, false)]
    public void MacOSAdmissionRequiresALocalApfsOrHfsVolume(string fileSystem, uint flags, bool expected)
        => SupportedFileSystems.IsSupportedOnMacOS(Encoding.UTF8.GetBytes(fileSystem), flags).ShouldBe(expected);
}
