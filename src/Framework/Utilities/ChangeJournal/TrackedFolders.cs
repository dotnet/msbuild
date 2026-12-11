// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Microsoft.Build.Shared;

/// <summary>
/// The folders of one volume that the cache depends on, kept as a tree of paths so that a change to a folder can also
/// invalidate everything below it.
/// </summary>
/// <remarks>
/// A tracked folder has a <em>version</em> that changes whenever the journal reports an entry added to, removed from or renamed
/// in that folder. A folder stops being tracked (is <em>invalidated</em>), together with every tracked folder below it, when
/// the journal reports that it was deleted, moved, turned into a link or had its permissions changed: its path may now lead
/// somewhere else. A cached listing is reused only while its folder is tracked and has the same version.
/// <para/>
/// Paths are compared without regard to case, like Windows does. In the rare folder where case matters, two names that
/// differ only by case share a node; tracking one of them under its file ID invalidates the other, which is safe. Such a
/// name never leads to a link instead: <see cref="NativeFolder.IsRealPath"/> rejects that path before it is tracked.
/// <para/>
/// Not thread-safe; <see cref="DirectoryJournal"/> serializes access.
/// </remarks>
internal sealed class TrackedFolders
{
    /// <summary>
    /// Once this many paths are tracked, tracking starts over with a new <see cref="Epoch"/>, which bounds memory. Builds
    /// rarely depend on more folders than this on one volume.
    /// </summary>
    internal const int MaximumPaths = 65536;

    /// <summary>
    /// Passed to <see cref="Track"/> when the USN of the folder's latest change isn't known.
    /// </summary>
    internal const long UnknownUsn = -1;

    /// <summary>
    /// The length of a drive root such as <c>C:\</c>, the only path that keeps its trailing separator.
    /// </summary>
    private const int DriveRootLength = 3;

    // Shared by every instance in the process, so that epochs of different volumes and of earlier tracking never repeat.
    // A stamp doesn't name its volume; its epoch tells them apart. (long, because .NET Framework can't increment a ulong
    // atomically.)
    private static long s_lastEpoch;

    private readonly Dictionary<string, Folder> _foldersByPath = new(StringComparer.OrdinalIgnoreCase);

    // A record names an item only by file ID. The same ID can be tracked under more than one path, for example after a
    // folder was moved and the old path's node hasn't been invalidated yet.
    private readonly Dictionary<FileId, List<Folder>> _foldersById = [];

    // One counter for all folders, so a folder tracked again after a change can never get a version it had before.
    private long _lastVersion;

    /// <summary>
    /// Identifies this generation of tracking. It changes whenever tracking starts over, and it is part of every stamp, so a
    /// stamp from before can never match a stamp from after.
    /// </summary>
    internal ulong Epoch { get; private set; } = NextEpoch();

    /// <summary>
    /// Brings a full path to the one spelling the tree uses: no trailing separator, except for a drive root such as
    /// <c>C:\</c>. The paths come from <see cref="Path.GetFullPath(string)"/>, which never ends one with more than one separator.
    /// </summary>
    internal static string Normalize(string path) => path.Length > DriveRootLength ? path.TrimEnd('\\') : path;

    /// <summary>
    /// Starts tracking the folder <paramref name="id"/> at <paramref name="path"/>, unless it is already tracked there.
    /// </summary>
    /// <param name="path">The folder's path.</param>
    /// <param name="id">The folder's file ID.</param>
    /// <param name="usn">The USN of the folder's latest change when it was opened, or <see cref="UnknownUsn"/>. Records up to
    /// this USN happened before the folder was looked at, so they don't invalidate it; such records can still be unread,
    /// because a folder is tracked before the journal catches up.</param>
    /// <param name="listed">Whether the cache depends on this folder's list of entries. Ancestors are tracked only so that
    /// moving them is noticed, so their entries don't matter.</param>
    internal void Track(string path, FileId id, long usn = UnknownUsn, bool listed = true)
    {
        Folder folder = GetOrAdd(Normalize(path));
        if (folder.HasId && folder.Id != id)
        {
            // A different folder now has this path, so nothing tracked below the old one applies any more. This holds even
            // if the old folder is no longer tracked: a folder below may have been tracked since, by a read whose walk up to
            // the root didn't finish.
            Invalidate(folder);
            RemoveFromIdIndex(folder);
        }

        if (!folder.HasId)
        {
            AddToIdIndex(folder, id);
        }

        // A folder that is already tracked keeps its USN and its version. Moving its USN forward could skip a record about it
        // between the two USNs, such as a move away and back. If it was tracked only as an ancestor so far, its version was
        // never part of a stamp, so it is safe to start giving it out now.
        if (!folder.IsTracked)
        {
            // A folder that has no journal record yet reports USN 0. Treat it as unknown, so a change recorded at USN 0 still
            // counts as newer than what was seen.
            folder.Usn = usn == 0 ? UnknownUsn : usn;
            folder.Version = ++_lastVersion;
            folder.IsTracked = true;
        }

        folder.IsListed |= listed;
    }

    /// <summary>
    /// Stops tracking the folder at <paramref name="path"/> and every folder below it.
    /// </summary>
    internal void Untrack(string path)
    {
        if (_foldersByPath.TryGetValue(Normalize(path), out Folder? folder))
        {
            Invalidate(folder);
        }
    }

    /// <summary>
    /// For tests: gets the current version of a tracked folder without checking which folder it is; see
    /// <see cref="TryGetVersion(string, FileId, out long)"/>.
    /// </summary>
    internal bool TryGetVersion(string path, out long version)
    {
        Folder? folder = FindListedFolder(path);
        version = folder?.Version ?? 0;
        return folder is not null;
    }

    /// <summary>
    /// Gets the current version of a tracked folder, but only if the path still belongs to the folder <paramref name="id"/>.
    /// </summary>
    internal bool TryGetVersion(string path, FileId id, out long version)
    {
        Folder? folder = FindListedFolder(path);
        bool found = folder is not null && folder.Id == id;
        version = found ? folder!.Version : 0;
        return found;
    }

    /// <summary>
    /// Whether the folder <paramref name="id"/> at <paramref name="path"/>, and every folder above it up to the drive root,
    /// are tracked, so that moving or replacing any of them would be noticed.
    /// </summary>
    internal bool IsTrackedToRoot(string path, FileId id)
        => _foldersByPath.TryGetValue(Normalize(path), out Folder? folder)
            && folder.IsTracked && folder.IsTrackedToRoot && folder.Id == id;

    /// <summary>
    /// Records that the folder at <paramref name="path"/> and all folders above it are tracked.
    /// </summary>
    /// <returns><see langword="false"/> when one of them isn't tracked, for example because one of the folders above was
    /// replaced, and tracking it under its new ID invalidated the folders below it.</returns>
    internal bool MarkTrackedToRoot(string path)
    {
        if (!_foldersByPath.TryGetValue(Normalize(path), out Folder? start))
        {
            return false;
        }

        // Check the whole chain before marking anything, so a failure never leaves part of it marked.
        for (Folder? folder = start; folder is not null && !folder.IsTrackedToRoot; folder = folder.Parent)
        {
            if (!folder.IsTracked)
            {
                return false;
            }
        }

        for (Folder? folder = start; folder is not null && !folder.IsTrackedToRoot; folder = folder.Parent)
        {
            folder.IsTrackedToRoot = true;
        }

        return true;
    }

    /// <summary>
    /// Updates the tracked folders for one journal record.
    /// </summary>
    internal void Apply(JournalRecord record)
    {
        if (record.InvalidatesFolder && _foldersById.TryGetValue(record.Id, out List<Folder>? folders))
        {
            foreach (Folder folder in folders)
            {
                // This record is about the folder itself. A change at or before the USN read when the folder was opened is
                // already reflected in what was seen.
                if (folder.IsTracked && record.Usn > folder.Usn)
                {
                    Invalidate(folder);
                }
            }
        }

        if (record.ChangesEntryList && _foldersById.TryGetValue(record.ParentId, out List<Folder>? parents))
        {
            foreach (Folder parent in parents)
            {
                // This record is about an entry of the folder, so the folder's own USN doesn't apply. An extra version
                // change only costs one listing.
                if (parent.IsTracked && parent.IsListed)
                {
                    parent.Version = ++_lastVersion;
                }
            }
        }
    }

    /// <summary>
    /// Forgets every tracked folder and starts a new <see cref="Epoch"/>.
    /// </summary>
    internal void Clear()
    {
        _foldersByPath.Clear();
        _foldersById.Clear();
        Epoch = NextEpoch();
    }

    private static ulong NextEpoch() => unchecked((ulong)Interlocked.Increment(ref s_lastEpoch));

    private Folder? FindListedFolder(string path)
        => _foldersByPath.TryGetValue(Normalize(path), out Folder? folder) && folder.IsTracked && folder.IsListed ? folder : null;

    /// <summary>
    /// Finds the node for a path, adding it and any missing nodes above it. Nodes added for ancestors aren't tracked until
    /// their own ID is known; they only connect the tree.
    /// </summary>
    /// <remarks>
    /// Adding a folder adds all its ancestors, so tracking those ancestors afterwards finds them and never starts tracking over.
    /// </remarks>
    private Folder GetOrAdd(string path)
    {
        if (_foldersByPath.TryGetValue(path, out Folder? existing))
        {
            return existing;
        }

        if (_foldersByPath.Count >= MaximumPaths)
        {
            Clear();
        }

        var folder = new Folder();
        _foldersByPath.Add(path, folder);
        Folder child = folder;
        string? parentPath = Path.GetDirectoryName(path);
        while (parentPath is not null)
        {
            if (_foldersByPath.TryGetValue(parentPath, out Folder? parent))
            {
                AddChild(parent, child);
                break;
            }

            parent = new Folder();
            _foldersByPath.Add(parentPath, parent);
            AddChild(parent, child);
            child = parent;
            parentPath = Path.GetDirectoryName(parentPath);
        }

        return folder;
    }

    private static void AddChild(Folder parent, Folder child)
    {
        child.Parent = parent;
        (parent.Children ??= []).Add(child);
    }

    private void AddToIdIndex(Folder folder, FileId id)
    {
        if (!_foldersById.TryGetValue(id, out List<Folder>? folders))
        {
            folders = [];
            _foldersById.Add(id, folders);
        }

        folders.Add(folder);
        folder.Id = id;
        folder.HasId = true;
    }

    private void RemoveFromIdIndex(Folder folder)
    {
        List<Folder> folders = _foldersById[folder.Id];
        folders.Remove(folder);
        if (folders.Count == 0)
        {
            _foldersById.Remove(folder.Id);
        }

        folder.HasId = false;
    }

    /// <summary>
    /// Stops tracking a folder and every folder below it, because their paths may now lead to different folders.
    /// </summary>
    /// <remarks>
    /// The nodes stay in the ID index: <see cref="Apply"/> calls this while going through an index list, and tracking the
    /// path again under another ID updates the index.
    /// </remarks>
    private static void Invalidate(Folder root)
    {
        var pending = new Stack<Folder>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            Folder folder = pending.Pop();
            folder.IsTracked = folder.IsListed = folder.IsTrackedToRoot = false;
            if (folder.Children is not null)
            {
                foreach (Folder child in folder.Children)
                {
                    pending.Push(child);
                }
            }
        }
    }

    /// <summary>
    /// A node of the path tree.
    /// </summary>
    private sealed class Folder
    {
        /// <summary>The folder's file ID, valid when <see cref="HasId"/>.</summary>
        internal FileId Id;

        /// <summary>Whether <see cref="Id"/> is known and the node is in the ID index.</summary>
        internal bool HasId;

        /// <summary>The USN of the folder's latest change when it was opened; see <see cref="TrackedFolders.Track"/>.</summary>
        internal long Usn;

        /// <summary>Changes whenever the folder's list of entries may have changed.</summary>
        internal long Version;

        /// <summary>Whether the folder is tracked and its path still leads to it.</summary>
        internal bool IsTracked;

        /// <summary>Whether the cache depends on the folder's list of entries.</summary>
        internal bool IsListed;

        /// <summary>Whether every folder above this one is tracked too; see <see cref="TrackedFolders.IsTrackedToRoot(string, FileId)"/>.</summary>
        internal bool IsTrackedToRoot;

        internal Folder? Parent;
        internal List<Folder>? Children;
    }
}
#endif
