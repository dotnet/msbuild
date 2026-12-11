// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared.Globbing;
using Microsoft.Build.Utilities;

namespace Microsoft.Build.Shared;

internal partial class FileMatcher
{
    /// <summary>
    /// Expands sibling specifications with separate results while sharing overlapping directory traversals.
    /// Instances belong to one item operation, not to the evaluation context.
    /// </summary>
    internal sealed partial class GlobExpander(
        FileMatcher fileMatcher,
        string? projectDirectory,
        IReadOnlyList<string> specifications,
        List<string>? excludes)
    {
        private Dictionary<string, Entry>? _entries;
        private HashSet<string>? _completedSpecifications;

        internal void NotifyCompleted(string specification)
        {
            if (_entries is null)
            {
                (_completedSpecifications ??= new HashSet<string>(StringComparer.Ordinal)).Add(specification);
            }
            else if (_entries.TryGetValue(specification, out Entry? entry))
            {
                entry.Matcher = null;
                entry.Files = null;
            }
        }

        internal (string[] FileList, SearchAction Action, string ExcludeFileSpec, string? GlobFailure) GetFiles(
            string specification,
            DriverSelection selection)
        {
            Initialize();

            if (_entries!.TryGetValue(specification, out Entry? entry))
            {
                if (entry.Files is null && entry.Matcher is not null)
                {
                    ExpandGroup(entry);
                }

                if (entry.Files is not null)
                {
                    return (entry.Files, SearchAction.RunSearch, string.Empty, null);
                }
            }

            return fileMatcher.GetFilesForImplementation(projectDirectory, specification, excludes, selection);
        }

        private void Initialize()
        {
            if (_entries is not null)
            {
                return;
            }

            _entries = new Dictionary<string, Entry>(specifications.Count, StringComparer.Ordinal);
            for (int index = 0; index < specifications.Count; index++)
            {
                string specification = specifications[index];
                if (_completedSpecifications?.Contains(specification) == true || _entries.ContainsKey(specification))
                {
                    continue;
                }

                Entry entry = new();
                _entries.Add(specification, entry);

                // Cached callbacks have their own filename semantics. Other backends keep their existing driver.
                if (!HasWildcards(specification)
                    || !fileMatcher._usesFileSystemEntryCache
                    || string.IsNullOrEmpty(projectDirectory))
                {
                    continue;
                }

                DriverSelection selection = fileMatcher.SelectDriver(projectDirectory, specification, excludes);
                if (selection.Driver == FileMatcherDriver.Legacy
                    && selection.FallbackReason != FileMatcherFallbackReason.CacheBackedWithoutApplicableExcludes)
                {
                    continue;
                }

                fileMatcher.GetFilesOptimizedImplementation(
                    projectDirectory,
                    specification,
                    excludes,
                    FileMatcherDriver.OptimizedCallback,
                    (state, stripProjectDirectory, matcher, wildcardExcludes, literalExcludes) =>
                    {
                        // Legacy whole-path and dot-anchored searches use different traversal rules as well as matching.
                        if (selection.Driver == FileMatcherDriver.Legacy
                            && (state.SearchData.Filespec is null || state.SearchData.DirectoryPattern == "."))
                        {
                            return;
                        }

                        entry.State = state;
                        entry.StripProjectDirectory = stripProjectDirectory;
                        entry.Matcher = matcher;
                        entry.Excludes = wildcardExcludes;
                        entry.LiteralExcludes = literalExcludes;
                    });
            }

            _completedSpecifications = null;
            AssignTraversalGroups();
        }

        /// <summary>
        /// Groups prepared entries once, so expanding each fragment does not rescan every sibling.
        /// </summary>
        private void AssignTraversalGroups()
        {
            List<Entry> prepared = [];
            foreach (Entry entry in _entries!.Values)
            {
                if (entry.Matcher is not null)
                {
                    prepared.Add(entry);
                }
            }

            // Parents sort immediately before their descendants, so each traversal group is contiguous.
            prepared.Sort(static (x, y) => CompareTraversalOrder(x.State.BaseDirectory, y.State.BaseDirectory));

            List<Entry>? group = null;
            List<Entry>? relativeGroup = null;
            foreach (Entry entry in prepared)
            {
                string baseDirectory = entry.State.BaseDirectory;
                if (group is not null && CanShareTraversal(group[0].State.BaseDirectory, baseDirectory))
                {
                    group.Add(entry);
                }
                else if (relativeGroup is not null && CanShareTraversal(relativeGroup[0].State.BaseDirectory, baseDirectory))
                {
                    relativeGroup.Add(entry);
                }
                else
                {
                    CompleteTraversalGroup(relativeGroup);
                    if (group is not null && ContainsRoot(group[0].State.BaseDirectory, baseDirectory))
                    {
                        // Roots reached through relative segments get their own group inside the current one.
                        relativeGroup = [entry];
                    }
                    else
                    {
                        CompleteTraversalGroup(group);
                        relativeGroup = null;
                        group = [entry];
                    }
                }
            }

            CompleteTraversalGroup(relativeGroup);
            CompleteTraversalGroup(group);
        }

        private static void CompleteTraversalGroup(List<Entry>? group)
        {
            if (group is null)
            {
                return;
            }

            if (group.Count < 2)
            {
                group[0].Matcher = null;
                return;
            }

            foreach (Entry entry in group)
            {
                entry.Group = group;
            }
        }

        private static int CompareTraversalOrder(string x, string y)
        {
            bool ignoreCase = FileUtilities.PathComparison == StringComparison.OrdinalIgnoreCase;
            int length = Math.Min(x.Length, y.Length);
            for (int index = 0; index < length; index++)
            {
                char xChar = GetTraversalOrderChar(x[index], ignoreCase);
                char yChar = GetTraversalOrderChar(y[index], ignoreCase);
                if (xChar != yChar)
                {
                    return xChar.CompareTo(yChar);
                }
            }

            return x.Length.CompareTo(y.Length);
        }

        private static char GetTraversalOrderChar(char value, bool ignoreCase) =>
            IsDirectorySeparator(value) ? '\0' : ignoreCase ? char.ToUpperInvariant(value) : value;

        private void ExpandGroup(Entry requested)
        {
            // Completed siblings may have split the group, so take the remaining subgroup that contains the request.
            List<Entry> group = [];
            string? root = null;
            bool containsRequested = false;
            foreach (Entry entry in requested.Group!)
            {
                if (entry.Files is not null || entry.Matcher is null)
                {
                    continue;
                }

                if (root is null || !CanShareTraversal(root, entry.State.BaseDirectory))
                {
                    if (containsRequested)
                    {
                        break;
                    }

                    group.Clear();
                    root = entry.State.BaseDirectory;
                }

                group.Add(entry);
                containsRequested |= entry == requested;
            }

            if (group.Count < 2)
            {
                requested.Matcher = null;
                return;
            }

            Search[] searches = CreateSearches(group);
            try
            {
                EnumerateGroup(root!, searches);
            }
            catch (Exception exception) when (IsIoRelatedExceptionOrAggregate(exception))
            {
                // Retry individually so a failure in one subtree does not change another glob's results or diagnostics.
                foreach (Entry entry in group)
                {
                    entry.Matcher = null;
                }

                return;
            }

            for (int index = 0; index < group.Count; index++)
            {
                if (searches[index].RootReached
                    && !HasAmbiguousSortOrder(searches[index].Files))
                {
                    group[index].Files = [.. searches[index].Files];
                }
                else
                {
                    // Keep the original walk for unreached roots or case-insensitive sort ties.
                    group[index].Matcher = null;
                }
            }
        }

        private Search[] CreateSearches(List<Entry> group)
        {
            Search[] searches = new Search[group.Count];
            for (int index = 0; index < searches.Length; index++)
            {
                searches[index] = new Search(group[index], projectDirectory!, index);
            }

            return searches;
        }

        private static bool HasAmbiguousSortOrder(List<string> files) =>
            files.Count > 1 && new HashSet<string>(files, StringComparer.OrdinalIgnoreCase).Count != files.Count;

        private void EnumerateGroup(string root, Search[] searches)
        {
            Search[]? rootSearches = GetActiveSearches(root, searches);
            if (rootSearches is null)
            {
                return;
            }

            int maxDegree = Math.Max(1, NativeMethods.GetLogicalCoreCount() / 2);
            List<(string Directory, Search[] Searches)> pending = [(root, rootSearches)];
            int first = 0;

            // Look past common parent directories without serially preparing an unbounded tree.
            while (first < pending.Count && first < maxDegree && pending.Count - first < maxDegree)
            {
                (string directory, Search[] directorySearches) = pending[first++];
                EnumerateDirectory(directory, directorySearches, pending);
            }

            int degree = Math.Min(pending.Count - first, maxDegree);
            if (degree < 2)
            {
                for (int index = first; index < pending.Count; index++)
                {
                    EnumerateDirectory(pending[index].Directory, pending[index].Searches);
                }

                return;
            }

            Search[]?[] partitions = new Search[]?[degree];
            Parallel.For(0, degree, partition =>
            {
                Search[] localSearches = CreateSearchesForPartition(searches);
                for (int index = first + partition; index < pending.Count; index += degree)
                {
                    EnumerateDirectory(pending[index].Directory, MapToPartition(pending[index].Searches, localSearches));
                }

                partitions[partition] = localSearches;
            });

            foreach (Search[]? partition in partitions)
            {
                if (partition is not null)
                {
                    for (int index = 0; index < searches.Length; index++)
                    {
                        searches[index].Files.AddRange(partition[index].Files);
                        searches[index].RootReached |= partition[index].RootReached;
                    }
                }
            }
        }

        private void EnumerateDirectory(
            string directory,
            Search[] searches,
            List<(string Directory, Search[] Searches)>? pending = null)
        {
            if (ShouldSkipRecursiveDirectory(directory))
            {
                return;
            }

            using BufferScope<int> fileSearches = new(stackalloc int[8], searches.Length);
            using BufferScope<int> descendantSearches = new(stackalloc int[8], searches.Length);
            int fileSearchCount = 0;
            int descendantSearchCount = 0;

            // Searches whose roots are still below this directory, keyed by the child directory leading to them.
            Dictionary<string, List<Search>>? searchesByNextDirectory = null;
            for (int index = 0; index < searches.Length; index++)
            {
                Search search = searches[index];
                if (search.BeginDirectory(directory, out bool canMatchDescendants, out string? nextRootDirectory))
                {
                    fileSearches[fileSearchCount++] = index;
                }

                if (nextRootDirectory is not null)
                {
                    searchesByNextDirectory ??= new Dictionary<string, List<Search>>(FileUtilities.PathComparer);
                    if (!searchesByNextDirectory.TryGetValue(nextRootDirectory, out List<Search>? next))
                    {
                        next = [];
                        searchesByNextDirectory.Add(nextRootDirectory, next);
                    }

                    next.Add(search);
                }
                else if (canMatchDescendants)
                {
                    descendantSearches[descendantSearchCount++] = index;
                }
            }

            if (fileSearchCount > 0)
            {
                IReadOnlyList<string> files = fileMatcher._getFileSystemEntries(
                    FileSystemEntity.Files, directory, null, projectDirectory, false);
                foreach (string file in files)
                {
                    // A file can belong to several fragments, each with its own output path and provenance.
                    for (int index = 0; index < fileSearchCount; index++)
                    {
                        searches[fileSearches[index]].AddFile(file);
                    }
                }
            }

            if (descendantSearchCount == 0 && searchesByNextDirectory is null)
            {
                return;
            }

            using BufferScope<int> activeSearches = new(stackalloc int[8], descendantSearchCount);
            IReadOnlyList<string> subdirectories = fileMatcher._getFileSystemEntries(
                FileSystemEntity.Directories, directory, null, null, false);
            foreach (string subdirectory in subdirectories)
            {
                // Only searches rooted at or above this directory can match below it, so each child checks just those.
                int activeCount = 0;
                for (int index = 0; index < descendantSearchCount; index++)
                {
                    int searchIndex = descendantSearches[index];
                    if (searches[searchIndex].MatchesDirectory(subdirectory) != DirectoryMatchType.NoDescendantFilesMatch)
                    {
                        activeSearches[activeCount++] = searchIndex;
                    }
                }

                List<Search>? next = null;
                searchesByNextDirectory?.TryGetValue(Path.GetFileName(subdirectory), out next);
                int count = activeCount + (next?.Count ?? 0);
                if (count == 0)
                {
                    continue;
                }

                Search[] subdirectorySearches;
                if (count == searches.Length)
                {
                    subdirectorySearches = searches;
                }
                else
                {
                    subdirectorySearches = new Search[count];
                    for (int index = 0; index < activeCount; index++)
                    {
                        subdirectorySearches[index] = searches[activeSearches[index]];
                    }

                    next?.CopyTo(subdirectorySearches, activeCount);
                }

                if (pending is not null)
                {
                    pending.Add((subdirectory, subdirectorySearches));
                }
                else
                {
                    EnumerateDirectory(subdirectory, subdirectorySearches);
                }
            }
        }

        private static Search[]? GetActiveSearches(string directory, Search[] searches)
        {
            List<Search>? active = null;
            for (int index = 0; index < searches.Length; index++)
            {
                if (searches[index].MatchesDirectory(directory) != DirectoryMatchType.NoDescendantFilesMatch)
                {
                    (active ??= new List<Search>(searches.Length)).Add(searches[index]);
                }
            }

            return active is null ? null : active.Count == searches.Length ? searches : [.. active];
        }

        private static Search[] CreateSearchesForPartition(Search[] searches)
        {
            Search[] partition = new Search[searches.Length];
            for (int index = 0; index < partition.Length; index++)
            {
                partition[index] = new Search(searches[index].Entry, searches[index].ProjectDirectory, index);
            }

            return partition;
        }

        private static Search[] MapToPartition(Search[] searches, Search[] localSearches)
        {
            // Each search appears at most once, so a full-length set is every search.
            if (searches.Length == localSearches.Length)
            {
                return localSearches;
            }

            Search[] mapped = new Search[searches.Length];
            for (int index = 0; index < mapped.Length; index++)
            {
                mapped[index] = localSearches[searches[index].Index];
            }

            return mapped;
        }

        private static bool ContainsRoot(string parent, string child) =>
            string.Equals(parent, child, FileUtilities.PathComparison)
            || IsSubdirectoryOf(child, parent, FileUtilities.PathComparison);

        /// <summary>
        /// Returns the name of the child of <paramref name="directory"/> on the way to a root strictly below it.
        /// </summary>
        private static string? GetNextRootDirectoryName(string directory, string baseDirectory)
        {
            if (baseDirectory.Length <= directory.Length
                || !IsSubdirectoryOf(baseDirectory, directory, FileUtilities.PathComparison))
            {
                return null;
            }

            int start = directory.Length;
            while (start < baseDirectory.Length && IsDirectorySeparator(baseDirectory[start]))
            {
                start++;
            }

            int end = start;
            while (end < baseDirectory.Length && !IsDirectorySeparator(baseDirectory[end]))
            {
                end++;
            }

            return end > start ? baseDirectory.Substring(start, end - start) : null;
        }

        private static bool CanShareTraversal(string parent, string child) =>
            ContainsRoot(parent, child)
            // Relative segments in the suffix cannot be reached by enumerating child directories.
            && (parent.Length == child.Length
                || !FileUtilities.ContainsRelativePathSegments(child.Substring(parent.Length)));

        private static bool TryGetRelativeIncludeDirectory(
            string baseDirectory,
            ReadOnlySpan<char> directory,
            out ReadOnlySpan<char> relativeDirectory)
        {
            ReadOnlySpan<char> baseSpan = baseDirectory.AsSpan();
            while (baseSpan.Length > 1 && FileUtilities.IsSlash(baseSpan[^1]))
            {
                baseSpan = baseSpan[..^1];
            }

            if (directory.Equals(baseSpan, StringComparison.Ordinal))
            {
                relativeDirectory = default;
                return true;
            }

            if (baseSpan.IsEmpty
                || !directory.StartsWith(baseSpan, StringComparison.Ordinal)
                || directory.Length <= baseSpan.Length
                || (!FileUtilities.IsSlash(baseSpan[^1]) && !FileUtilities.IsSlash(directory[baseSpan.Length])))
            {
                relativeDirectory = default;
                return false;
            }

            int relativeStart = baseSpan.Length;
            while (relativeStart < directory.Length && FileUtilities.IsSlash(directory[relativeStart]))
            {
                relativeStart++;
            }

            relativeDirectory = directory[relativeStart..];
            return true;
        }

        private sealed class Entry
        {
            internal string[]? Files;
            internal RecursionState State;
            internal bool StripProjectDirectory;
            internal MSBuildPathMatcher? Matcher;
            internal List<OptimizedFileSearch>? Excludes;
            internal HashSet<string>? LiteralExcludes;
            internal List<Entry>? Group;
        }

        private sealed class Search(Entry entry, string projectDirectory, int index)
        {
            private readonly bool[] _activeExcludes = new bool[entry.Excludes?.Count ?? 0];
            private readonly MSBuildPathMatcher _matcher = entry.Matcher!;
            private readonly bool _projectDirectoryEndsInSeparator = IsDirectorySeparator(projectDirectory[projectDirectory.Length - 1]);
            private readonly string? _filePattern = entry.State.SearchData.Filespec is { } pattern && !IsAllFilesWildcard(pattern)
                ? pattern
                : null;
            private string? _outputDirectory;
            private int _relativeDirectoryStart;
            private string _directory = string.Empty;

            internal Entry Entry { get; } = entry;
            internal string ProjectDirectory { get; } = projectDirectory;
            internal int Index { get; } = index;
            internal List<string> Files { get; } = [];
            internal bool RootReached;

            internal bool BeginDirectory(string directory, out bool canMatchDescendants, out string? nextRootDirectory)
            {
                _directory = directory;
                nextRootDirectory = null;
                if (!TryGetRelativeIncludeDirectory(Entry.State.BaseDirectory, directory, out ReadOnlySpan<char> relativeDirectory))
                {
                    nextRootDirectory = GetNextRootDirectoryName(directory, Entry.State.BaseDirectory);
                    canMatchDescendants = nextRootDirectory is not null;
                    return false;
                }

                RootReached |= relativeDirectory.IsEmpty;
                canMatchDescendants = _matcher.CanMatchDescendants(relativeDirectory);
                if (!_matcher.MatchesFilesInDirectory(relativeDirectory))
                {
                    return false;
                }

                _outputDirectory = null;
                _relativeDirectoryStart = directory.Length - relativeDirectory.Length;
                for (int index = 0; index < _activeExcludes.Length; index++)
                {
                    OptimizedFileSearch exclude = Entry.Excludes![index];
                    _activeExcludes[index] = TryGetRelativeDirectory(
                        exclude.BaseDirectory, directory, out ReadOnlySpan<char> excludeDirectory)
                        && exclude.Matcher.MatchesFilesInDirectory(excludeDirectory);
                }

                return true;
            }

            internal void AddFile(string file)
            {
                if ((_filePattern is not null && !IsFileNameMatch(file, _filePattern))
                    || !_matcher.MatchesFileName(file))
                {
                    return;
                }

                for (int index = 0; index < _activeExcludes.Length; index++)
                {
                    if (_activeExcludes[index] && Entry.Excludes![index].Matcher.MatchesFileName(file))
                    {
                        return;
                    }
                }

                _outputDirectory ??= _relativeDirectoryStart == _directory.Length
                    ? Entry.State.BaseDirectory
                    : Path.Combine(Entry.State.BaseDirectory, _directory.Substring(_relativeDirectoryStart));
                string output = string.Equals(_directory, _outputDirectory, StringComparison.Ordinal)
                    ? file
                    : Path.Combine(_outputDirectory, Path.GetFileName(file));
                if (Entry.StripProjectDirectory)
                {
                    output = RemoveProjectDirectory(output, ProjectDirectory, _projectDirectoryEndsInSeparator);
                }

                if (Entry.LiteralExcludes?.Contains(output) != true)
                {
                    Files.Add(output);
                }
            }

            internal DirectoryMatchType MatchesDirectory(string directory)
            {
                if (!TryGetRelativeIncludeDirectory(Entry.State.BaseDirectory, directory, out ReadOnlySpan<char> relativeDirectory))
                {
                    return ContainsRoot(directory, Entry.State.BaseDirectory)
                        ? DirectoryMatchType.MayContainMatchingFiles
                        : DirectoryMatchType.NoDescendantFilesMatch;
                }

                DirectoryMatchType result = _matcher.MatchesDirectory(ReadOnlySpan<char>.Empty, relativeDirectory);
                if (result == DirectoryMatchType.NoDescendantFilesMatch)
                {
                    return result;
                }

                if (Entry.Excludes is not null)
                {
                    foreach (OptimizedFileSearch exclude in Entry.Excludes)
                    {
                        if (TryGetRelativeDirectory(exclude.BaseDirectory, directory, out ReadOnlySpan<char> excludeDirectory))
                        {
                            result = DirectoryMatchTypeOperations.And(
                                result,
                                DirectoryMatchTypeOperations.Not(exclude.Matcher.MatchesDirectory(ReadOnlySpan<char>.Empty, excludeDirectory)));
                        }
                    }
                }

                return result;
            }
        }
    }
}
