// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using Microsoft.Build.Framework;

namespace Microsoft.Build.Tasks
{
    /// <summary>
    /// Represents a task that can create a tar archive from a directory.
    /// </summary>
    /// <include file="TaskDocumentation.xml" path="doc/TarTaskRuntime/remarks" />
    [MSBuildMultiThreadableTask]
    public sealed class TarDirectory : TarTaskBase
    {
        /// <summary>
        /// The <see cref="SourceDirectory"/> item resolved against the task's working directory.
        /// </summary>
        private DirectoryInfo _sourceDirectory = null!;

        /// <summary>
        /// Gets or sets a <see cref="ITaskItem"/> with the path to the source directory to create a tar archive from. Every
        /// file, directory and link under it is added to the archive, and so is the directory itself when
        /// <see cref="TarTaskBase.EntryNamePrefix"/> is specified.
        /// </summary>
        [Required]
        public ITaskItem SourceDirectory { get; set; } = null!;

        /// <inheritdoc />
        private protected override bool TryResolveSources()
        {
            _sourceDirectory = new DirectoryInfo(TaskEnvironment.GetAbsolutePath(SourceDirectory.ItemSpec));

            if (!_sourceDirectory.Exists)
            {
                Log.LogErrorWithCodeFromResources("TarDirectory.ErrorDirectoryDoesNotExist", _sourceDirectory.FullName);
                return false;
            }

            return true;
        }

        /// <inheritdoc />
        private protected override void LogCreatingArchive(int entryCount)
            => Log.LogMessageFromResources(MessageImportance.High, "TarDirectory.Comment", _sourceDirectory.FullName, DestinationFileInfo.FullName);

        /// <inheritdoc />
        private protected override void LogFailIfNotIncremental()
            => Log.LogErrorWithCodeFromResources("TarDirectory.ErrorFailIfNotIncremental", _sourceDirectory.FullName, DestinationFileInfo.FullName);

        /// <inheritdoc />
        private protected override void LogFailure(string message, string lockedFileMessage)
            => Log.LogErrorWithCodeFromResources("TarDirectory.ErrorFailed", _sourceDirectory.FullName, DestinationFileInfo.FullName, message, lockedFileMessage);

        /// <summary>
        /// Collects every filesystem entry under <see cref="SourceDirectory"/> paired with the name it should be
        /// given inside the archive, sorted by entry name using an ordinal comparison so that the archive is written
        /// in a deterministic, reproducible order regardless of how the underlying filesystem enumerates directory
        /// contents. This mirrors the entry naming of <see cref="TarFile.CreateFromDirectory(string, Stream, bool, TarEntryFormat)"/>
        /// (relative, forward-slash separated, directories suffixed with '/', base directory excluded). With
        /// <see cref="TarTaskBase.EntryNamePrefix"/>, the base directory is included as an entry with an empty name, like
        /// <c>includeBaseDirectory</c>, and the prefix is added to every name when the archive is written.
        /// </summary>
        private protected override List<ArchiveEntry> CollectEntries(TarEntryFormat format, TarOwnership? ownership)
        {
            string basePath = FileUtilities.EnsureTrailingSlash(_sourceDirectory.FullName);

            List<ArchiveEntry> entries = [];

            // With a prefix, also add the source directory itself as the directory entry named by the prefix, like tar adds the
            // directory that it archives ("./" for tar -C directory .). If the source directory is a link, record its target,
            // resolved like a followed link so that a relative target reached through another link refers to the same directory
            // as the entries under it.
            if (ResolvedEntryNamePrefix.Length > 0)
            {
                FileSystemInfo sourceDirectory = _sourceDirectory;
                if (_sourceDirectory.LinkTarget is null || TryResolveFollowedLink(_sourceDirectory, out sourceDirectory))
                {
                    entries.Add(new ArchiveEntry(sourceDirectory, EntryName: string.Empty, _sourceDirectory.FullName, ownership, Mode: null));
                }
            }

            // When links are followed, track the locations of the directories being enumerated, with links resolved, so that a
            // link back to one of them (which would never end) is detected.
            List<string>? enumeratedLocations = null;
            if (FollowSymbolicLinks)
            {
                enumeratedLocations = [GetResolvedDirectoryPath(_sourceDirectory)];
            }

            CollectEntries(_sourceDirectory, basePath, ownership, enumeratedLocations, entries);

            // Order determinism: sort by the in-archive entry name using an ordinal comparison. Because a
            // directory's entry name ends in '/', it is always a prefix of the names of everything it contains,
            // so directories sort ahead of their own contents, preserving the parent-before-children ordering
            // that tar expects for restoring directory timestamps.
            entries.Sort(static (left, right) => string.CompareOrdinal(left.EntryName, right.EntryName));

            return entries;
        }

        /// <summary>
        /// Recursively collects the filesystem entries under <paramref name="directory"/> into <paramref name="entries"/>.
        /// Unless <see cref="TarTaskBase.FollowSymbolicLinks"/> is set, directory symlinks and junctions are recorded as entries
        /// but are not recursed into, matching the behavior of <see cref="TarFile.CreateFromDirectory(string, Stream, bool, TarEntryFormat)"/>
        /// and avoiding reparse-point cycles.
        /// </summary>
        /// <param name="directory">The directory to enumerate, as reached from the source directory.</param>
        /// <param name="basePath">The source directory, with a trailing separator.</param>
        /// <param name="ownership">The ownership to record for every entry, or <see langword="null"/> to record the owners of the sources.</param>
        /// <param name="enumeratedLocations">
        /// When links are followed, the locations of <paramref name="directory"/> and the directories that contain it, with links
        /// resolved; otherwise <see langword="null"/>.
        /// </param>
        /// <param name="entries">The list to add the entries to.</param>
        private void CollectEntries(DirectoryInfo directory, string basePath, TarOwnership? ownership, List<string>? enumeratedLocations, List<ArchiveEntry> entries)
        {
            foreach (FileSystemInfo info in directory.EnumerateFileSystemInfos())
            {
                // On Windows the directory separator is '\\', which tar entry names never use, so translate it
                // to '/'. On Unix the separator is already '/' and '\\' is a legal filename character, so leave
                // it untouched — replacing it there would corrupt entry names that legitimately contain a backslash.
                string relativePath = info.FullName.Substring(basePath.Length);
                if (Path.DirectorySeparatorChar != '/')
                {
                    relativePath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
                }

                FileSystemInfo source = info;
                if (enumeratedLocations is not null && info.LinkTarget is not null && !TryResolveFollowedLink(info, out source))
                {
                    continue;
                }

                bool isRealDirectory = source is DirectoryInfo && source.LinkTarget is null;

                string? location = null;
                if (isRealDirectory && enumeratedLocations is not null)
                {
                    if (ReferenceEquals(source, info))
                    {
                        location = Path.Join(enumeratedLocations[^1], info.Name);
                    }
                    else
                    {
                        // Following a link into a directory that contains a directory that is being enumerated would never end.
                        string target = source.FullName;
                        if (enumeratedLocations.Exists(enumerated => IsSameOrNestedPath(target, enumerated)))
                        {
                            LogCannotAddEntry(info.FullName, "TarDirectory.ReasonSymbolicLinkLoop", info.LinkTarget);
                            continue;
                        }

                        location = target;
                    }
                }

                entries.Add(new ArchiveEntry(source, isRealDirectory ? relativePath + "/" : relativePath, info.FullName, ownership, Mode: null));

                if (isRealDirectory)
                {
                    // Enumerate through the path the directory was reached at, so that entry names stay relative to the
                    // source directory when the directory was reached through a followed link.
                    enumeratedLocations?.Add(location!);
                    CollectEntries(ReferenceEquals(source, info) ? (DirectoryInfo)info : new DirectoryInfo(info.FullName), basePath, ownership, enumeratedLocations, entries);
                    enumeratedLocations?.RemoveAt(enumeratedLocations.Count - 1);
                }
            }
        }

        /// <summary>
        /// Determines whether <paramref name="path"/> is <paramref name="directory"/> or is nested inside it.
        /// </summary>
        private static bool IsSameOrNestedPath(string directory, string path)
        {
            // Trim all separators, so that a root directory such as "/" or "C:\" contains every path on it.
            ReadOnlySpan<char> directorySpan = directory.AsSpan().TrimEnd(Path.DirectorySeparatorChar);
            ReadOnlySpan<char> pathSpan = path.AsSpan().TrimEnd(Path.DirectorySeparatorChar);

            return pathSpan.Length >= directorySpan.Length
                && (pathSpan.Length == directorySpan.Length || pathSpan[directorySpan.Length] == Path.DirectorySeparatorChar)
                && AreSameEntryPaths(directorySpan, pathSpan.Slice(0, directorySpan.Length));
        }

        /// <summary>
        /// Identifies the compression to apply to the tar archive stream.
        /// </summary>
        public enum TarCompression
        {
            None,
            GZip,
            ZStandard,
        }
    }
}
