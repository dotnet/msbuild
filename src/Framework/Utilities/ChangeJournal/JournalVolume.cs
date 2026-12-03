// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Build.Framework;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;

namespace Microsoft.Build.Shared;

/// <summary>
/// Why the folders on a drive can't be stamped. It is remembered per drive letter, so the drive isn't tried again.
/// </summary>
internal enum DriveRejection
{
    /// <summary>The drive was not rejected.</summary>
    None,

    /// <summary>The drive fails <see cref="SupportedFileSystems.IsSupportedWindowsDrive"/>: it isn't a fixed disk.</summary>
    NotFixedDrive,

    /// <summary>The drive's filesystem fails <see cref="SupportedFileSystems.IsSupportedOnWindows"/>.</summary>
    UnsupportedFileSystem,

    /// <summary>This user isn't allowed to open the volume's journal.</summary>
    AccessDenied,

    /// <summary>The volume has no active journal. MSBuild never creates or enables one.</summary>
    JournalInactive,

    /// <summary>The journal described itself inconsistently, or Windows returned a malformed answer.</summary>
    InvalidJournal,
}

/// <summary>
/// The change journal of one NTFS or ReFS volume, opened and read with the rights of a normal user.
/// </summary>
[SupportedOSPlatform("windows6.1")]
internal sealed unsafe class JournalVolume : IJournalReader, IDisposable
{
    /// <summary>
    /// How much journal data one read returns at most; Windows fills it with as many whole records as fit, several hundred.
    /// A bigger buffer means fewer calls, at the cost of memory held for each open volume.
    /// </summary>
    private const int ReadBufferSize = 64 * 1024;

    /// <summary>
    /// The size Windows asks for when it returns a filesystem name.
    /// </summary>
    private const int FileSystemNameLength = (int)PInvoke.MAX_PATH + 1;

    // The handle lives as long as this object; Dispose closes it. DirectoryJournal serializes Query, Read and Dispose, so
    // using the raw handle can't race with closing it.
    private readonly SafeFileHandle _volume;
    private readonly byte[] _readBuffer = new byte[ReadBufferSize];

    private JournalVolume(SafeFileHandle volume, USN_JOURNAL_DATA_V0 journal)
    {
        _volume = volume;
        State = new JournalState(journal);
    }

    /// <summary>
    /// What has been read from this volume's journal so far, and the folders tracked on the volume.
    /// </summary>
    internal JournalState State { get; }

    /// <summary>
    /// Why the drive can't be used, once reading the journal failed with an error that won't go away; until then
    /// <see cref="DriveRejection.None"/>.
    /// </summary>
    internal DriveRejection Rejection { get; private set; }

    /// <summary>
    /// Opens the journal of the volume <paramref name="volume"/>.
    /// </summary>
    /// <param name="volume">The volume, as found by <see cref="NativeFolder.IsRealPath(HANDLE, string, out Guid, out string)"/>.</param>
    /// <param name="folderOnVolume">An open folder on the volume, used to identify its filesystem.</param>
    /// <param name="rejection">Why the drive can't be used, or <see cref="DriveRejection.None"/> when the failure may be
    /// temporary.</param>
    /// <returns><see langword="null"/> when the journal can't be opened.</returns>
    internal static JournalVolume? TryOpen(Guid volume, HANDLE folderOnVolume, out DriveRejection rejection)
    {
        rejection = DriveRejection.None;
        char* fileSystem = stackalloc char[FileSystemNameLength];
        uint flags;

        // Only the filesystem's name and flags are needed, not the volume's label, serial number or name length limit.
        if (!PInvoke.GetVolumeInformationByHandle(folderOnVolume, null, 0, null, null, &flags, new PWSTR(fileSystem), FileSystemNameLength))
        {
            DirectoryJournal.TraceError("identifying a volume's filesystem");
            return null;
        }

        ReadOnlySpan<char> fileSystemName = new(fileSystem, FileSystemNameLength);
        int nameEnd = fileSystemName.IndexOf('\0');
        if (nameEnd < 0 || !SupportedFileSystems.IsSupportedOnWindows(fileSystemName.Slice(0, nameEnd), flags))
        {
            rejection = DriveRejection.UnsupportedFileSystem;
            return null;
        }

        // Opening the volume itself (not a folder on it) with FILE_TRAVERSE is enough to query and read its journal without
        // administrator rights. Sharing everything keeps other programs and builds from being blocked.
        string devicePath = NativeFolder.GetVolumeDevicePath(volume);
        HANDLE handle;
        fixed (char* pointer = devicePath)
        {
            handle = PInvoke.CreateFile(new PCWSTR(pointer), (uint)FILE_ACCESS_RIGHTS.FILE_TRAVERSE,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
                null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, 0, HANDLE.Null);
        }

        if (handle == HANDLE.INVALID_HANDLE_VALUE)
        {
            int error = Marshal.GetLastWin32Error();
            rejection = error == (int)WIN32_ERROR.ERROR_ACCESS_DENIED ? DriveRejection.AccessDenied : DriveRejection.None;
            DirectoryJournal.TraceError($"opening volume '{devicePath}'", error);
            return null;
        }

        var volumeHandle = new SafeFileHandle((nint)handle.Value, ownsHandle: true);
        if (!TryQuery(volumeHandle, out USN_JOURNAL_DATA_V0 journal, out int queryError))
        {
            rejection = GetRejection(queryError);
            volumeHandle.Dispose();
            return null;
        }

        if (!JournalState.HasConsistentRange(journal))
        {
            rejection = DriveRejection.InvalidJournal;
            volumeHandle.Dispose();
            return null;
        }

        DebugTrace.WriteLine($"Opened the change journal of '{devicePath}' at USN {journal.NextUsn}.", category: nameof(DirectoryJournal));
        return new JournalVolume(volumeHandle, journal);
    }

    /// <inheritdoc/>
    public bool Query(out USN_JOURNAL_DATA_V0 journal)
    {
        if (TryQuery(_volume, out journal, out int error))
        {
            return true;
        }

        DisableOnLastingError(error);
        return false;
    }

    /// <inheritdoc/>
    public bool Read(long startUsn, out ReadOnlyMemory<byte> data)
    {
        data = default;
        READ_USN_JOURNAL_DATA_V1 request = new()
        {
            StartUsn = startUsn,

            // Only changes that can alter a listing or make a tracked folder untrusted. Others never matter: file contents don't
            // appear in a listing, and the listings don't filter entries by attributes.
            ReasonMask = JournalRecord.EntryListChanges | JournalRecord.FolderInvalidatingChanges,

            // Return every record as it is written, not only when the file is closed: an open new file is already listed.
            ReturnOnlyOnClose = 0,

            // Return at once with whatever is there, rather than waiting for new records.
            Timeout = 0,
            BytesToWaitFor = 0,

            // If the journal was deleted and recreated, the read fails instead of returning the new journal's records.
            UsnJournalID = State.JournalId,

            MinMajorVersion = JournalRecord.FormatV2,
            MaxMajorVersion = JournalRecord.FormatV3,
        };

        uint returned;
        fixed (byte* buffer = _readBuffer)
        {
            if (!PInvoke.DeviceIoControl((HANDLE)_volume.DangerousGetHandle(), PInvoke.FSCTL_READ_UNPRIVILEGED_USN_JOURNAL,
                &request, (uint)sizeof(READ_USN_JOURNAL_DATA_V1), buffer, (uint)_readBuffer.Length, &returned, null))
            {
                int error = Marshal.GetLastWin32Error();
                DirectoryJournal.TraceError("reading a volume's change journal", error);

                // Records trimmed before they were read show up at the next query, which disables the state.
                DisableOnLastingError(error);
                return false;
            }
        }

        // The data always starts with the USN to continue from; anything else is malformed.
        if (returned < sizeof(long) || returned > _readBuffer.Length)
        {
            DirectoryJournal.TraceError("reading a volume's change journal", (int)WIN32_ERROR.ERROR_INVALID_DATA);
            State.Disable();
            return false;
        }

        data = _readBuffer.AsMemory(0, (int)returned);
        return true;
    }

    public void Dispose() => _volume.Dispose();

    /// <summary>
    /// Why the drive can't be used after an error that won't go away by trying again: the journal was deleted or disabled,
    /// this user lost access to it, this Windows version can't read a journal without administrator rights, or Windows
    /// returned a malformed answer. Other errors give <see cref="DriveRejection.None"/>.
    /// </summary>
    private static DriveRejection GetRejection(int error) => error switch
    {
        (int)WIN32_ERROR.ERROR_ACCESS_DENIED => DriveRejection.AccessDenied,
        (int)WIN32_ERROR.ERROR_JOURNAL_NOT_ACTIVE or (int)WIN32_ERROR.ERROR_JOURNAL_DELETE_IN_PROGRESS => DriveRejection.JournalInactive,
        (int)WIN32_ERROR.ERROR_INVALID_FUNCTION or (int)WIN32_ERROR.ERROR_NOT_SUPPORTED => DriveRejection.UnsupportedFileSystem,
        (int)WIN32_ERROR.ERROR_INVALID_DATA => DriveRejection.InvalidJournal,
        _ => DriveRejection.None,
    };

    /// <summary>
    /// Disables the state after an error that won't go away, and sets <see cref="Rejection"/>, so the drive is rejected
    /// instead of the journal being opened again.
    /// </summary>
    internal void DisableOnLastingError(int error)
    {
        DriveRejection rejection = GetRejection(error);
        if (rejection != DriveRejection.None)
        {
            Rejection = rejection;
            State.Disable();
        }
    }

    /// <summary>
    /// Reads the journal's description. Sets <paramref name="error"/> to the Win32 error, or to <c>ERROR_INVALID_DATA</c> when
    /// Windows returned less than a full description.
    /// </summary>
    private static bool TryQuery(SafeFileHandle volume, out USN_JOURNAL_DATA_V0 journal, out int error)
    {
        journal = default;
        uint returned;
        bool succeeded;
        fixed (USN_JOURNAL_DATA_V0* pointer = &journal)
        {
            succeeded = PInvoke.DeviceIoControl((HANDLE)volume.DangerousGetHandle(), PInvoke.FSCTL_QUERY_USN_JOURNAL, null, 0,
                pointer, (uint)sizeof(USN_JOURNAL_DATA_V0), &returned, null);
        }

        error = !succeeded ? Marshal.GetLastWin32Error()
            : returned < sizeof(USN_JOURNAL_DATA_V0) ? (int)WIN32_ERROR.ERROR_INVALID_DATA
            : 0;
        if (error != 0)
        {
            DirectoryJournal.TraceError("querying a volume's change journal", error);
        }

        return error == 0;
    }
}
#endif
