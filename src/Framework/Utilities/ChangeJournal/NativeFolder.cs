// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Runtime.Versioning;
using Microsoft.Build.Utilities;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;

namespace Microsoft.Build.Shared;

/// <summary>
/// The Win32 calls the journal needs on a single folder: opening it, finding the volume and real path behind it, and
/// reading its journal identity.
/// </summary>
/// <remarks>
/// Folder handles are plain <see cref="HANDLE"/>s that callers close right away, which avoids allocating a safe handle for
/// every folder opened.
/// </remarks>
[SupportedOSPlatform("windows6.1")]
internal static unsafe class NativeFolder
{
    /// <summary>
    /// Windows names volumes <c>\\?\Volume{GUID}</c>. A path by volume continues with <c>\</c> and the path on the volume.
    /// </summary>
    private const string VolumePathPrefix = @"\\?\Volume{";

    /// <summary>
    /// A GUID in its usual text form, such as <c>12345678-1234-1234-1234-123456789abc</c>.
    /// </summary>
    private const int GuidLength = 36;

    /// <summary>
    /// A drive-letter path starts with the letter and a colon, such as <c>C:</c>, before the path on the volume.
    /// </summary>
    private const int DrivePrefixLength = 2;

    /// <summary>
    /// <c>FSCTL_READ_FILE_USN_DATA</c> returns one record including the item's name. A name is at most 255 UTF-16 characters,
    /// so the largest record is under 600 bytes.
    /// </summary>
    private const int IdentityRecordBufferSize = 1024;

    /// <summary>
    /// Opens a folder. A junction or symbolic link at the path is opened itself instead of being followed, so it can be
    /// recognized and rejected. Sharing everything keeps other programs and builds from being blocked.
    /// </summary>
    /// <returns><see cref="HANDLE.INVALID_HANDLE_VALUE"/> when the folder can't be opened; see <c>GetLastWin32Error</c>.</returns>
    internal static HANDLE Open(string path, FILE_ACCESS_RIGHTS access)
    {
        fixed (char* pointer = path)
        {
            // FILE_FLAG_BACKUP_SEMANTICS is required to open a folder at all.
            return PInvoke.CreateFile(new PCWSTR(pointer), (uint)access,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
                null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT, HANDLE.Null);
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is the real path of an open folder, and which volume the folder is on.
    /// </summary>
    /// <remarks>
    /// The real path differs when the path goes through a junction, symbolic link, mount point or a <c>subst</c> drive that maps
    /// to a folder, or uses a short 8.3 name. The journal reports changes by file ID, so such a path could be tracked as one
    /// folder while it shows another. (A <c>subst</c> drive that maps to a volume's root names the same paths as the volume's
    /// own letter, so it passes.) Network drives have no volume path, so they fail here too.
    /// </remarks>
    internal static bool IsRealPath(HANDLE folder, string path, out Guid volume) => ComparePath(folder, path, out volume, findVolume: true);

    /// <summary>
    /// Whether an open folder is still at <paramref name="path"/>; it may have been renamed since it was opened. The caller
    /// already knows that <paramref name="path"/> is on the folder's volume, so only the path on the volume is compared.
    /// Like Windows, the comparison ignores case, so a rename that only changes case isn't noticed.
    /// </summary>
    internal static bool IsStillAt(HANDLE folder, string path) => ComparePath(folder, path, out _, findVolume: false);

    /// <summary>
    /// Reads the journal identity of an open folder: its file ID, its parent's file ID and the USN of its latest change.
    /// </summary>
    /// <returns><see langword="false"/> when the item is not a plain folder (a junction or symbolic link, for example).</returns>
    internal static bool TryReadIdentity(HANDLE folder, out JournalRecord identity)
    {
        identity = default;
        READ_FILE_USN_DATA request = new() { MinMajorVersion = JournalRecord.FormatV2, MaxMajorVersion = JournalRecord.FormatV3 };
        Span<byte> buffer = stackalloc byte[IdentityRecordBufferSize];
        uint returned;
        fixed (byte* pointer = buffer)
        {
            if (!PInvoke.DeviceIoControl(folder, PInvoke.FSCTL_READ_FILE_USN_DATA,
                &request, (uint)sizeof(READ_FILE_USN_DATA), pointer, (uint)buffer.Length, &returned, null))
            {
                DirectoryJournal.TraceError("reading a folder's journal identity");
                return false;
            }
        }

        return returned <= buffer.Length
            && JournalRecord.TryParse(buffer.Slice(0, (int)returned), out identity)
            && identity.IsPlainFolder;
    }

    /// <summary>
    /// Opens the folder at <paramref name="path"/> just to read its journal identity; see
    /// <see cref="TryReadIdentity(HANDLE, out JournalRecord)"/>.
    /// </summary>
    internal static bool TryReadIdentity(string path, out JournalRecord identity)
    {
        // Reading the identity needs no access rights to the folder itself, so this works for folders above the build that
        // the user can pass through but not list, such as C:\Users.
        HANDLE folder = Open(path, 0);
        if (folder == HANDLE.INVALID_HANDLE_VALUE)
        {
            identity = default;
            return false;
        }

        try
        {
            return TryReadIdentity(folder, out identity);
        }
        finally
        {
            PInvoke.CloseHandle(folder);
        }
    }

    /// <summary>
    /// The type of a drive letter (fixed, removable, network, ...), as reported by <c>GetDriveType</c>.
    /// </summary>
    internal static uint GetDriveType(char driveLetter)
    {
        char* root = stackalloc char[] { driveLetter, ':', '\\', '\0' };
        return PInvoke.GetDriveType(new PCWSTR(root));
    }

    /// <summary>
    /// Looks up the volume a drive letter refers to right now.
    /// </summary>
    internal static bool TryGetDriveVolume(char driveLetter, out Guid volume)
    {
        volume = default;
        char* root = stackalloc char[] { driveLetter, ':', '\\', '\0' };

        // Windows returns the volume's root folder, \\?\Volume{GUID}\, followed by a terminating null character.
        int nameLength = VolumePathPrefix.Length + GuidLength + @"}\".Length + 1;
        char* name = stackalloc char[nameLength];
        if (!PInvoke.GetVolumeNameForVolumeMountPoint(new PCWSTR(root), new PWSTR(name), (uint)nameLength))
        {
            return false;
        }

        var written = new ReadOnlySpan<char>(name, nameLength);
        int end = written.IndexOf('\0');
        return TrySplitVolumePath(end < 0 ? written : written.Slice(0, end), out volume, out _);
    }

    /// <summary>
    /// The path of a volume itself, <c>\\?\Volume{GUID}</c>, without the trailing <c>\</c> that would name its root folder.
    /// Opening it gives a handle for the volume's journal.
    /// </summary>
    internal static string GetVolumeDevicePath(Guid volume) => VolumePathPrefix + volume.ToString("D") + "}";

    /// <summary>
    /// Asks Windows for an open folder's real path and compares it with <paramref name="path"/>. With
    /// <paramref name="findVolume"/>, asks for the path by volume and also returns the volume; otherwise asks only for the
    /// path on the volume, which is cheaper.
    /// </summary>
    private static bool ComparePath(HANDLE folder, string path, out Guid volume, bool findVolume)
    {
        volume = default;
        GETFINALPATHNAMEBYHANDLE_FLAGS format = findVolume ? GETFINALPATHNAMEBYHANDLE_FLAGS.VOLUME_NAME_GUID : GETFINALPATHNAMEBYHANDLE_FLAGS.VOLUME_NAME_NONE;
        using BufferScope<char> buffer = new(stackalloc char[(int)PInvoke.MAX_PATH]);
        uint length = GetFinalPath(folder, format, buffer.AsSpan());

        // When the path doesn't fit, Windows returns the size it needs, including the terminating null character.
        if (length >= buffer.Length)
        {
            buffer.EnsureCapacity(checked((int)length));
            length = GetFinalPath(folder, format, buffer.AsSpan());
        }

        if (length == 0)
        {
            DirectoryJournal.TraceError("resolving a folder's real path");
            return false;
        }

        if (length >= buffer.Length)
        {
            // The path still doesn't fit: the folder was renamed to a longer path between the two calls.
            return false;
        }

        ReadOnlySpan<char> realPath = buffer.AsSpan().Slice(0, (int)length);
        if (findVolume && !TrySplitVolumePath(realPath, out volume, out realPath))
        {
            return false;
        }

        // Ignore a trailing separator. Windows compares names without regard to case.
        return realPath.TrimEnd('\\').Equals(path.AsSpan().Slice(DrivePrefixLength).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static uint GetFinalPath(HANDLE item, GETFINALPATHNAMEBYHANDLE_FLAGS format, Span<char> buffer)
    {
        fixed (char* pointer = buffer)
        {
            return PInvoke.GetFinalPathNameByHandle(item, new PWSTR(pointer), (uint)buffer.Length, format);
        }
    }

    /// <summary>
    /// Splits a path by volume, <c>\\?\Volume{GUID}\folder</c>, into the volume's GUID and the path on the volume,
    /// <c>\folder</c>.
    /// </summary>
    private static bool TrySplitVolumePath(ReadOnlySpan<char> volumePath, out Guid volume, out ReadOnlySpan<char> pathOnVolume)
    {
        volume = default;
        pathOnVolume = default;
        int guidEnd = VolumePathPrefix.Length + GuidLength;
        if (volumePath.Length <= guidEnd || !volumePath.StartsWith(VolumePathPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase)
            || volumePath[guidEnd] != '}')
        {
            return false;
        }

        pathOnVolume = volumePath.Slice(guidEnd + 1);
#if NET
        return Guid.TryParse(volumePath.Slice(VolumePathPrefix.Length, GuidLength), out volume);
#else
        return Guid.TryParse(volumePath.Slice(VolumePathPrefix.Length, GuidLength).ToString(), out volume);
#endif
    }
}
#endif
