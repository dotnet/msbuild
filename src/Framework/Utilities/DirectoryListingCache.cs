// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.IO;
#if NET
using System.IO.Enumeration;
#endif
using System.Threading;
using Microsoft.Build.Eventing;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared.FileSystem;

namespace Microsoft.Build.Shared;

/// <summary>
/// Caches directory listings, glob results and missing paths for reuse across project evaluations and builds. Each entry is
/// stored with the stamp of the directory it came from, and is reused only while that stamp hasn't changed.
/// </summary>
/// <remarks>
/// <para>
/// The cache's owner (a build manager or a worker node) keeps it across builds. Entries not used in the last
/// <see cref="MaximumIdleBuilds"/> builds are dropped when a build starts, and new entries are refused while the cache
/// holds about <see cref="DefaultMaximumCachedBytes"/> of paths, so a long-lived owner's memory stays bounded.
/// </para>
/// <para>
/// Each evaluation uses its own view of the owner's cache (<see cref="CreateEvaluationCache"/>). A view shares all entries
/// with the owner, and remembers the stamps its listings were checked against, so every glob of the evaluation sees a
/// directory as it was when the evaluation first listed it. A missing path is checked against the folder's current stamp
/// instead, the first time the evaluation asks; its file system then remembers the answer.
/// </para>
/// </remarks>
internal sealed class DirectoryListingCache
{
    /// <summary>
    /// About how much memory the shared listings and glob results may use: their keys, their paths (listing entries, glob
    /// result files and glob dependencies) and the entries themselves.
    /// </summary>
    internal const long DefaultMaximumCachedBytes = 100L * 1024 * 1024;

    /// <summary>
    /// The memory an entry uses besides its key and its paths: its objects, its stamp and its slot in a dictionary.
    /// </summary>
    internal const long EntryOverhead = 256;

    /// <summary>
    /// The memory a path uses besides its characters: the string object and the reference to it.
    /// </summary>
    private const long PathOverhead = 32;

    /// <summary>
    /// Entries not used in this many consecutive builds are dropped when the next build starts.
    /// </summary>
    internal const int MaximumIdleBuilds = 3;

    /// <summary>
    /// The most directories remembered as being on a filesystem that is never trusted. Others are just checked again.
    /// </summary>
    private const int MaximumUnsupportedDirectories = 65536;

    /// <summary>
    /// The most missing paths recorded. Others are probed again each time.
    /// </summary>
    private const int MaximumMissingPaths = 65536;

    // Listings, missing paths and glob keys compare paths exactly: even on Windows a folder can be case-sensitive, so two
    // spellings may be two folders.
    private readonly ConcurrentDictionary<(string Directory, FileMatcher.FileSystemEntity Kind), Listing> _listings;
    private readonly ConcurrentDictionary<string, MissingPath> _missingPaths;
    private readonly ConcurrentDictionary<string, GlobResultCache.Entry> _globResults;

    // Each directory's reason. Compares paths like the platform does: taking two spellings for one folder here only turns
    // caching off for both.
    private readonly ConcurrentDictionary<string, DirectoryCacheCounter> _unsupportedDirectories;

    private readonly DirectoryStampReader? _readStamp;
    private readonly Retention _retention;

    // Set in an evaluation's view; null in the owner's cache.
    private readonly DirectoryListingCache? _owner;

    // The stamps this evaluation checked its listings against. A plain dictionary under a lock held while a stamp is read, so
    // the evaluation reads each directory's stamp only once; its stamp reads don't run in parallel.
    private readonly Dictionary<string, StampRead>? _evaluationStamps;

    // Linux and macOS: whether a directory, at a stamp, contains a symbolic link, so that an evaluation lists a directory only
    // once to find out, for all kinds of listings.
    private readonly Dictionary<string, (DirectoryChangeStamp Stamp, bool HasLink)>? _symbolicLinkChecks;
    private readonly DirectoryCacheStatistics _statistics;
    private readonly DirectoryCacheRecheck _recheck;
#if FEATURE_WINDOWSINTEROP
    private readonly DirectoryJournal? _journal;
    private readonly DriveLetterVolumes? _driveLetters;
#endif

    internal DirectoryListingCache() : this((DirectoryStampReader?)null)
    {
    }

    /// <param name="recheck">Which hits to check against the disk. A build manager or worker node uses
    /// <see cref="DirectoryCacheRecheck.ModeFromEnvironment"/>.</param>
    internal DirectoryListingCache(DirectoryCacheRecheckMode recheck) : this(null, DefaultMaximumCachedBytes, recheck)
    {
    }

    /// <param name="readStamp">Reads directory stamps instead of the native journal or metadata; for tests.</param>
    /// <param name="maximumCachedBytes">The memory budget of listings and glob results; for tests.</param>
    /// <param name="recheck">Which hits to check against the disk.</param>
    internal DirectoryListingCache(DirectoryStampReader? readStamp, long maximumCachedBytes = DefaultMaximumCachedBytes,
        DirectoryCacheRecheckMode recheck = DirectoryCacheRecheckMode.Off)
    {
        _listings = new();
        _statistics = new();
        _recheck = new(recheck);
        _unsupportedDirectories = new(FileUtilities.PathComparer);
        _missingPaths = new(StringComparer.Ordinal);
        _retention = new(maximumCachedBytes);
        _globResults = new(StringComparer.Ordinal);
        _readStamp = readStamp;
#if FEATURE_WINDOWSINTEROP
        if (NativeMethods.IsWindows)
        {
            _journal = new DirectoryJournal(_statistics);
        }
#endif
    }

    private DirectoryListingCache(DirectoryListingCache owner)
    {
        _owner = owner;
        _listings = owner._listings;
        _statistics = owner._statistics;
        _recheck = owner._recheck;
        _readStamp = owner._readStamp;
        _unsupportedDirectories = owner._unsupportedDirectories;
        _missingPaths = owner._missingPaths;
        _retention = owner._retention;
        _globResults = owner._globResults;
        _evaluationStamps = new(StringComparer.Ordinal);
        _symbolicLinkChecks = NativeMethods.IsWindows ? null : new(StringComparer.Ordinal);
#if FEATURE_WINDOWSINTEROP
        _journal = owner._journal;
        _driveLetters = NativeMethods.IsWindows && _journal is not null && _readStamp is null ? new DriveLetterVolumes() : null;
#endif
    }

    /// <summary>
    /// The owner's cache, which this view shares; this cache itself when it is the owner's.
    /// </summary>
    internal DirectoryListingCache Shared => _owner ?? this;

    /// <summary>
    /// Validated glob results shared by every evaluation of this cache's owner. <see cref="TryAddGlobResult"/> and
    /// <see cref="RemoveGlobResult"/> change them, accounting for their size.
    /// </summary>
    internal IReadOnlyDictionary<string, GlobResultCache.Entry> GlobResults => _globResults;

    /// <summary>
    /// About how much memory the shared listings and glob results use.
    /// </summary>
    internal long CachedBytes => Volatile.Read(ref _retention.Bytes);

    /// <summary>
    /// Outcomes counted by this cache and every evaluation that used it.
    /// </summary>
    internal DirectoryCacheStatistics Statistics => _statistics;

    /// <summary>
    /// Creates a view of the owner's cache for one evaluation.
    /// </summary>
    internal DirectoryListingCache CreateEvaluationCache() => new(Shared);

    /// <summary>
    /// This cache, if it is already an evaluation's view; otherwise a new view.
    /// </summary>
    internal DirectoryListingCache ForEvaluation() => _owner is not null ? this : CreateEvaluationCache();

    /// <summary>
    /// Starts a build of this cache's owner and drops the entries that the last <see cref="MaximumIdleBuilds"/> builds
    /// didn't use. Call it on the owner's cache when no evaluation is using it.
    /// </summary>
    /// <returns>This cache.</returns>
    internal DirectoryListingCache BeginBuild()
    {
        _recheck.BeginBuild();
        int oldest = Interlocked.Increment(ref _retention.Build) - MaximumIdleBuilds;
        int dropped = 0;
        foreach (KeyValuePair<(string Directory, FileMatcher.FileSystemEntity Kind), Listing> pair in _listings)
        {
            if (pair.Value.LastUsedBuild < oldest && TryRemoveExact(_listings, pair.Key, pair.Value))
            {
                _retention.Release(pair.Value.Size);
                dropped++;
            }
        }

        foreach (KeyValuePair<string, GlobResultCache.Entry> pair in _globResults)
        {
            if (pair.Value.LastUsedBuild < oldest && RemoveGlobResult(pair.Key, pair.Value))
            {
                dropped++;
            }
        }

        foreach (KeyValuePair<string, MissingPath> pair in _missingPaths)
        {
            if (pair.Value.LastUsedBuild < oldest && TryRemoveExact(_missingPaths, pair.Key, pair.Value))
            {
                dropped++;
            }
        }

        if (dropped != 0)
        {
            _statistics.Add(DirectoryCacheCounter.IdleEntriesDropped, dropped);
        }

        return this;
    }

    /// <summary>
    /// Stores a glob result unless the cache is full. An existing result for the key is kept: another evaluation just
    /// stored it, or it couldn't be checked and will be checked again.
    /// </summary>
    internal bool TryAddGlobResult(string key, GlobResultCache.Entry entry)
    {
        entry.LastUsedBuild = _retention.Build;
        long size = SizeOf(key) + entry.Size;

        // A result that is already stored is kept; its store was counted when it was added.
        if (_globResults.ContainsKey(key))
        {
            return false;
        }

        if (!_retention.TryReserve(size))
        {
            _statistics.Record(DirectoryCacheCounter.GlobNotStoredCapacity, key);
            return false;
        }

        if (_globResults.TryAdd(key, entry))
        {
            _statistics.Record(DirectoryCacheCounter.GlobStores, key);
            return true;
        }

        // Another evaluation stored a result for the key meanwhile.
        _retention.Release(size);
        return false;
    }

    internal bool RemoveGlobResult(string key, GlobResultCache.Entry entry)
    {
        if (TryRemoveExact(_globResults, key, entry))
        {
            _retention.Release(SizeOf(key) + entry.Size);
            return true;
        }

        return false;
    }

    internal void MarkUsed(GlobResultCache.Entry entry) => MarkUsed(ref entry.LastUsedBuild);

    /// <summary>
    /// Whether something read at <paramref name="stamp"/> may be stored. Windows stamps are journal versions, which change
    /// with every change; Linux and macOS stamps are times, which must first be old enough.
    /// </summary>
    internal bool CanStore(DirectoryChangeStamp stamp, DateTime utcNow)
        => NativeMethods.IsWindows || stamp.IsOldEnoughToCache(utcNow);

    /// <summary>
    /// Stores a listing and returns the snapshot to use for it, or <paramref name="entries"/> when the cache is full.
    /// </summary>
    internal IReadOnlyList<string> Store(string directory, FileMatcher.FileSystemEntity kind, IReadOnlyList<string> entries, DirectoryChangeStamp stamp)
    {
        TryStore(directory, kind, entries, stamp, out IReadOnlyList<string> snapshot);
        return snapshot;
    }

    /// <summary>
    /// Stores a listing unless the cache is full. <paramref name="snapshot"/> is the stored snapshot to use for the
    /// listing, or <paramref name="entries"/> when it wasn't stored.
    /// </summary>
    /// <remarks>
    /// Every evaluation that reads the listing gets the same snapshot object, which glob results recognize by its version;
    /// see <see cref="TryGetVersion"/>. The snapshot is immutable, so no evaluation can change what the others see.
    /// </remarks>
    internal bool TryStore(string directory, FileMatcher.FileSystemEntity kind, IReadOnlyList<string> entries, DirectoryChangeStamp stamp,
        out IReadOnlyList<string> snapshot)
    {
        var key = (directory, kind);
        long size = EntryOverhead + SizeOf(directory) + SizeOf(entries);
        IReadOnlyList<string>? stored = null;
        while (true)
        {
            bool exists = _listings.TryGetValue(key, out Listing? current);
            if (exists && current!.Stamp == stamp)
            {
                // Another evaluation stored the same listing first; use its snapshot.
                MarkUsed(ref current.LastUsedBuild);
                snapshot = current.Entries;
                return true;
            }

            if (!_retention.TryReserve(size))
            {
                snapshot = entries;
                return false;
            }

            stored ??= entries is ImmutableArray<string> ? entries : ImmutableArray.CreateRange(entries);
            var replacement = new Listing(stored, stamp, size, _retention.Build, Interlocked.Increment(ref _retention.LastListingVersion));
            if (exists
                ? _listings.TryUpdate(key, replacement, current!)
                : _listings.TryAdd(key, replacement))
            {
                if (exists)
                {
                    _retention.Release(current!.Size);
                }

                snapshot = stored;
                return true;
            }

            // Another evaluation changed the entry meanwhile; start over.
            _retention.Release(size);
        }
    }

    /// <summary>
    /// Gets a stored listing if its directory hasn't changed since it was stored.
    /// </summary>
    internal bool TryGet(string directory, FileMatcher.FileSystemEntity kind, [NotNullWhen(true)] out IReadOnlyList<string>? entries)
    {
        if (!_listings.TryGetValue((directory, kind), out Listing? listing))
        {
            _statistics.Record(DirectoryCacheCounter.ListingMissesNotCached, directory);
        }
        else
        {
            DirectorySnapshotStatus status = Validate(directory, listing);
            _statistics.Record(status switch
            {
                DirectorySnapshotStatus.Valid => DirectoryCacheCounter.ListingHits,
                DirectorySnapshotStatus.Unavailable => DirectoryCacheCounter.ListingMissesUnavailable,
                _ => DirectoryCacheCounter.ListingMissesChanged,
            }, directory);

            if (status == DirectorySnapshotStatus.Valid)
            {
                entries = listing.Entries;
                return true;
            }
        }

        entries = null;
        return false;
    }

    /// <summary>
    /// Whether the hit just found should be checked against the disk; see <see cref="DirectoryCacheRecheck"/>.
    /// </summary>
    internal bool ShouldRecheckHit() => _recheck.ShouldRecheck();

    /// <summary>
    /// Compares a listing hit with the folder's entries read just now.
    /// </summary>
    /// <param name="directory">The folder.</param>
    /// <param name="kind">The kind of listing.</param>
    /// <param name="cached">The entries the hit returned.</param>
    /// <param name="fresh">The entries read just now, or <see langword="null"/> if the folder couldn't be listed.</param>
    /// <returns>The entries to use: <paramref name="cached"/> if they match or can't be compared; otherwise the fresh ones,
    /// after the stale listing is dropped.</returns>
    internal IReadOnlyList<string> RecheckListing(string directory, FileMatcher.FileSystemEntity kind, IReadOnlyList<string> cached, IReadOnlyList<string>? fresh)
    {
        if (fresh is null)
        {
            _statistics.Increment(DirectoryCacheCounter.RecheckInconclusive);
            return cached;
        }

        _statistics.Increment(DirectoryCacheCounter.RecheckedHits);
        if (DirectoryCacheRecheck.SameEntries(cached, fresh))
        {
            return cached;
        }

        DirectoryCacheCounter cause = DirectoryCacheCounter.StaleChangedAfterCheck;
        if (_listings.TryGetValue((directory, kind), out Listing? listing) && ReferenceEquals(listing.Entries, cached))
        {
            DirectoryStampStatus status = ReadUncachedStamp(directory, out DirectoryChangeStamp current);
            cause = DirectoryCacheRecheck.Classify(status, current, listing.Stamp, DateTime.UtcNow);
            RemoveStaleListing((directory, kind), listing.Stamp);
        }

        ReportStale(DirectoryCacheCounter.StaleListingHits, cause, directory, DirectoryCacheRecheck.Describe(cached, fresh));
        return fresh;
    }

    /// <summary>
    /// Compares a glob hit with the glob expanded from the disk just now.
    /// </summary>
    /// <param name="key">The glob's key.</param>
    /// <param name="entry">The stored result the hit returned.</param>
    /// <param name="fresh">The files found just now, or <see langword="null"/> if the glob failed.</param>
    /// <param name="forget">Forgets what the evaluation that reused the result keeps about one of its dependencies.</param>
    /// <returns>The files to use: the cached ones if they match or can't be compared; otherwise the fresh ones, after the stale
    /// result and what it was computed from are dropped.</returns>
    internal string[] RecheckGlob(string key, GlobResultCache.Entry entry, string[]? fresh, Action<GlobResultCache.Dependency>? forget)
    {
        string[] cached = entry.Files;
        if (fresh is null)
        {
            _statistics.Increment(DirectoryCacheCounter.RecheckInconclusive);
            return cached;
        }

        _statistics.Increment(DirectoryCacheCounter.RecheckedHits);
        if (DirectoryCacheRecheck.SameEntries(cached, fresh))
        {
            return cached;
        }

        DirectoryCacheCounter cause = DirectoryCacheCounter.StaleChangedAfterCheck;
        if (_globResults.TryGetValue(key, out GlobResultCache.Entry? current) && ReferenceEquals(current, entry))
        {
            cause = ClassifyStaleGlob(entry);
            RemoveGlobResult(key, entry);
        }

        // The listings and missing paths the result was computed from may be stale too, both here and in the evaluation that
        // reused them, where a later glob would otherwise still use them.
        foreach (GlobResultCache.Dependency dependency in entry.Dependencies)
        {
            if (dependency.IsListing)
            {
                if (_listings.TryGetValue((dependency.Path, dependency.Entities), out Listing? listing) && listing.Version == dependency.ListingVersion)
                {
                    RemoveStaleListing((dependency.Path, dependency.Entities), listing.Stamp);
                }
            }
            else if (!dependency.Exists && TryNormalizeProbePath(dependency.Path, out string fullPath)
                && _missingPaths.TryGetValue(fullPath, out MissingPath? missing))
            {
                TryRemoveExact(_missingPaths, fullPath, missing);
            }

            forget?.Invoke(dependency);
        }

        ReportStale(DirectoryCacheCounter.StaleGlobHits, cause, key, DirectoryCacheRecheck.Describe(cached, fresh));
        return fresh;
    }

    /// <summary>
    /// Records whether a path that a hit reported missing exists on disk, as just probed. One that exists is reported stale,
    /// and its record dropped.
    /// </summary>
    internal void RecheckMissingPath(string path, bool exists)
    {
        _statistics.Increment(DirectoryCacheCounter.RecheckedHits);
        if (!exists)
        {
            return;
        }

        DirectoryCacheCounter cause = DirectoryCacheCounter.StaleChangedAfterCheck;
        if (TryNormalizeProbePath(path, out string fullPath) && _missingPaths.TryGetValue(fullPath, out MissingPath? missing))
        {
            DirectoryStampStatus status = ReadUncachedStamp(missing.Parent, out DirectoryChangeStamp current);
            cause = DirectoryCacheRecheck.Classify(status, current, missing.Stamp, DateTime.UtcNow);
            TryRemoveExact(_missingPaths, fullPath, missing);
        }

        ReportStale(DirectoryCacheCounter.StaleMissingPathHits, cause, path, "cached: missing; on disk: exists");
    }

    /// <summary>
    /// Why a glob result was stale: <see cref="DirectoryCacheCounter.StaleChangedAfterCheck"/> if a folder it depends on changed
    /// since it was stored, otherwise the cause of the first folder it depends on.
    /// </summary>
    private DirectoryCacheCounter ClassifyStaleGlob(GlobResultCache.Entry entry)
    {
        DateTime utcNow = DateTime.UtcNow;
        DirectoryCacheCounter? cause = null;
        foreach (GlobResultCache.Dependency dependency in entry.Dependencies)
        {
            string folder;
            DirectoryChangeStamp stored;
            if (dependency.IsListing)
            {
                if (!_listings.TryGetValue((dependency.Path, dependency.Entities), out Listing? listing) || listing.Version != dependency.ListingVersion)
                {
                    return DirectoryCacheCounter.StaleChangedAfterCheck;
                }

                (folder, stored) = (dependency.Path, listing.Stamp);
            }
            else if (!dependency.Exists)
            {
                if (!TryNormalizeProbePath(dependency.Path, out string fullPath) || !_missingPaths.TryGetValue(fullPath, out MissingPath? missing))
                {
                    return DirectoryCacheCounter.StaleChangedAfterCheck;
                }

                (folder, stored) = (missing.Parent, missing.Stamp);
            }
            else
            {
                // An existing folder the glob didn't list has no stamp to compare.
                continue;
            }

            DirectoryStampStatus status = ReadUncachedStamp(folder, out DirectoryChangeStamp current);
            DirectoryCacheCounter folderCause = DirectoryCacheRecheck.Classify(status, current, stored, utcNow);
            if (folderCause == DirectoryCacheCounter.StaleChangedAfterCheck)
            {
                return folderCause;
            }

            cause ??= folderCause;
        }

        return cause ?? DirectoryCacheCounter.StaleStampUnchanged;
    }

    /// <summary>
    /// Counts a stale hit by its kind and cause and, when a listener asked for directory cache events, reports its path.
    /// </summary>
    private void ReportStale(DirectoryCacheCounter kind, DirectoryCacheCounter cause, string path, string difference)
    {
        _statistics.Increment(kind);
        _statistics.Increment(cause);
        if (MSBuildEventSource.Log.IsEnabled(EventLevel.Warning, MSBuildEventSource.Keywords.DirectoryCache))
        {
            MSBuildEventSource.Log.DirectoryCacheStaleHit(
                DirectoryCacheStatistics.GetName((int)kind), path, DirectoryCacheStatistics.GetName((int)cause), difference);
        }
    }

    /// <summary>
    /// Gets the version of the stored listing if <paramref name="entries"/> is its snapshot.
    /// </summary>
    internal bool TryGetVersion(string directory, FileMatcher.FileSystemEntity kind, IReadOnlyList<string> entries, out long version)
    {
        if (_listings.TryGetValue((directory, kind), out Listing? listing) && ReferenceEquals(listing.Entries, entries))
        {
            version = listing.Version;
            return true;
        }

        version = 0;
        return false;
    }

    /// <summary>
    /// Gets the entries of the stored listing with <paramref name="version"/>, or <see langword="null"/> if that listing has
    /// been replaced or removed.
    /// </summary>
    internal IReadOnlyList<string>? GetSnapshot(string directory, FileMatcher.FileSystemEntity kind, long version)
        => _listings.TryGetValue((directory, kind), out Listing? listing) && listing.Version == version ? listing.Entries : null;

    /// <summary>
    /// Checks that the stored listing with <paramref name="version"/> is still current, and gets its entries. A glob's check
    /// of its dependency isn't a listing lookup, so it isn't counted like <see cref="TryGet"/>.
    /// </summary>
    internal DirectorySnapshotStatus ValidateListing(string directory, FileMatcher.FileSystemEntity kind, long version, out IReadOnlyList<string>? entries)
    {
        if (!_listings.TryGetValue((directory, kind), out Listing? listing) || listing.Version != version)
        {
            entries = null;
            return DirectorySnapshotStatus.Mismatch;
        }

        entries = listing.Entries;
        return Validate(directory, listing);
    }

    internal bool TryReadStamp(string directory, out DirectoryChangeStamp stamp)
        => ReadStamp(directory, out stamp) == DirectoryStampStatus.Available;

    /// <summary>
    /// Reads a directory's stamp again after listing it, bypassing this evaluation's memo, so that a listing that changed
    /// while it was read is never stored.
    /// </summary>
    internal bool TryReadStampAfterEnumeration(string directory, out DirectoryChangeStamp stamp)
        => ReadUncachedStamp(directory, out stamp) == DirectoryStampStatus.Available;

    /// <summary>
    /// Checks whether <paramref name="path"/> is still proven missing: it was recorded missing, and the folder it would be in
    /// hasn't changed since. Any other path is a <see cref="DirectorySnapshotStatus.Mismatch"/>.
    /// </summary>
    internal DirectorySnapshotStatus ValidateMissingPath(string path) => ValidateMissingPath(path, count: false);

    /// <summary>
    /// <see cref="ValidateMissingPath(string)"/> for an existence probe, which also counts the outcome. Only probes count, so
    /// a glob that checks the same path again doesn't count it twice. A path without a record isn't counted: most probed
    /// paths exist.
    /// </summary>
    internal DirectorySnapshotStatus ProbeMissingPath(string path) => ValidateMissingPath(path, count: true);

    private DirectorySnapshotStatus ValidateMissingPath(string path, bool count)
    {
        if (!TryNormalizeProbePath(path, out string fullPath) || !_missingPaths.TryGetValue(fullPath, out MissingPath? missing))
        {
            return DirectorySnapshotStatus.Mismatch;
        }

        // The current stamp, not one this evaluation read earlier: the path may have been created since.
        DirectoryStampStatus status = ReadUncachedStamp(missing.Parent, out DirectoryChangeStamp stamp);
        if (status == DirectoryStampStatus.Unavailable)
        {
            if (count)
            {
                _statistics.Record(DirectoryCacheCounter.MissingPathMissesUnavailable, path);
            }

            return DirectorySnapshotStatus.Unavailable;
        }

        if (status == DirectoryStampStatus.Available && stamp == missing.Stamp)
        {
            MarkUsed(ref missing.LastUsedBuild);
            if (count)
            {
                _statistics.Record(DirectoryCacheCounter.MissingPathHits, path);
            }

            return DirectorySnapshotStatus.Valid;
        }

        if (count)
        {
            _statistics.Record(DirectoryCacheCounter.MissingPathMissesChanged, path);
        }

        TryRemoveExact(_missingPaths, fullPath, missing);
        return DirectorySnapshotStatus.Mismatch;
    }

    /// <summary>
    /// Records that <paramref name="path"/> doesn't exist, if that can be proven by a stamp.
    /// </summary>
    /// <remarks>
    /// The proof is the stamp of the nearest folder above the path that exists: while that folder is unchanged, its missing
    /// child, and so the path, can't appear.
    /// </remarks>
    internal bool TryRecordMissingPath(string path, IFileSystem fileSystem)
        => RecordMissingPath(path, fileSystem) == DirectoryCacheCounter.MissingPathRecords;

    /// <summary>
    /// <see cref="TryRecordMissingPath"/> for a path an existence probe just found missing, which also counts the outcome.
    /// </summary>
    internal bool TryRecordProbedMissingPath(string path, IFileSystem fileSystem)
    {
        DirectoryCacheCounter outcome = RecordMissingPath(path, fileSystem);
        _statistics.Record(outcome, path);
        return outcome == DirectoryCacheCounter.MissingPathRecords;
    }

    private DirectoryCacheCounter RecordMissingPath(string path, IFileSystem fileSystem)
    {
        if (!TryNormalizeProbePath(path, out string fullPath))
        {
            return DirectoryCacheCounter.MissingPathNotRecordedUnsupportedPath;
        }

        try
        {
            // Walk up to the nearest existing folder; missingChild is its child on the way to the path.
            string missingChild = fullPath;
            string? parent = Path.GetDirectoryName(missingChild);
            while (parent is not null)
            {
                DirectoryStampStatus status = ReadUncachedStamp(parent, out DirectoryChangeStamp stamp);
                if (status == DirectoryStampStatus.Missing)
                {
                    missingChild = parent;
                    parent = Path.GetDirectoryName(parent);
                    continue;
                }

                if (status != DirectoryStampStatus.Available)
                {
                    return DirectoryCacheCounter.MissingPathNotRecordedNoStamp;
                }

                if (!CanStore(stamp, DateTime.UtcNow))
                {
                    return DirectoryCacheCounter.MissingPathNotRecordedTooRecent;
                }

                // Nothing may exist at the child, whatever kind of existence check found the path missing: a record answers
                // them all. The stamp was read before this check, so the child can't have appeared unnoticed in between.
                try
                {
                    fileSystem.GetAttributes(missingChild);
                    return DirectoryCacheCounter.MissingPathNotRecordedExists;
                }
                catch (FileNotFoundException)
                {
                }
                catch (DirectoryNotFoundException)
                {
                }

                if (_missingPaths.Count >= MaximumMissingPaths && !_missingPaths.ContainsKey(fullPath))
                {
                    return DirectoryCacheCounter.MissingPathNotRecordedCapacity;
                }

                _missingPaths[fullPath] = new(parent, stamp, _retention.Build);
                return DirectoryCacheCounter.MissingPathRecords;
            }
        }
        catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
        {
            DebugTrace.WriteLine($"Could not qualify missing path '{path}': {ex.Message}", category: nameof(DirectoryListingCache));
        }

        return DirectoryCacheCounter.MissingPathNotRecordedNoStamp;
    }

    /// <summary>
    /// Whether this cache may try to read stamps of <paramref name="directory"/> at all.
    /// </summary>
    internal bool CanAttemptSharing(string directory) => GetBlocker(directory) is null;

    /// <summary>
    /// Why this cache can't read stamps of <paramref name="directory"/>, or <see langword="null"/> when it may try.
    /// </summary>
    private DirectoryCacheCounter? GetBlocker(string directory)
    {
        if (_unsupportedDirectories.TryGetValue(directory, out DirectoryCacheCounter reason))
        {
            return reason;
        }
#if FEATURE_WINDOWSINTEROP
        if (NativeMethods.IsWindows && _journal is not null)
        {
            try
            {
                return _journal.GetBlocker(directory);
            }
            catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
            {
                // The journal can't parse the path, so it can't stamp it. The caller's own file system call reports the path.
                return DirectoryCacheCounter.StampUnavailableOther;
            }
        }
#endif
        return null;
    }

    /// <summary>
    /// Brings an existence probe's path to the full form missing paths are recorded under.
    /// </summary>
    /// <remarks>
    /// A path in a directory the cache can't stamp, such as a UNC path, passes: recording it fails when its parent's stamp is
    /// read, which counts the reason each time.
    /// </remarks>
    /// <returns><see langword="false"/> for a path that no folder's stamp covers.</returns>
    private static bool TryNormalizeProbePath(string path, out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            fullPath = Path.GetFullPath(path);

            // A short 8.3 name ("~") is another spelling of a folder, and an alternate stream (a ":" after the drive's "C:\")
            // isn't an entry of a folder; neither is covered by a folder's stamp.
            const int DriveRootLength = 3;
            return !(NativeMethods.IsWindows && (fullPath.IndexOf('~') >= 0 || fullPath.IndexOf(':', DriveRootLength) >= 0));
        }
        catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Validates a stored listing against its directory's current stamp, and removes the directory's listings if it changed.
    /// </summary>
    private DirectorySnapshotStatus Validate(string directory, Listing listing)
    {
        DirectoryStampStatus status = ReadStamp(directory, out DirectoryChangeStamp current);
        if (status == DirectoryStampStatus.Unavailable)
        {
            return DirectorySnapshotStatus.Unavailable;
        }

        if (status == DirectoryStampStatus.Available && listing.Stamp == current)
        {
            MarkUsed(ref listing.LastUsedBuild);
            return DirectorySnapshotStatus.Valid;
        }

        // All three listing kinds come from the same directory, so those read at the same stamp changed too.
        RemoveStaleListing((directory, FileMatcher.FileSystemEntity.Files), listing.Stamp);
        RemoveStaleListing((directory, FileMatcher.FileSystemEntity.Directories), listing.Stamp);
        RemoveStaleListing((directory, FileMatcher.FileSystemEntity.FilesAndDirectories), listing.Stamp);
        return DirectorySnapshotStatus.Mismatch;
    }

    /// <summary>
    /// Removes the listing at <paramref name="key"/> if it was read at <paramref name="stamp"/>, but not one another
    /// evaluation stored meanwhile.
    /// </summary>
    private void RemoveStaleListing((string Directory, FileMatcher.FileSystemEntity Kind) key, DirectoryChangeStamp stamp)
    {
        if (_listings.TryGetValue(key, out Listing? stale) && stale.Stamp == stamp && TryRemoveExact(_listings, key, stale))
        {
            _retention.Release(stale.Size);
        }
    }

    private void MarkUsed(ref int lastUsedBuild)
    {
        int build = _retention.Build;

        // Avoid writing to entries that many threads read in the same build.
        if (lastUsedBuild != build)
        {
            lastUsedBuild = build;
        }
    }

    /// <summary>
    /// Reads a directory's stamp for its listings once per evaluation; the owner's cache, which no evaluation uses directly,
    /// reads it every time.
    /// </summary>
    private DirectoryStampStatus ReadStamp(string directory, out DirectoryChangeStamp stamp)
    {
        if (_evaluationStamps is null)
        {
            return ReadUncachedStamp(directory, out stamp);
        }

        lock (_evaluationStamps)
        {
            if (_evaluationStamps.TryGetValue(directory, out StampRead read))
            {
                _statistics.Increment(DirectoryCacheCounter.StampEvaluationReuse);
            }
            else
            {
                DirectoryStampStatus status = ReadUncachedStamp(directory, out DirectoryChangeStamp current);
                read = new(status, current);
                _evaluationStamps.Add(directory, read);
            }

            stamp = read.Stamp;
            return read.Status;
        }
    }

    private DirectoryStampStatus ReadUncachedStamp(string directory, out DirectoryChangeStamp stamp)
    {
        try
        {
            if (GetBlocker(directory) is DirectoryCacheCounter blocker)
            {
                _statistics.Record(blocker, directory);
                stamp = default;
                return DirectoryStampStatus.Unavailable;
            }

            if (_readStamp is not null)
            {
                return _readStamp(directory, out stamp);
            }
#if FEATURE_WINDOWSINTEROP
            if (NativeMethods.IsWindows && _journal is not null)
            {
                return _journal.ReadStamp(directory, out stamp, _driveLetters);
            }
#endif
            DirectoryStampStatus status = DirectoryChangeTime.Read(directory, out stamp, out DirectoryCacheCounter? unsupportedFileSystemKind);
            if (unsupportedFileSystemKind is DirectoryCacheCounter reason)
            {
                // A relative path names another directory once the current directory changes, so only full paths are remembered.
                if (Path.IsPathRooted(directory) && _unsupportedDirectories.Count < MaximumUnsupportedDirectories)
                {
                    _unsupportedDirectories.TryAdd(directory, reason);
                }

                _statistics.Record(reason, directory);
                return status;
            }

            _statistics.Record(status switch
            {
                DirectoryStampStatus.Available => DirectoryCacheCounter.StampReads,
                DirectoryStampStatus.Missing => DirectoryCacheCounter.StampMissing,
                // The system can't give stamps at all, such as Linux before 5.8.
                _ when DirectoryChangeTime.IsTurnedOff => DirectoryCacheCounter.StampUnavailableUnsupportedFileSystem,
                _ => DirectoryCacheCounter.StampUnavailableOther,
            }, directory);
            return status;
        }
        catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
        {
            DebugTrace.WriteLine($"Could not read the stamp of '{directory}': {ex.Message}", category: nameof(DirectoryListingCache));
            _statistics.Record(DirectoryCacheCounter.StampUnavailableOther, directory);
            stamp = default;
            return DirectoryStampStatus.Unavailable;
        }
    }

    /// <summary>
    /// Whether <paramref name="directory"/>, at <paramref name="stamp"/>, contains a symbolic link; see
    /// <see cref="ContainsSymbolicLink(string)"/>. An evaluation looks once per directory and stamp: replacing an entry with a
    /// link changes the directory's stamp.
    /// </summary>
    internal bool ContainsSymbolicLink(string directory, DirectoryChangeStamp stamp)
    {
        if (_symbolicLinkChecks is null)
        {
            return ContainsSymbolicLink(directory);
        }

        lock (_symbolicLinkChecks)
        {
            if (_symbolicLinkChecks.TryGetValue(directory, out (DirectoryChangeStamp Stamp, bool HasLink) check)
                && check.Stamp == stamp)
            {
                return check.HasLink;
            }
        }

        bool hasLink = ContainsSymbolicLink(directory);
        lock (_symbolicLinkChecks)
        {
            _symbolicLinkChecks[directory] = (stamp, hasLink);
        }

        return hasLink;
    }

    /// <summary>
    /// Whether a directory contains a symbolic link, or <see langword="true"/> when that can't be determined. Only Linux and
    /// macOS callers ask.
    /// </summary>
    /// <remarks>
    /// On Unix, enumeration lists a symbolic link as a file or a directory according to its target. Replacing the target
    /// does not change the containing directory's stamp, so a listing with link entries cannot be validated by that stamp.
    /// </remarks>
    internal static bool ContainsSymbolicLink(string directory)
    {
#if NET
        try
        {
            // Look at every entry, hidden ones included, and fail rather than skip an entry that can't be read.
            var links = new FileSystemEnumerable<bool>(
                directory,
                static (ref FileSystemEntry _) => true,
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
            {
                // .NET reports a Unix symbolic link as a reparse point.
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0,
            };
            using IEnumerator<bool> enumerator = links.GetEnumerator();
            return enumerator.MoveNext();
        }
        catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
        {
            return true;
        }
#else
        // .NET Framework runs only on Windows, where nobody asks.
        return true;
#endif
    }

    /// <summary>
    /// Forgets everything and closes the native handles the cache holds. Call it on the owner's cache when no evaluation is
    /// using it.
    /// </summary>
    internal void Clear()
    {
        _listings.Clear();
        _unsupportedDirectories.Clear();
        _missingPaths.Clear();
        _globResults.Clear();
        Volatile.Write(ref _retention.Bytes, 0);
#if FEATURE_WINDOWSINTEROP
        if (NativeMethods.IsWindows)
        {
            _journal?.Clear();
        }
#endif
    }

    /// <summary>
    /// About how much memory <paramref name="paths"/> use.
    /// </summary>
    internal static long SizeOf(IReadOnlyList<string> paths)
    {
        long size = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            size += SizeOf(paths[i]);
        }

        return size;
    }

    internal static long SizeOf(string path) => PathOverhead + (sizeof(char) * (long)path.Length);

    /// <summary>
    /// Removes an entry only if it still has <paramref name="value"/>, so an entry another evaluation just replaced survives.
    /// (.NET Framework has no <c>TryRemove(KeyValuePair)</c>.)
    /// </summary>
    private static bool TryRemoveExact<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key, TValue value)
        where TKey : notnull
        => ((ICollection<KeyValuePair<TKey, TValue>>)dictionary).Remove(new(key, value));

    private sealed class Listing(IReadOnlyList<string> entries, DirectoryChangeStamp stamp, long size, int build, long version)
    {
        internal readonly IReadOnlyList<string> Entries = entries;
        internal readonly DirectoryChangeStamp Stamp = stamp;
        internal readonly long Size = size;

        /// <summary>
        /// Identifies this stored listing. Glob results record it instead of holding <see cref="Entries"/>, so the entries of
        /// a replaced listing can be freed and the size budget stays accurate.
        /// </summary>
        internal readonly long Version = version;
        internal int LastUsedBuild = build;
    }

    /// <summary>
    /// A path recorded as missing, with the stamp of the nearest existing folder above it that proves it.
    /// </summary>
    private sealed class MissingPath(string parent, DirectoryChangeStamp stamp, int build)
    {
        internal readonly string Parent = parent;
        internal readonly DirectoryChangeStamp Stamp = stamp;
        internal int LastUsedBuild = build;
    }

    /// <summary>
    /// The build count and the memory budget an owner shares with its evaluation views.
    /// </summary>
    private sealed class Retention(long maximumBytes)
    {
        internal int Build;
        internal long Bytes;
        internal long LastListingVersion;

        internal bool TryReserve(long size)
        {
            if (Interlocked.Add(ref Bytes, size) <= maximumBytes)
            {
                return true;
            }

            Interlocked.Add(ref Bytes, -size);
            return false;
        }

        internal void Release(long size) => Interlocked.Add(ref Bytes, -size);
    }

    private readonly record struct StampRead(DirectoryStampStatus Status, DirectoryChangeStamp Stamp);
}
