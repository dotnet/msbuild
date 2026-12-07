// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
#endif

namespace Microsoft.Build.Shared;

/// <summary>
/// Reads Linux and macOS folder stamps from the folder's metadata. The system updates a folder's change time (ctime) and
/// modification time (mtime) whenever an entry is added to, removed from or renamed in it.
/// </summary>
/// <remarks>
/// Only the local filesystems in <see cref="SupportedFileSystems"/> are trusted. A symbolic link is described as itself, not
/// followed, so it fails the folder check instead of being stamped as the folder it points to.
/// </remarks>
internal static partial class DirectoryChangeTime
{
#if NET
    // Set once this system turns out unable to stamp any folder, so later reads return at once: the C library lacks a
    // function used here, or the kernel can't run statx or doesn't report the mount ID.
    private static volatile bool s_unavailable;
#endif

    /// <summary>
    /// Whether this process stopped reading stamps because the system can't give them.
    /// </summary>
#if NET
    internal static bool IsTurnedOff => s_unavailable;
#else
    internal static bool IsTurnedOff => false;
#endif

    /// <summary>
    /// Reads the stamp of the folder at <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <param name="stamp">The folder's stamp, when <see cref="DirectoryStampStatus.Available"/>.</param>
    /// <param name="unsupportedFileSystemKind">The kind of filesystem when the folder is on one that is never trusted, so the
    /// caller can stop asking about it; otherwise <see langword="null"/>.</param>
    internal static DirectoryStampStatus Read(string path, out DirectoryChangeStamp stamp, out DirectoryCacheCounter? unsupportedFileSystemKind)
    {
        unsupportedFileSystemKind = null;
#if NET
        if (s_unavailable)
        {
            stamp = default;
            return DirectoryStampStatus.Unavailable;
        }

        // Enumeration resolves ".." textually; the kernel would resolve it through a symbolic link and stamp another folder.
        path = Path.GetFullPath(path);
        try
        {
            // ReadLinux reads f_type as a machine word, as little-endian Linux declares it. s390x, the big-endian one, declares
            // a 32-bit f_type, which this read would misplace.
            if (NativeMethods.IsLinux && BitConverter.IsLittleEndian)
            {
                return ReadLinux(path, out stamp, out unsupportedFileSystemKind);
            }

            if (NativeMethods.IsOSX)
            {
                return ReadMacOS(path, out stamp, out unsupportedFileSystemKind);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // An old C library may lack statx.
            TurnOff(ex.Message);
        }
#endif
        stamp = default;
        return DirectoryStampStatus.Unavailable;
    }

#if NET
    // C library errors meaning that the path doesn't exist; ENOTDIR, that one of its folders is a file. Linux and macOS share
    // the values.
    private const int Enoent = 2;
    private const int Enotdir = 20;

    // Linux errors meaning that statx can't be called at all: ENOSYS, the kernel lacks it; EPERM, a sandbox such as an older
    // container runtime's seccomp filter blocks it.
    private const int Eperm = 1;
    private const int Enosys = 38;

    /// <summary>
    /// The file type bits of a file's mode (st_mode).
    /// </summary>
    internal enum UnixFileType : ushort
    {
        /// <summary>S_IFDIR.</summary>
        Directory = 0x4000,

        /// <summary>S_IFMT, the file type bits.</summary>
        Mask = 0xF000,
    }

    /// <summary>
    /// The fields statx is asked for (<c>STATX_*</c> in linux/stat.h). It reports in <see cref="StatxData.Fields"/> the ones it
    /// filled in; older kernels, for example, don't know the mount ID.
    /// </summary>
    [Flags]
    internal enum StatxFields : uint
    {
        Type = 0x1, // STATX_TYPE
        Mode = 0x2, // STATX_MODE
        ModificationTime = 0x40, // STATX_MTIME
        ChangeTime = 0x80, // STATX_CTIME
        Identity = 0x100, // STATX_INO
        Size = 0x200, // STATX_SIZE
        MountId = 0x1000, // STATX_MNT_ID
    }

    [Flags]
    private enum StatxFlags
    {
        /// <summary>AT_SYMLINK_NOFOLLOW: describe a symbolic link itself.</summary>
        NoFollow = 0x100,

        /// <summary>AT_STATX_FORCE_SYNC: never return cached, possibly stale, attributes.</summary>
        ForceSync = 0x2000,
    }

    /// <summary>
    /// The part of <c>struct statx</c> (linux/stat.h) that a stamp uses.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct StatxData
    {
        [FieldOffset(0)]
        internal StatxFields Fields; // stx_mask
        [FieldOffset(28)]
        internal UnixFileType Mode; // stx_mode
        [FieldOffset(32)]
        internal ulong Identity; // stx_ino
        [FieldOffset(40)]
        internal ulong Size; // stx_size
        [FieldOffset(96)]
        internal long ChangeSeconds; // stx_ctime.tv_sec
        [FieldOffset(104)]
        internal uint ChangeNanoseconds; // stx_ctime.tv_nsec
        [FieldOffset(112)]
        internal long ModifiedSeconds; // stx_mtime.tv_sec
        [FieldOffset(120)]
        internal uint ModifiedNanoseconds; // stx_mtime.tv_nsec
        [FieldOffset(136)]
        internal uint DeviceMajor; // stx_dev_major
        [FieldOffset(140)]
        internal uint DeviceMinor; // stx_dev_minor
        [FieldOffset(144)]
        internal ulong MountId; // stx_mnt_id
    }

    /// <summary>
    /// The fields a Linux stamp needs.
    /// </summary>
    internal const StatxFields RequiredLinuxFields = StatxFields.Type | StatxFields.Mode
        | StatxFields.ChangeTime | StatxFields.ModificationTime | StatxFields.Identity | StatxFields.Size | StatxFields.MountId;

    /// <summary>
    /// AT_FDCWD: resolve a relative path from the working directory. The paths passed are always full.
    /// </summary>
    private const int CurrentDirectory = -100;

    /// <summary>
    /// Room for <c>struct statfs</c>, which is 120 bytes on 64-bit Linux.
    /// </summary>
    private const int LinuxStatfsSize = 256;

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static unsafe partial int Statx(int directoryDescriptor, byte* path, StatxFlags flags, StatxFields fields, StatxData* result);

    [LibraryImport("libc", EntryPoint = "statfs", SetLastError = true)]
    private static unsafe partial int Statfs(byte* path, void* result);

    private static unsafe DirectoryStampStatus ReadLinux(string path, out DirectoryChangeStamp stamp, out DirectoryCacheCounter? unsupportedFileSystemKind)
    {
        stamp = default;
        unsupportedFileSystemKind = null;
        int length = Encoding.UTF8.GetByteCount(path);
        using BufferScope<byte> nativePath = new(stackalloc byte[512], checked(length + 1));
        Encoding.UTF8.GetBytes(path.AsSpan(), nativePath.AsSpan());
        nativePath[length] = 0;
        Span<byte> fileSystem = stackalloc byte[LinuxStatfsSize];
        StatxData data;
        fixed (byte* pathPointer = nativePath, fileSystemPointer = fileSystem)
        {
            // Check the filesystem first, so statx never asks an untrusted, possibly network, filesystem to sync. statfs follows a
            // final symbolic link, but statx below describes the link itself, which fails the folder check.
            if (Statfs(pathPointer, fileSystemPointer) != 0)
            {
                return Failed(path, Marshal.GetLastPInvokeError());
            }

            // f_type, the first field, is a machine word: 8 bytes on 64-bit Linux, 4 on 32-bit.
            uint type = unchecked((uint)MemoryMarshal.Read<nint>(fileSystem));
            if (!SupportedFileSystems.IsSupportedOnLinux(type))
            {
                unsupportedFileSystemKind = SupportedFileSystems.ClassifyUnsupportedOnLinux(type);
                return DirectoryStampStatus.Unavailable;
            }

            if (Statx(CurrentDirectory, pathPointer, StatxFlags.NoFollow | StatxFlags.ForceSync, RequiredLinuxFields, &data) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                return StatxCanNeverStamp(error, fields: 0) ? TurnOff($"statx failed with native error {error}.") : Failed(path, error);
            }
        }

        return StatxCanNeverStamp(error: 0, data.Fields)
            ? TurnOff("statx doesn't report mount IDs before Linux 5.8.")
            : CreateLinuxStamp(data, out stamp);
    }

    /// <summary>
    /// Whether a statx call shows that no folder on this system can get a stamp: it failed with ENOSYS or EPERM, or it
    /// succeeded without the mount ID, which kernels before Linux 5.8 don't report.
    /// </summary>
    /// <param name="error">The error statx failed with, or 0 when it succeeded.</param>
    /// <param name="fields">The fields statx filled in, when it succeeded.</param>
    internal static bool StatxCanNeverStamp(int error, StatxFields fields)
        => error != 0 ? error is Enosys or Eperm : (fields & StatxFields.MountId) == 0;

    internal static DirectoryStampStatus CreateLinuxStamp(in StatxData data, out DirectoryChangeStamp stamp)
    {
        stamp = default;

        // Reject a field statx didn't fill in, anything but a folder (a symbolic link, for example), and values no real folder has.
        if ((data.Fields & RequiredLinuxFields) != RequiredLinuxFields
            || (data.Mode & UnixFileType.Mask) != UnixFileType.Directory
            || data.Identity == 0 || data.MountId == 0 || data.Size > long.MaxValue
            || data.ChangeNanoseconds >= 1_000_000_000 || data.ModifiedNanoseconds >= 1_000_000_000)
        {
            return DirectoryStampStatus.Unavailable;
        }

        stamp = new DirectoryChangeStamp(
            ((ulong)data.DeviceMajor << 32) | data.DeviceMinor,
            data.Identity,
            data.MountId,
            data.ChangeSeconds,
            data.ChangeNanoseconds,
            data.ModifiedSeconds,
            data.ModifiedNanoseconds,
            (long)data.Size,
            (uint)data.Mode);
        return DirectoryStampStatus.Available;
    }

    /// <summary>
    /// The part of <c>struct stat</c> (sys/stat.h, with 64-bit inode numbers) that a stamp uses.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct MacOSStatData
    {
        [FieldOffset(0)]
        internal uint Device; // st_dev
        [FieldOffset(4)]
        internal UnixFileType Mode; // st_mode
        [FieldOffset(8)]
        internal ulong Identity; // st_ino
        [FieldOffset(48)]
        internal long ModifiedSeconds; // st_mtimespec.tv_sec
        [FieldOffset(56)]
        internal long ModifiedNanoseconds; // st_mtimespec.tv_nsec
        [FieldOffset(64)]
        internal long ChangeSeconds; // st_ctimespec.tv_sec
        [FieldOffset(72)]
        internal long ChangeNanoseconds; // st_ctimespec.tv_nsec
        [FieldOffset(96)]
        internal long Size; // st_size
        [FieldOffset(120)]
        internal uint Generation; // st_gen
    }

    // struct statfs (sys/mount.h, with 64-bit inode numbers).
    private const int MacOSStatfsSize = 2168;
    private const int MacOSVolumeIdOffset = 48; // f_fsid
    private const int MacOSMountFlagsOffset = 64; // f_flags
    private const int MacOSFileSystemNameOffset = 72; // f_fstypename
    private const int MacOSFileSystemNameLength = 16; // MFSTYPENAMELEN

    // On x64, plain lstat and statfs use the older 32-bit inode layouts, and the $INODE64 variants use the layouts above.
    // Arm64 has only the layouts above, under the plain names.
    [LibraryImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static unsafe partial int LStatMacOSX64(byte* path, MacOSStatData* result);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static unsafe partial int LStatMacOSArm64(byte* path, MacOSStatData* result);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "statfs$INODE64", SetLastError = true)]
    private static unsafe partial int StatfsMacOSX64(byte* path, void* result);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "statfs", SetLastError = true)]
    private static unsafe partial int StatfsMacOSArm64(byte* path, void* result);

    private static unsafe DirectoryStampStatus ReadMacOS(string path, out DirectoryChangeStamp stamp, out DirectoryCacheCounter? unsupportedFileSystemKind)
    {
        stamp = default;
        unsupportedFileSystemKind = null;

        // The layouts above are those of x64 and Arm64.
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (architecture is not (Architecture.X64 or Architecture.Arm64))
        {
            return DirectoryStampStatus.Unavailable;
        }

        int length = Encoding.UTF8.GetByteCount(path);
        using BufferScope<byte> nativePath = new(stackalloc byte[512], checked(length + 1));
        Encoding.UTF8.GetBytes(path.AsSpan(), nativePath.AsSpan());
        nativePath[length] = 0;
        Span<byte> fileSystem = stackalloc byte[MacOSStatfsSize];
        MacOSStatData data;
        fixed (byte* pathPointer = nativePath, fileSystemPointer = fileSystem)
        {
            int result = architecture == Architecture.X64
                ? StatfsMacOSX64(pathPointer, fileSystemPointer) : StatfsMacOSArm64(pathPointer, fileSystemPointer);
            if (result != 0)
            {
                return Failed(path, Marshal.GetLastPInvokeError());
            }

            ReadOnlySpan<byte> name = fileSystem.Slice(MacOSFileSystemNameOffset, MacOSFileSystemNameLength);
            int terminator = name.IndexOf((byte)0);
            uint flags = MemoryMarshal.Read<uint>(fileSystem.Slice(MacOSMountFlagsOffset));
            if (terminator < 0 || !SupportedFileSystems.IsSupportedOnMacOS(name.Slice(0, terminator), flags))
            {
                // A name without a terminator is still classified: the flags may show a network volume.
                unsupportedFileSystemKind = SupportedFileSystems.ClassifyUnsupportedOnMacOS(terminator < 0 ? name : name.Slice(0, terminator), flags);
                return DirectoryStampStatus.Unavailable;
            }

            result = architecture == Architecture.X64 ? LStatMacOSX64(pathPointer, &data) : LStatMacOSArm64(pathPointer, &data);
            if (result != 0)
            {
                return Failed(path, Marshal.GetLastPInvokeError());
            }
        }

        return CreateMacOSStamp(data, MemoryMarshal.Read<ulong>(fileSystem.Slice(MacOSVolumeIdOffset)), out stamp);
    }

    internal static DirectoryStampStatus CreateMacOSStamp(in MacOSStatData data, ulong volumeId, out DirectoryChangeStamp stamp)
    {
        stamp = default;

        // Reject anything but a folder (a symbolic link, for example), and values no real folder has.
        if ((data.Mode & UnixFileType.Mask) != UnixFileType.Directory
            || data.Identity == 0 || data.Size < 0
            || data.ChangeNanoseconds is < 0 or >= 1_000_000_000
            || data.ModifiedNanoseconds is < 0 or >= 1_000_000_000)
        {
            return DirectoryStampStatus.Unavailable;
        }

        // The generation tells apart two folders that got the same inode number one after the other.
        stamp = new DirectoryChangeStamp(data.Device, data.Identity, volumeId,
            data.ChangeSeconds, (uint)data.ChangeNanoseconds, data.ModifiedSeconds,
            (uint)data.ModifiedNanoseconds, data.Size, (uint)data.Mode, data.Generation);
        return DirectoryStampStatus.Available;
    }

    /// <summary>
    /// The result of a failed C library call: the path doesn't exist, or its stamp can't be read.
    /// </summary>
    private static DirectoryStampStatus Failed(string path, int error)
    {
        if (error is Enoent or Enotdir)
        {
            return DirectoryStampStatus.Missing;
        }

        DebugTrace.WriteLine($"Could not read directory change time for '{path}': native error {error}.", category: nameof(DirectoryChangeTime));
        return DirectoryStampStatus.Unavailable;
    }

    /// <summary>
    /// Stops reading stamps for the rest of the process, once it is clear that none can be read.
    /// </summary>
    private static DirectoryStampStatus TurnOff(string reason)
    {
        s_unavailable = true;
        DebugTrace.WriteLine($"Directory change-time validation is unavailable: {reason}", category: nameof(DirectoryChangeTime));
        return DirectoryStampStatus.Unavailable;
    }
#endif
}
