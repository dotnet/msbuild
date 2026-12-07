// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Build.Framework;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Microsoft.Build.Shared;

/// <summary>
/// Gives folders on NTFS and ReFS volumes a stamp that changes whenever their list of entries may have changed, by reading
/// each volume's change journal instead of listing the folder again.
/// </summary>
/// <remarks>
/// <para>
/// NTFS and ReFS write every change on a volume to the volume's change journal, as a record with an increasing number (the
/// USN) that names the changed item and its folder by file ID; see <see cref="JournalRecord"/>.
/// </para>
/// <para>
/// To stamp a folder, <see cref="ReadStamp"/> opens it, confirms that its path doesn't go through a link, reads its file ID,
/// and tracks it and every folder above it in the volume's <see cref="TrackedFolders"/>. Journal records read later change
/// the folder's version when its entries change, and stop tracking it when it or a folder above it is deleted, moved or
/// replaced. A stamp is (tracking epoch, file ID, version), so an unchanged stamp means an unchanged list of entries.
/// </para>
/// <para>
/// A folder checked this way is remembered, so later evaluations can stamp it without opening it again.
/// The design follows BuildXL's change tracking (<c>FileChangeTrackingSet</c>).
/// </para>
/// <para>
/// When a journal may have missed a record, for example because it was trimmed past what was read or recreated, everything
/// tracked on its volume is dropped, and the next read starts over from the journal's current end.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows6.1")]
internal sealed class DirectoryJournal
{
    /// <summary>
    /// Once this many folders are remembered as checked, the memo starts over, which bounds memory.
    /// </summary>
    private const int MaximumCheckedFolders = 65536;

    /// <summary>
    /// The most paths remembered as going through a link. Others are just opened again.
    /// </summary>
    private const int MaximumLinkedPaths = 65536;

    /// <summary>
    /// The most volumes whose journals stay open. Each keeps a handle, a read buffer and its tracked folders, so a process that
    /// meets many volumes, like mounted disk images, stamps folders only on the first ones until <see cref="Clear"/>.
    /// </summary>
    internal int MaximumOpenVolumes { get; init; } = 16;

    // Serializes everything that reads a journal or changes tracking or the memos: the volumes' states, _checkedFolders, and
    // changes to _volumes or _rejectedDrives. The two dictionaries are concurrent so they can also be read without the lock,
    // on the paths that only need to know whether a volume is open or a drive is rejected.
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<Guid, JournalVolume> _volumes = new();
    private readonly ConcurrentDictionary<char, DriveRejection> _rejectedDrives = new();

    // Reusing an entry skips opening the folder, so it must match the exact spelling: in the rare folder where case matters,
    // names that differ only by case are different folders. (Tracking itself compares paths without regard to case. That is
    // safe because a path is tracked only after IsRealPath accepted it, so two spellings that share a node either name the
    // same folder or are told apart by file ID.)
    private readonly Dictionary<string, CheckedFolder> _checkedFolders = new(StringComparer.Ordinal);

    // Paths that go through a link, a subst drive mapped to a folder or an 8.3 name, or name a link. Remembered until Clear, so
    // that later reads don't open them only to reject them again; a path that stops being one stays uncached until then.
    private readonly ConcurrentDictionary<string, byte> _linkedPaths = new(StringComparer.Ordinal);
    private readonly DirectoryCacheStatistics _statistics;
    private long _foldersOpened;
    private long _ancestorWalks;

    /// <param name="statistics">Where outcomes are counted for telemetry.</param>
    internal DirectoryJournal(DirectoryCacheStatistics? statistics = null)
    {
        _statistics = statistics ?? new DirectoryCacheStatistics();
    }

    /// <summary>
    /// For tests: runs after a read has confirmed a folder's real path and before it reads the folder's identity, so a test
    /// can rename or replace the folder at exactly that moment.
    /// </summary>
    internal Action<string>? AfterPathCheck;

    /// <summary>
    /// Reads the journal identity of the folder at a path; tests replace it.
    /// </summary>
    internal delegate bool IdentityReader(string path, out JournalRecord identity);

    /// <summary>
    /// For tests: how many reads opened a folder instead of reusing an earlier check.
    /// </summary>
    internal long FoldersOpened => Interlocked.Read(ref _foldersOpened);

    /// <summary>
    /// For tests: how many reads walked the folders above a folder, instead of reusing an earlier check at the same version.
    /// </summary>
    internal long AncestorWalks => Interlocked.Read(ref _ancestorWalks);

    /// <summary>
    /// For tests: the volumes whose journals are open.
    /// </summary>
    internal ICollection<JournalVolume> OpenVolumes => _volumes.Values;

    /// <summary>
    /// Whether the folders at <paramref name="path"/> may get stamps: the path has a drive letter, and the drive hasn't been
    /// rejected.
    /// </summary>
    internal bool CanStamp(string path) => GetBlocker(path) is null;

    /// <summary>
    /// Why the folders at <paramref name="path"/> can't get stamps, or <see langword="null"/> when they may.
    /// </summary>
    internal DirectoryCacheCounter? GetBlocker(string path)
    {
        if (!TryGetDriveLetter(Path.GetFullPath(path), out char driveLetter))
        {
            return DirectoryCacheCounter.StampUnavailableNoDriveLetter;
        }

        return _rejectedDrives.TryGetValue(driveLetter, out DriveRejection rejection) ? ToCounter(rejection) : null;
    }

    /// <summary>
    /// Gets the stamp of the folder at <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <param name="stamp">The folder's stamp, when <see cref="DirectoryStampStatus.Available"/>.</param>
    /// <param name="driveLetters">The drive letters checked during the current project evaluation. When given, a folder
    /// checked before is stamped without opening it again, once its drive letter is confirmed to mean the same volume.</param>
    /// <returns><see cref="DirectoryStampStatus.Missing"/> when the folder doesn't exist, and
    /// <see cref="DirectoryStampStatus.Unavailable"/> when the journal can't vouch for it.</returns>
    internal DirectoryStampStatus ReadStamp(string path, out DirectoryChangeStamp stamp, DriveLetterVolumes? driveLetters = null)
    {
        stamp = default;
        string fullPath = TrackedFolders.Normalize(Path.GetFullPath(path));
        if (!TryGetDriveLetter(fullPath, out char driveLetter))
        {
            return Unavailable(DirectoryCacheCounter.StampUnavailableNoDriveLetter, fullPath);
        }

        if (_rejectedDrives.TryGetValue(driveLetter, out DriveRejection rejection))
        {
            return Unavailable(ToCounter(rejection), fullPath);
        }

        if (_linkedPaths.ContainsKey(fullPath))
        {
            return Unavailable(DirectoryCacheCounter.StampUnavailableLinkedPath, fullPath);
        }

        if (driveLetters is not null)
        {
            switch (ReuseCheckedFolder(fullPath, driveLetter, driveLetters, out stamp))
            {
                case Reuse.Reused:
                    _statistics.Record(DirectoryCacheCounter.StampVerifiedReuse, fullPath);
                    return DirectoryStampStatus.Available;

                // Opening the folder would need the same catch-up, which just used up this read's budget.
                case Reuse.CatchUpIncomplete:
                    return Unavailable(DirectoryCacheCounter.StampUnavailableJournalCatchUp, fullPath);
            }
        }

        // Trying to reuse a check can reject the drive.
        if (_rejectedDrives.TryGetValue(driveLetter, out rejection))
        {
            return Unavailable(ToCounter(rejection), fullPath);
        }

        Interlocked.Increment(ref _foldersOpened);

        // ReadFolder counts its own reasons for being unavailable.
        DirectoryStampStatus status = ReadFolder(fullPath, driveLetter, out stamp);
        if (status != DirectoryStampStatus.Unavailable)
        {
            _statistics.Record(status == DirectoryStampStatus.Available ? DirectoryCacheCounter.StampReads : DirectoryCacheCounter.StampMissing, fullPath);
        }

        return status;
    }

    /// <summary>
    /// Tracks a folder and every folder above it, and catches up with the journal, so the folder's version is current and a
    /// later change to any of them is noticed.
    /// </summary>
    /// <remarks>
    /// Tracking the folders above opens each of them, so a folder already checked at its current version isn't walked again.
    /// The result is remembered in <c>_checkedFolders</c>. Callers hold <c>_lock</c>, because the volume's state isn't
    /// thread-safe; that includes the walk, which tracks the folders above as it opens them.
    /// </remarks>
    /// <param name="path">The folder.</param>
    /// <param name="volumeId">The volume the folder is on.</param>
    /// <param name="id">The folder's file ID.</param>
    /// <param name="state">The volume's journal state.</param>
    /// <param name="reader">The volume's journal.</param>
    /// <param name="walkAncestors">Tracks the folders above; tests replace it. Defaults to <see cref="TrackAncestors"/>.</param>
    /// <param name="version">The folder's version, when this returns <see langword="true"/>.</param>
    /// <param name="failure">Why the folder can't be stamped, when this returns <see langword="false"/>.</param>
    /// <param name="usn">The USN of the folder's latest change when it was opened; see <see cref="TrackedFolders.Track"/>.</param>
    /// <param name="parentId">The file ID of the folder's parent, used by the default walk to confirm the folders above.</param>
    internal bool TryTrackWithAncestors(string path, Guid volumeId, FileId id, JournalState state, IJournalReader reader,
        Func<string, bool>? walkAncestors, out long version, out DirectoryCacheCounter failure, long usn = TrackedFolders.UnknownUsn,
        FileId parentId = default)
    {
        // Unless a step below says otherwise, the read fails because the folder changed while it was checked.
        failure = DirectoryCacheCounter.StampUnavailableOther;
        int remainingBytes = JournalState.MaximumCatchUpBytes;
        try
        {
            // Track before catching up, so every record from now on applies to the folder, including changes made after it
            // was opened.
            state.Folders.Track(path, id, usn);
            if (!state.CatchUp(reader, ref remainingBytes))
            {
                version = 0;
                failure = DirectoryCacheCounter.StampUnavailableJournalCatchUp;
                return false;
            }

            if (!state.Folders.TryGetVersion(path, id, out version))
            {
                return false;
            }

            // A check at this version is still valid. This happens when the read couldn't reuse the check without opening the
            // folder: no drive letters were given, or another thread checked the folder meanwhile.
            var checkedFolder = new CheckedFolder(volumeId, id, state.Folders.Epoch, version);
            if (_checkedFolders.TryGetValue(path, out CheckedFolder previous) && previous == checkedFolder)
            {
                return true;
            }

            Interlocked.Increment(ref _ancestorWalks);
            if (!(walkAncestors is not null ? walkAncestors(path) : TrackAncestors(path, parentId, state.Folders)))
            {
                // A folder above isn't a plain folder that the folder below is in, which most often means it is a link.
                failure = DirectoryCacheCounter.StampUnavailableLinkedPath;
                return false;
            }

            // Opening the folders above took time. Catch up again, and trust the result only if nothing changed meanwhile: the
            // epoch changes if tracking started over (tracking a new path does that when tracking is full), and the version if
            // the folder's entries changed. Rather than reason about such a change, the read fails and the next one starts over.
            if (!state.CatchUp(reader, ref remainingBytes))
            {
                failure = DirectoryCacheCounter.StampUnavailableJournalCatchUp;
                return false;
            }

            if (state.Folders.Epoch != checkedFolder.Epoch || !state.Folders.TryGetVersion(path, id, out long current) || current != version)
            {
                return false;
            }

            if (_checkedFolders.Count >= MaximumCheckedFolders && !_checkedFolders.ContainsKey(path))
            {
                _checkedFolders.Clear();
            }

            _checkedFolders[path] = checkedFolder;
            return true;
        }
        finally
        {
            CountJournalBytesRead(remainingBytes);
        }
    }

    /// <summary>
    /// Tracks each folder above <paramref name="path"/> up to the drive root, so that moving or replacing any of them is
    /// noticed. Each one must be the folder the one below it is actually in: its file ID must match the child's parent ID.
    /// </summary>
    /// <param name="path">The folder whose ancestors to track.</param>
    /// <param name="parentId">The file ID of <paramref name="path"/>'s parent.</param>
    /// <param name="folders">The volume's tracked folders.</param>
    /// <param name="readIdentity">Reads a folder's identity; tests replace it. Defaults to opening the folder.</param>
    internal static bool TrackAncestors(string path, FileId parentId, TrackedFolders folders, IdentityReader? readIdentity = null)
    {
        path = TrackedFolders.Normalize(path);
        string? ancestor = Path.GetDirectoryName(path);
        while (ancestor is not null)
        {
            // The folders above an ancestor that is already tracked to the root are tracked too.
            if (folders.IsTrackedToRoot(ancestor, parentId))
            {
                break;
            }

            // No path check is needed here: the folder's own real path was checked, and each ancestor must be the very
            // folder the journal names as the parent of the one below it.
            JournalRecord identity;
            bool read = readIdentity is null ? NativeFolder.TryReadIdentity(ancestor, out identity) : readIdentity(ancestor, out identity);
            if (!read || identity.Id != parentId)
            {
                return false;
            }

            folders.Track(ancestor, identity.Id, identity.Usn, listed: false);
            parentId = identity.ParentId;
            ancestor = Path.GetDirectoryName(ancestor);
        }

        return folders.MarkTrackedToRoot(path);
    }

    /// <summary>
    /// Closes every journal and forgets everything checked and rejected.
    /// </summary>
    internal void Clear()
    {
        lock (_lock)
        {
            foreach (JournalVolume volume in _volumes.Values)
            {
                volume.Dispose();
            }

            _volumes.Clear();
            _rejectedDrives.Clear();
            _checkedFolders.Clear();
            _linkedPaths.Clear();
            Interlocked.Exchange(ref _foldersOpened, 0);
            Interlocked.Exchange(ref _ancestorWalks, 0);
        }
    }

    internal static void TraceError(string operation) => TraceError(operation, Marshal.GetLastWin32Error());

    internal static void TraceError(string operation, int error)
        => DebugTrace.WriteLine($"Change journal: {operation} failed with Win32 error {error}.", category: nameof(DirectoryJournal));

    /// <summary>
    /// Gets the drive letter of a full path such as <c>C:\folder</c>, in upper case. UNC paths and device paths such as
    /// <c>\\?\C:\folder</c> have none.
    /// </summary>
    private static bool TryGetDriveLetter(string fullPath, out char driveLetter)
    {
        driveLetter = fullPath.Length >= 3 && fullPath[1] == ':' && fullPath[2] == '\\' ? char.ToUpperInvariant(fullPath[0]) : '\0';
        return driveLetter is >= 'A' and <= 'Z';
    }

    /// <summary>
    /// A stamp doesn't need to name the volume: epochs are unique across all volumes in the process (see
    /// <see cref="TrackedFolders.Epoch"/>).
    /// </summary>
    private static DirectoryChangeStamp ToStamp(ulong epoch, FileId id, long version) => new(epoch, id.Low, id.High, version);

    private static DirectoryCacheCounter ToCounter(DriveRejection rejection) => rejection switch
    {
        DriveRejection.NotFixedDrive => DirectoryCacheCounter.StampUnavailableNotFixedDrive,
        DriveRejection.UnsupportedFileSystem => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem,
        DriveRejection.AccessDenied => DirectoryCacheCounter.StampUnavailableAccessDenied,
        DriveRejection.JournalInactive => DirectoryCacheCounter.StampUnavailableJournalInactive,
        DriveRejection.InvalidJournal => DirectoryCacheCounter.StampUnavailableInvalidJournal,
        _ => DirectoryCacheCounter.StampUnavailableOther,
    };

    /// <summary>
    /// Counts the reason a folder got no stamp.
    /// </summary>
    private DirectoryStampStatus Unavailable(DirectoryCacheCounter reason, string path)
    {
        _statistics.Record(reason, path);
        return DirectoryStampStatus.Unavailable;
    }

    /// <summary>
    /// Counts the journal data a stamp read processed: its budget minus what is left.
    /// </summary>
    private void CountJournalBytesRead(int remainingBytes)
    {
        int read = JournalState.MaximumCatchUpBytes - remainingBytes;
        if (read != 0)
        {
            _statistics.Add(DirectoryCacheCounter.JournalBytesRead, read);
        }
    }

    /// <summary>
    /// What <see cref="ReuseCheckedFolder"/> found.
    /// </summary>
    private enum Reuse
    {
        /// <summary>The earlier check still holds; the stamp is set.</summary>
        Reused,

        /// <summary>There is no check to reuse, or it no longer holds; the folder must be opened.</summary>
        OpenFolder,

        /// <summary>The journal couldn't be read up to date within this read's budget. The check is kept for the next read.</summary>
        CatchUpIncomplete,
    }

    /// <summary>
    /// Stamps a folder checked by an earlier read without opening it, as long as the journal has reported no change to the
    /// folder or the folders above it since, and its drive letter still refers to the same volume.
    /// </summary>
    private Reuse ReuseCheckedFolder(string path, char driveLetter, DriveLetterVolumes driveLetters, out DirectoryChangeStamp stamp)
    {
        stamp = default;
        CheckedFolder checkedFolder;
        lock (_lock)
        {
            if (!_checkedFolders.TryGetValue(path, out checkedFolder))
            {
                return Reuse.OpenFolder;
            }
        }

        // Outside the lock: looking up a drive letter can be slow, and needs none of the journal state the lock protects.
        if (!driveLetters.RefersTo(driveLetter, checkedFolder.Volume))
        {
            return Reuse.OpenFolder;
        }

        lock (_lock)
        {
            if (!_volumes.TryGetValue(checkedFolder.Volume, out JournalVolume? volume))
            {
                ForgetCheckedFolder(path, checkedFolder);
                return Reuse.OpenFolder;
            }

            int remainingBytes = JournalState.MaximumCatchUpBytes;
            bool caughtUp = volume.State.CatchUp(volume, ref remainingBytes);
            CountJournalBytesRead(remainingBytes);
            if (!caughtUp && !volume.State.Disabled)
            {
                return Reuse.CatchUpIncomplete;
            }

            if (caughtUp
                && volume.State.Folders.Epoch == checkedFolder.Epoch
                && volume.State.Folders.TryGetVersion(path, checkedFolder.Id, out long version)
                && version == checkedFolder.Version)
            {
                stamp = ToStamp(checkedFolder.Epoch, checkedFolder.Id, version);
                return Reuse.Reused;
            }

            ForgetCheckedFolder(path, checkedFolder);
            if (volume.State.Disabled)
            {
                CloseUntrustedVolume(checkedFolder.Volume, volume, driveLetter);
            }

            return Reuse.OpenFolder;
        }
    }

    /// <summary>
    /// Forgets the check of <paramref name="path"/> unless another read replaced it while the lock was released. Callers hold
    /// <c>_lock</c>.
    /// </summary>
    private void ForgetCheckedFolder(string path, CheckedFolder checkedFolder)
    {
        if (_checkedFolders.TryGetValue(path, out CheckedFolder current) && current == checkedFolder)
        {
            _checkedFolders.Remove(path);
        }
    }

    /// <summary>
    /// Stamps a folder by opening it: checks its real path, reads its file ID, and tracks it and the folders above it.
    /// </summary>
    private DirectoryStampStatus ReadFolder(string path, char driveLetter, out DirectoryChangeStamp stamp)
    {
        stamp = default;

        // Opening for listing fails early for a folder this user can't list.
        HANDLE folder = NativeFolder.Open(path, FILE_ACCESS_RIGHTS.FILE_LIST_DIRECTORY);
        if (folder == HANDLE.INVALID_HANDLE_VALUE)
        {
            int error = Marshal.GetLastWin32Error();
            TraceError($"opening '{path}'", error);

            // Without long path support, Windows reports a path of MAX_PATH or more as not found even when it exists.
            return error is (int)WIN32_ERROR.ERROR_FILE_NOT_FOUND or (int)WIN32_ERROR.ERROR_PATH_NOT_FOUND && path.Length < PInvoke.MAX_PATH
                ? DirectoryStampStatus.Missing
                : Unavailable(error == (int)WIN32_ERROR.ERROR_ACCESS_DENIED ? DirectoryCacheCounter.StampUnavailableAccessDenied : DirectoryCacheCounter.StampUnavailableOther, path);
        }

        try
        {
            if (!NativeFolder.IsRealPath(folder, path, out Guid volumeId, out string realPath))
            {
                // A network drive fails here on every folder, so find out whether the drive can be used at all.
                if (!RejectUnlessFixedDrive(driveLetter))
                {
                    return Unavailable(DirectoryCacheCounter.StampUnavailableNotFixedDrive, path);
                }

                RememberLinkedPath(path);
                return Unavailable(DirectoryCacheCounter.StampUnavailableLinkedPath, path);
            }

            // The journal belongs to _volumes, which disposes it when it is removed.
#pragma warning disable CA2000
            JournalVolume? volume = GetOrOpenVolume(volumeId, driveLetter, folder);
#pragma warning restore CA2000
            if (volume is null)
            {
                return Unavailable(_rejectedDrives.TryGetValue(driveLetter, out DriveRejection rejection)
                    ? ToCounter(rejection) : DirectoryCacheCounter.StampUnavailableOther, path);
            }

            AfterPathCheck?.Invoke(path);
            if (!NativeFolder.TryReadIdentity(folder, out JournalRecord identity))
            {
                // A link opens as itself, so it passes the path check but isn't a plain folder.
                if ((identity.Attributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    RememberLinkedPath(path);
                    return Unavailable(DirectoryCacheCounter.StampUnavailableLinkedPath, path);
                }

                return Unavailable(DirectoryCacheCounter.StampUnavailableOther, path);
            }

            lock (_lock)
            {
                // The volume may have been closed meanwhile.
                if (!_volumes.TryGetValue(volumeId, out JournalVolume? current) || current != volume)
                {
                    return Unavailable(DirectoryCacheCounter.StampUnavailableOther, path);
                }

                if (!TryTrackWithAncestors(path, volumeId, identity.Id, volume.State, volume, walkAncestors: null, out long version,
                    out DirectoryCacheCounter failure, identity.Usn, identity.ParentId))
                {
                    if (volume.State.Disabled)
                    {
                        CloseUntrustedVolume(volumeId, volume, driveLetter);
                        return Unavailable(volume.Rejection != DriveRejection.None
                            ? ToCounter(volume.Rejection) : DirectoryCacheCounter.StampUnavailableInvalidJournal, path);
                    }

                    return Unavailable(failure, path);
                }

                // Race: (1) the folder's path was checked, (2) the folder was renamed and another folder created at the path,
                // (3) the rename's records were applied before this read tracked the folder (by another read, or because the
                // identity's USN already covers them), (4) this read tracked the old folder's ID at the path.
                // Tracking is in place now, so checking the path again catches a rename before this point, and the journal
                // reports any later one. The check compares names exactly, so it also catches a rename that only changes case.
                if (!NativeFolder.IsStillAt(folder, realPath))
                {
                    volume.State.Folders.Untrack(path);
                    _checkedFolders.Remove(path);
                    return Unavailable(DirectoryCacheCounter.StampUnavailableOther, path);
                }

                stamp = ToStamp(volume.State.Folders.Epoch, identity.Id, version);
                return DirectoryStampStatus.Available;
            }
        }
        finally
        {
            PInvoke.CloseHandle(folder);
        }
    }

    /// <summary>
    /// Finds the open journal of a volume, opening it on first use.
    /// </summary>
    private JournalVolume? GetOrOpenVolume(Guid volumeId, char driveLetter, HANDLE folder)
    {
        if (_volumes.TryGetValue(volumeId, out JournalVolume? volume))
        {
            return volume;
        }

        lock (_lock)
        {
            if (_volumes.TryGetValue(volumeId, out volume))
            {
                return volume;
            }

            // Another read may have rejected the drive while this one waited for the lock.
            if (_rejectedDrives.ContainsKey(driveLetter) || !RejectUnlessFixedDrive(driveLetter))
            {
                return null;
            }

            // The drive stays usable: its folders get stamps once a volume is closed.
            if (_volumes.Count >= MaximumOpenVolumes)
            {
                return null;
            }

            volume = JournalVolume.TryOpen(volumeId, folder, out DriveRejection rejection);
            if (volume is not null)
            {
                _volumes[volumeId] = volume;
            }
            else if (rejection != DriveRejection.None)
            {
                RejectDrive(driveLetter, rejection);
            }

            return volume;
        }
    }

    /// <summary>
    /// Rejects the drive unless it is a fixed disk; see <see cref="SupportedFileSystems.IsSupportedWindowsDrive"/>.
    /// </summary>
    /// <returns>Whether the drive is a fixed disk.</returns>
    private bool RejectUnlessFixedDrive(char driveLetter)
    {
        if (SupportedFileSystems.IsSupportedWindowsDrive(NativeFolder.GetDriveType(driveLetter)))
        {
            return true;
        }

        RejectDrive(driveLetter, DriveRejection.NotFixedDrive);
        return false;
    }

    private void RememberLinkedPath(string path)
    {
        if (_linkedPaths.Count < MaximumLinkedPaths)
        {
            _linkedPaths.TryAdd(path, 0);
        }
    }

    /// <summary>
    /// Stops using a volume whose journal may have missed a record, and forgets every folder checked on it. The next read
    /// opens the journal again and tracks from its current end, under a new epoch, so no earlier stamp can match. Only an
    /// error that won't go away rejects the drive letter, so later reads skip the drive without calling Windows. Callers
    /// hold <c>_lock</c>.
    /// </summary>
    private void CloseUntrustedVolume(Guid volumeId, JournalVolume volume, char driveLetter)
    {
        _volumes.TryRemove(volumeId, out _);
        volume.Dispose();

        List<string>? stale = null;
        foreach (KeyValuePair<string, CheckedFolder> entry in _checkedFolders)
        {
            if (entry.Value.Volume == volumeId)
            {
                (stale ??= []).Add(entry.Key);
            }
        }

        if (stale is not null)
        {
            foreach (string path in stale)
            {
                _checkedFolders.Remove(path);
            }
        }

        if (volume.Rejection != DriveRejection.None)
        {
            RejectDrive(driveLetter, volume.Rejection);
        }
    }

    /// <summary>
    /// Remembers that a drive can't be used. Callers may or may not hold <c>_lock</c>; it is taken so that a rejection never
    /// outlives a concurrent <see cref="Clear"/>.
    /// </summary>
    private void RejectDrive(char driveLetter, DriveRejection rejection)
    {
        lock (_lock)
        {
            _rejectedDrives[driveLetter] = rejection;
        }

        DebugTrace.WriteLine($"Change journal: drive {driveLetter}: isn't used: {rejection}.", category: nameof(DirectoryJournal));
    }

    /// <summary>
    /// A folder whose real path, file ID and ancestors were checked when it had <see cref="Version"/>. Any change to its entries
    /// means opening it again; such a change also means listing it again, which costs far more.
    /// </summary>
    private readonly record struct CheckedFolder(Guid Volume, FileId Id, ulong Epoch, long Version);
}
#endif
