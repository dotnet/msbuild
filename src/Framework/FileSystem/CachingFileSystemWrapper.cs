// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using Microsoft.Build.Framework;


namespace Microsoft.Build.Shared.FileSystem
{
    internal sealed class CachingFileSystemWrapper : IFileSystem, IDirectFileSystemEnumeration
    {
        private readonly IFileSystem _fileSystem;
        private readonly ConcurrentDictionary<string, bool> _directoryExistenceCache = new();
        private readonly ConcurrentDictionary<string, bool> _fileExistenceCache = new();
        private readonly ConcurrentDictionary<string, bool> _fileOrDirectoryExistenceCache = new();
        private readonly ConcurrentDictionary<string, DateTime> _lastWriteTimeCache = new();

        // Bound once, so that a lookup doesn't allocate a closure.
        private readonly Func<string, bool> _readDirectoryExists;
        private readonly Func<string, bool> _readFileExists;
        private readonly Func<string, bool> _readFileOrDirectoryExists;
        private readonly Func<string, DateTime> _readLastWriteTime;

        // The evaluation's view of the shared directory cache, which proves paths missing across evaluations; null without one.
        private readonly DirectoryListingCache? _directoryListingCache;
        private ConcurrentDictionary<(string Directory, string File), string>? _upwardSearchCache;

        public CachingFileSystemWrapper(IFileSystem fileSystem) : this(fileSystem, null)
        {
        }

        internal CachingFileSystemWrapper(IFileSystem fileSystem, DirectoryListingCache? directoryListingCache)
        {
            _fileSystem = fileSystem;
            ServesBuildEvaluation = directoryListingCache is not null && ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15);

            // Directory stamps vouch only for the real file system's answers.
            _directoryListingCache = ServesBuildEvaluation && FileSystems.SupportsDirectoryCache(fileSystem)
                ? directoryListingCache?.ForEvaluation() : null;
            Func<string, bool> directoryExists = fileSystem.DirectoryExists;
            Func<string, bool> fileExists = fileSystem.FileExists;
            Func<string, bool> fileOrDirectoryExists = fileSystem.FileOrDirectoryExists;
            _readDirectoryExists = path => ReadExists(path, directoryExists);
            _readFileExists = path => ReadExists(path, fileExists);
            _readFileOrDirectoryExists = path => ReadExists(path, fileOrDirectoryExists);
            _readLastWriteTime = fileSystem.GetLastWriteTimeUtc;
        }

        public bool SupportsDirectEnumeration =>
            _fileSystem is IDirectFileSystemEnumeration { SupportsDirectEnumeration: true };

        /// <summary>
        /// Whether this file system belongs to a build evaluation, which was given the shared directory cache. Only then do
        /// property functions reuse its existence answers: other hosts keep a project's file system after evaluation, for
        /// <c>Project.ExpandString</c>, where answers must stay live.
        /// </summary>
        internal bool ServesBuildEvaluation { get; }

        internal IFileSystem UnderlyingFileSystem => _fileSystem;

        public bool FileOrDirectoryExists(string path)
        {
            // A positive result from either specific cache implies existence, so we can avoid a redundant filesystem stat.
            if ((_fileExistenceCache.TryGetValue(path, out bool fileExists) && fileExists) ||
                (_directoryExistenceCache.TryGetValue(path, out bool directoryExists) && directoryExists))
            {
                return true;
            }

            return _fileOrDirectoryExistenceCache.GetOrAdd(path, _readFileOrDirectoryExists);
        }

        public FileAttributes GetAttributes(string path)
        {
            return _fileSystem.GetAttributes(path);
        }

        public DateTime GetLastWriteTimeUtc(string path)
        {
            return _lastWriteTimeCache.GetOrAdd(path, _readLastWriteTime);
        }

        public bool DirectoryExists(string path)
        {
            return _directoryExistenceCache.GetOrAdd(path, _readDirectoryExists);
        }

        public bool FileExists(string path)
        {
            return _fileExistenceCache.GetOrAdd(path, _readFileExists);
        }

        /// <summary>
        /// Remembers whether a directory exists as a reused glob result shows it, so the rest of the evaluation sees it as it
        /// would have had it expanded the glob itself.
        /// </summary>
        /// <returns>Whether this file system's answer is <paramref name="exists"/>: it may already have found otherwise.</returns>
        internal bool RememberDirectoryExists(string path, bool exists) => _directoryExistenceCache.GetOrAdd(path, exists) == exists;

        /// <summary>
        /// Forgets whether a directory exists, after a reused glob result that depended on it turned out stale, so that the next
        /// question reads the disk.
        /// </summary>
        internal void ForgetDirectoryExists(string path)
        {
            _directoryExistenceCache.TryRemove(path, out _);
            _fileOrDirectoryExistenceCache.TryRemove(path, out _);
        }

        /// <summary>
        /// Answers an existence probe. A path proven missing by an unchanged stamp of its nearest existing ancestor needs no
        /// probe, and a path found missing is recorded for later evaluations, if a stamp can prove it.
        /// </summary>
        private bool ReadExists(string path, Func<string, bool> probe)
        {
            DirectorySnapshotStatus? recorded = _directoryListingCache?.ProbeMissingPath(path);
            if (recorded == DirectorySnapshotStatus.Valid)
            {
                // A sample of hits, or all of them in verify mode, is checked against the disk; see DirectoryCacheRecheck.
                if (!_directoryListingCache!.ShouldRecheckHit())
                {
                    return false;
                }

                bool existsNow = probe(path);
                _directoryListingCache.RecheckMissingPath(path, existsNow);
                return existsNow;
            }

            bool exists = probe(path);

            // A record whose stamp couldn't be read this evaluation couldn't be replaced either.
            if (!exists && recorded != DirectorySnapshotStatus.Unavailable)
            {
                _directoryListingCache?.TryRecordProbedMissingPath(path, _fileSystem);
            }

            return exists;
        }

        /// <summary>
        /// Gets the result of an earlier <see cref="FileUtilities.GetDirectoryNameOfFileAbove(string, string, IFileSystem)"/> with
        /// the same arguments. The result follows from this wrapper's cached existence answers, so it is cached for as long.
        /// </summary>
        internal bool TryGetUpwardSearch(string directory, string file, [NotNullWhen(true)] out string? result)
        {
            result = null;
            return _upwardSearchCache is { } searches && searches.TryGetValue((directory, file), out result);
        }

        /// <summary>
        /// Remembers the result of an upward search; see <see cref="TryGetUpwardSearch"/>.
        /// </summary>
        /// <returns>The remembered result, which is the first one if another thread got there first.</returns>
        internal string CacheUpwardSearch(string directory, string file, string result)
            => LazyInitializer.EnsureInitialized(ref _upwardSearchCache)!.GetOrAdd((directory, file), result);

        public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        {
            return _fileSystem.EnumerateDirectories(path, searchPattern, searchOption);
        }

        public TextReader ReadFile(string path)
        {
            return _fileSystem.ReadFile(path);
        }

        public Stream GetFileStream(string path, FileMode mode, FileAccess access, FileShare share)
        {
            return _fileSystem.GetFileStream(path, mode, access, share);
        }

        public string ReadFileAllText(string path)
        {
            return _fileSystem.ReadFileAllText(path);
        }

        public byte[] ReadFileAllBytes(string path)
        {
            return _fileSystem.ReadFileAllBytes(path);
        }

        public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        {
            return _fileSystem.EnumerateFiles(path, searchPattern, searchOption);
        }

        public IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        {
            return _fileSystem.EnumerateFileSystemEntries(path, searchPattern, searchOption);
        }
    }
}
