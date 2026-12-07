// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared.FileSystem;

namespace Microsoft.Build.Shared;

/// <summary>
/// Shares glob results between evaluations. A result is stored with everything it was computed from, its
/// <see cref="Dependency">dependencies</see>, and is reused only while every dependency still holds.
/// </summary>
/// <remarks>
/// The results live in the <see cref="DirectoryListingCache"/>, which accounts for their size and drops unused ones. While a
/// glob runs, a <see cref="Collector"/> records its dependencies; <see cref="Store"/> then decides whether the result can be
/// shared.
/// </remarks>
internal sealed class GlobResultCache
{
    private readonly DirectoryListingCache _listings;

    internal GlobResultCache(DirectoryListingCache cache) => _listings = cache;

    /// <summary>
    /// Checks that the stored listing with <paramref name="listingVersion"/> is still current. The caller also compares it with
    /// its own evaluation's listing, so a reused glob result never disagrees with the rest of the evaluation.
    /// </summary>
    internal delegate DirectorySnapshotStatus SnapshotValidator(string path, FileMatcher.FileSystemEntity kind, long listingVersion);

    internal DirectoryCacheStatistics Statistics => _listings.Statistics;

    internal bool CanAttemptSharing(string directory) => _listings.CanAttemptSharing(directory);

    /// <summary>
    /// Records that the glob read the listing <paramref name="entries"/>. Only a listing stored in the cache can be checked
    /// for changes later, so a glob that read any other listing isn't shared.
    /// </summary>
    internal void RecordListing(Collector? collector, string path, FileMatcher.FileSystemEntity kind, IReadOnlyList<string> entries)
    {
        if (collector is null)
        {
            return;
        }

        if (!_listings.TryGetVersion(path, kind, entries, out long version))
        {
            collector.Reject(DirectoryCacheCounter.GlobNotStoredListingNotCached);
            return;
        }

        collector.Record(Dependency.Listing(path, kind, version));
    }

    /// <summary>
    /// Records whether the glob found the directory <paramref name="path"/>.
    /// </summary>
    /// <param name="collector">The glob's collector, or <see langword="null"/> when the glob isn't shared.</param>
    /// <param name="path">The directory.</param>
    /// <param name="exists">Whether the directory exists.</param>
    /// <param name="fileSystem">The file system that answered, or <see langword="null"/> when unknown. Only the real file
    /// system's answers can be proven by directory stamps.</param>
    internal void RecordExistence(Collector? collector, string path, bool exists, IFileSystem? fileSystem)
    {
        if (collector is null)
        {
            return;
        }

        if (!_listings.CanAttemptSharing(path))
        {
            collector.Reject(DirectoryCacheCounter.GlobNotStoredUnsupportedPath);
            return;
        }

        // A missing path is recorded right away, while its parent's stamp still proves it missing.
        if (!exists && !IsProvenMissing(path, fileSystem))
        {
            collector.Reject(DirectoryCacheCounter.GlobNotStoredMissingPathNotRecorded);
            return;
        }

        collector.Record(Dependency.Existence(path, exists));
    }

    /// <summary>
    /// Gets a stored glob result if everything it was computed from still holds. A result that no longer holds is removed;
    /// one that can't be checked right now is kept for later evaluations. <paramref name="rememberDirectory"/>, when given,
    /// keeps the evaluation's view of the directories the result depends on; see
    /// <see cref="CachingFileSystemWrapper.RememberDirectoryExists"/>.
    /// </summary>
    internal bool TryGet(string key, SnapshotValidator validateSnapshot, Func<string, bool> directoryExists, out string[] files,
        Func<string, bool, bool>? rememberDirectory = null)
    {
        if (TryGet(key, validateSnapshot, directoryExists, rememberDirectory, out Entry? entry))
        {
            files = entry.Files;
            return true;
        }

        files = [];
        return false;
    }

    /// <summary>
    /// Gets a stored glob result like the other overload, as the entry, which a check against the disk needs.
    /// </summary>
    internal bool TryGet(string key, SnapshotValidator validateSnapshot, Func<string, bool> directoryExists,
        Func<string, bool, bool>? rememberDirectory, [NotNullWhen(true)] out Entry? entry)
    {
        if (_listings.GlobResults.TryGetValue(key, out entry))
        {
            DirectorySnapshotStatus status = Check(entry.Dependencies, validateSnapshot, directoryExists, rememberDirectory);
            if (status == DirectorySnapshotStatus.Valid)
            {
                _listings.MarkUsed(entry);
                _listings.Statistics.Record(DirectoryCacheCounter.GlobHits, key);
                return true;
            }

            if (status == DirectorySnapshotStatus.Mismatch)
            {
                _listings.Statistics.Record(DirectoryCacheCounter.GlobMissesChanged, key);
                _listings.RemoveGlobResult(key, entry);
            }
            else
            {
                _listings.Statistics.Record(DirectoryCacheCounter.GlobMissesUnavailable, key);
            }
        }
        else
        {
            _listings.Statistics.Record(DirectoryCacheCounter.GlobMissesNotCached, key);
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// Whether the glob hit just found should be checked against the disk; see <see cref="DirectoryCacheRecheck"/>.
    /// </summary>
    internal bool ShouldRecheckHit() => _listings.ShouldRecheckHit();

    /// <summary>
    /// Compares a glob hit with the glob expanded from the disk; see <see cref="DirectoryListingCache.RecheckGlob"/>.
    /// </summary>
    internal string[] Recheck(string key, Entry entry, string[]? fresh, Action<Dependency>? forget)
        => _listings.RecheckGlob(key, entry, fresh, forget);

    /// <summary>
    /// Stores a glob result with the dependencies <paramref name="collector"/> recorded, if a later evaluation can check them.
    /// </summary>
    internal void Store(string key, string[] files, FileMatcher.SearchAction action, string? failure, Collector collector)
    {
        // Other actions log a warning or an error, or return the file spec itself, which a stored file list doesn't reproduce.
        if (failure is not null
            || action is not (FileMatcher.SearchAction.None or FileMatcher.SearchAction.RunSearch or FileMatcher.SearchAction.ReturnEmptyList))
        {
            _listings.Statistics.Record(DirectoryCacheCounter.GlobNotStoredFailed, key);
            return;
        }

        if (collector.Rejection is DirectoryCacheCounter rejection)
        {
            _listings.Statistics.Record(rejection, key);
            return;
        }

        var dependencies = ImmutableArray.CreateBuilder<Dependency>(collector.Dependencies.Count);
        foreach (Dependency dependency in collector.Dependencies.Values)
        {
            // A stored listing of a directory already proves that it exists.
            if (dependency.Kind == DependencyKind.Existence && dependency.Exists && collector.HasListing(dependency.Path))
            {
                continue;
            }

            if (!CanCheckLater(dependency))
            {
                _listings.Statistics.Record(DirectoryCacheCounter.GlobNotStoredUncheckable, key);
                return;
            }

            dependencies.Add(dependency);
        }

        // A result that depends on nothing could never be invalidated.
        if (dependencies.Count == 0)
        {
            _listings.Statistics.Record(DirectoryCacheCounter.GlobNotStoredNoDependencies, key);
            return;
        }

        _listings.TryAddGlobResult(key, new Entry(files, dependencies.ToImmutable()));
    }

    private bool IsProvenMissing(string path, IFileSystem? fileSystem)
        => fileSystem is not null
            && FileSystems.SupportsDirectoryCache(fileSystem)
            && (_listings.ValidateMissingPath(path) == DirectorySnapshotStatus.Valid || _listings.TryRecordMissingPath(path, fileSystem));

    /// <summary>
    /// Whether a later evaluation can check that <paramref name="dependency"/> still holds.
    /// </summary>
    private bool CanCheckLater(Dependency dependency)
    {
        if (dependency.IsListing)
        {
            return true;
        }

        // The missing path's record may have been invalidated while the glob ran.
        if (!dependency.Exists)
        {
            return _listings.ValidateMissingPath(dependency.Path) == DirectorySnapshotStatus.Valid;
        }

        // Like every directory a shared glob depends on, a directory it found but didn't list must be one the cache can stamp.
        return _listings.TryReadStamp(dependency.Path, out _);
    }

    /// <summary>
    /// Checks every dependency of a stored result. One mismatch is enough to drop the result; a dependency that can't be
    /// checked right now only prevents its reuse this time.
    /// </summary>
    private DirectorySnapshotStatus Check(ImmutableArray<Dependency> dependencies, SnapshotValidator validateSnapshot, Func<string, bool> directoryExists,
        Func<string, bool, bool>? rememberDirectory)
    {
        DirectorySnapshotStatus result = DirectorySnapshotStatus.Valid;
        foreach (Dependency dependency in dependencies)
        {
            DirectorySnapshotStatus status;
            try
            {
                status = dependency.IsListing ? validateSnapshot(dependency.Path, dependency.Entities, dependency.ListingVersion)
                    : !dependency.Exists ? _listings.ValidateMissingPath(dependency.Path)
                    : directoryExists(dependency.Path) ? DirectorySnapshotStatus.Valid : DirectorySnapshotStatus.Mismatch;

                // A directory found by probing is already remembered. A listed one exists; Store drops the probe a listing
                // covers. When the evaluation has seen the directory otherwise, the result doesn't fit its view.
                if (status == DirectorySnapshotStatus.Valid && rememberDirectory is not null && (dependency.IsListing || !dependency.Exists)
                    && !rememberDirectory(dependency.Path, dependency.IsListing))
                {
                    status = DirectorySnapshotStatus.Unavailable;
                }
            }
            catch (Exception ex) when (FileMatcher.IsIoRelatedExceptionOrAggregate(ex))
            {
                DebugTrace.WriteLine($"Could not validate cached glob dependency '{dependency.Path}': {ex.Message}", category: nameof(GlobResultCache));

                // A listing that is no longer stored is gone; any other dependency only couldn't be checked this time.
                status = dependency.IsListing && _listings.GetSnapshot(dependency.Path, dependency.Entities, dependency.ListingVersion) is null
                    ? DirectorySnapshotStatus.Mismatch : DirectorySnapshotStatus.Unavailable;
            }

            if (status == DirectorySnapshotStatus.Mismatch)
            {
                return status;
            }

            if (status == DirectorySnapshotStatus.Unavailable)
            {
                result = status;
            }
        }

        return result;
    }

    /// <summary>
    /// Collects the dependencies of one glob while it runs. Thread-safe, because a glob lists subdirectories in parallel.
    /// </summary>
    internal sealed class Collector
    {
        // Zero while the result may be shared; otherwise one more than the first rejection reason.
        private int _rejection;

        internal readonly ConcurrentDictionary<(string Path, DependencyKind Kind), Dependency> Dependencies = new();

        /// <summary>
        /// Why the glob's result can't be shared, or <see langword="null"/> while it still may be.
        /// </summary>
        internal DirectoryCacheCounter? Rejection
            => Volatile.Read(ref _rejection) is int rejection and not 0 ? (DirectoryCacheCounter)(rejection - 1) : null;

        /// <summary>
        /// Prevents sharing the glob's result. Only the first reason is reported.
        /// </summary>
        internal void Reject(DirectoryCacheCounter reason) => Interlocked.CompareExchange(ref _rejection, (int)reason + 1, 0);

        /// <summary>
        /// Records a dependency. If the glob saw the same path differently twice, the file system changed while it ran, so its
        /// result isn't shared.
        /// </summary>
        internal void Record(Dependency dependency)
        {
            if (Dependencies.GetOrAdd((dependency.Path, dependency.Kind), dependency) != dependency)
            {
                Reject(DirectoryCacheCounter.GlobNotStoredConflict);
            }
        }

        internal bool HasListing(string path)
            => Dependencies.ContainsKey((path, DependencyKind.Files))
                || Dependencies.ContainsKey((path, DependencyKind.Directories))
                || Dependencies.ContainsKey((path, DependencyKind.FilesAndDirectories));
    }

    /// <summary>
    /// What a glob dependency records about its path.
    /// </summary>
    internal enum DependencyKind
    {
        Files = FileMatcher.FileSystemEntity.Files,
        Directories = FileMatcher.FileSystemEntity.Directories,
        FilesAndDirectories = FileMatcher.FileSystemEntity.FilesAndDirectories,

        /// <summary>Whether the path is an existing directory. Not a <see cref="FileMatcher.FileSystemEntity"/> value.</summary>
        Existence = -1,
    }

    /// <summary>
    /// Something a glob result was computed from: a stored listing, identified by its version rather than its entries so that a
    /// replaced listing can be freed, or whether a directory exists.
    /// </summary>
    internal readonly record struct Dependency(string Path, DependencyKind Kind, long ListingVersion, bool Exists)
    {
        internal static Dependency Listing(string path, FileMatcher.FileSystemEntity entities, long version)
            => new(path, (DependencyKind)entities, version, Exists: true);

        internal static Dependency Existence(string path, bool exists) => new(path, DependencyKind.Existence, ListingVersion: 0, exists);

        internal bool IsListing => Kind != DependencyKind.Existence;

        internal FileMatcher.FileSystemEntity Entities => (FileMatcher.FileSystemEntity)Kind;
    }

    /// <summary>
    /// A stored glob result.
    /// </summary>
    internal sealed class Entry(string[] files, ImmutableArray<Dependency> dependencies)
    {
        /// <summary>
        /// The matched files. Every evaluation that reuses the result gets this array, so it is never changed; FileMatcher returns
        /// copies to its callers.
        /// </summary>
        internal readonly string[] Files = files;
        internal readonly ImmutableArray<Dependency> Dependencies = dependencies;
        internal int LastUsedBuild;

        /// <summary>
        /// About how much memory the entry uses besides its key, so even an empty result counts against the budget.
        /// </summary>
        internal readonly long Size = DirectoryListingCache.EntryOverhead + DirectoryListingCache.SizeOf(files) + SizeOf(dependencies);

        private static long SizeOf(ImmutableArray<Dependency> dependencies)
        {
            long size = 0;
            foreach (Dependency dependency in dependencies)
            {
                size += DirectoryListingCache.SizeOf(dependency.Path);
            }

            return size;
        }
    }
}
