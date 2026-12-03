// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Build.Shared.Globbing;
using Microsoft.Build.Utilities;

namespace Microsoft.Build.Tasks
{
    /// <summary>
    /// Represents a task that can extract a tar archive, optionally compressed with GZip or ZStandard.
    /// </summary>
    /// <remarks>
    /// This task uses the <see cref="System.Formats.Tar"/> APIs which are only available when MSBuild
    /// runs on .NET (not .NET Framework). It is therefore registered to run only on the .NET runtime and
    /// is unavailable in Visual Studio / MSBuild.exe.
    /// </remarks>
    [MSBuildMultiThreadableTask]
    public sealed class Untar : TaskExtension, ICancelableTask, IIncrementalTask, IMultiThreadableTask
    {
        /// <summary>
        /// Stores a <see cref="CancellationTokenSource"/> used for cancellation.
        /// </summary>
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

        /// <summary>
        /// Stores the include patterns after parsing.
        /// </summary>
        private string[] _includePatterns = [];

        /// <summary>
        /// Stores the exclude patterns after parsing.
        /// </summary>
        private string[] _excludePatterns = [];

        /// <summary>
        /// Indicates whether the <see cref="ChangeWaves.Wave18_15"/> behavior is enabled: symbolic and hard link entries are
        /// extracted, and a leading "./" is ignored when matching entry names against <see cref="Include"/> and <see cref="Exclude"/>.
        /// </summary>
        private bool _wave18_15Enabled;

        /// <summary>
        /// The maximum number of symbolic links followed while resolving a single path, matching the common Unix limit.
        /// Exceeding it indicates a link cycle.
        /// </summary>
        private const int MaxSymbolicLinkHops = 40;

        /// <summary>
        /// The symbolic links that this task has extracted so far, across all <see cref="SourceFiles"/>. A link extracted
        /// from a later archive can change where an earlier link resolves, so all of them are validated again whenever new
        /// links are extracted.
        /// </summary>
        private readonly List<(string EntryName, string LinkName, FileInfo DestinationPath)> _extractedSymbolicLinks = [];

        /// <summary>
        /// Gets or sets a <see cref="ITaskItem"/> with a destination folder path to untar the files to.
        /// </summary>
        /// <remarks>
        /// The path parameters are exposed as <see cref="ITaskItem"/> rather than <see cref="DirectoryInfo"/>/
        /// <see cref="FileInfo"/> so that .NET Framework MSBuild can reflect over this task's parameters when
        /// dispatching it to the .NET task host. That inspection resolves parameter types through a
        /// <c>MetadataLoadContext</c> in which the only available core assembly is .NET Framework's, whose
        /// <c>System.Runtime</c> facade does not forward <see cref="FileInfo"/> or <see cref="DirectoryInfo"/>.
        /// </remarks>
        [Required]
        public ITaskItem DestinationFolder { get; set; } = null!;

        /// <summary>
        /// Gets or sets a value that indicates whether read-only files should be overwritten.
        /// </summary>
        public bool OverwriteReadOnlyFiles { get; set; }

        /// <summary>
        /// Gets or sets a value that indicates whether files should be skipped if the destination is unchanged.
        /// </summary>
        public bool SkipUnchangedFiles { get; set; } = true;

        /// <summary>
        /// Gets or sets an array of <see cref="ITaskItem"/> objects containing the paths to tar archive files to untar.
        /// The compression (none, GZip, or ZStandard) is detected automatically from the archive contents.
        /// </summary>
        [Required]
        public ITaskItem[] SourceFiles { get; set; } = null!;

        /// <summary>
        /// Gets or sets an MSBuild glob expression that specifies which files to include being untarred from the archive.
        /// </summary>
        public string? Include { get; set; }

        /// <summary>
        /// Gets or sets an MSBuild glob expression that specifies which files to exclude from being untarred from the archive.
        /// </summary>
        public string? Exclude { get; set; }

        /// <summary>
        /// Question the incremental nature of this task.
        /// </summary>
        /// <remarks>This task does not support incremental build and will error out instead.</remarks>
        public bool FailIfNotIncremental { get; set; }

        /// <inheritdoc />
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        /// <inheritdoc cref="ICancelableTask.Cancel"/>
        public void Cancel()
        {
            _cancellationTokenSource.Cancel();
        }

        /// <inheritdoc cref="Task.Execute"/>
        public override bool Execute()
        {
            _wave18_15Enabled = ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15);

            if (!TryCreateDestinationDirectory(out DirectoryInfo? destinationDirectory))
            {
                return false;
            }

            // Yield() and Reacquire() must be called on the same thread, so they bracket the blocking wait here
            // rather than living inside the async method, whose continuations may resume on a thread-pool thread.
            BuildEngine3.Yield();

            try
            {
                ParseIncludeExclude();

                if (!Log.HasLoggedErrors)
                {
                    // Bridge from the synchronous ITask.Execute entrypoint to the asynchronous implementation with a
                    // single blocking call. The extraction pipeline is async so it can flow the cancellation token into
                    // the runtime's asynchronous I/O; keeping the only GetAwaiter().GetResult() here (rather than in the
                    // per-entry loop) avoids repeatedly blocking a thread-pool thread inside the loop.
                    ExtractAllAsync(destinationDirectory)
                        .ConfigureAwait(continueOnCapturedContext: false)
                        .GetAwaiter()
                        .GetResult();
                }
            }
            finally
            {
                BuildEngine3.Reacquire();
            }

            return !_cancellationTokenSource.IsCancellationRequested && !Log.HasLoggedErrors;
        }

        /// <summary>
        /// Asynchronously extracts every source archive to the destination folder.
        /// </summary>
        /// <param name="destinationDirectory">The <see cref="DirectoryInfo"/> to extract entries to.</param>
        /// <returns>A <see cref="System.Threading.Tasks.Task"/> that completes when all source archives have been processed.</returns>
        private async System.Threading.Tasks.Task ExtractAllAsync(DirectoryInfo destinationDirectory)
        {
            foreach (ITaskItem sourceItem in SourceFiles.TakeWhile(i => !_cancellationTokenSource.IsCancellationRequested))
            {
                FileInfo sourceFile = new FileInfo(TaskEnvironment.GetAbsolutePath(sourceItem.ItemSpec));

                if (!FileSystems.Default.FileExists(sourceFile.FullName))
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorFileDoesNotExist", sourceFile.FullName);
                    continue;
                }

                if (!await TryExtractTarballAsync(sourceFile, destinationDirectory).ConfigureAwait(continueOnCapturedContext: false))
                {
                    break;
                }
            }
        }

        /// <summary>
        /// Opens a single source archive and extracts its entries to the destination directory, logging an error for any
        /// failure to open or read the archive.
        /// </summary>
        /// <param name="sourceFile">The tar archive to extract.</param>
        /// <param name="destinationDirectory">The <see cref="DirectoryInfo"/> to extract entries to.</param>
        /// <returns>
        /// A <see cref="System.Threading.Tasks.Task{Boolean}"/> that resolves to <see langword="false"/> when extraction was
        /// canceled and the enclosing loop should stop; otherwise <see langword="true"/> to continue with the next archive.
        /// </returns>
        private async System.Threading.Tasks.Task<bool> TryExtractTarballAsync(FileInfo sourceFile, DirectoryInfo destinationDirectory)
        {
            try
            {
                using FileStream stream = sourceFile.OpenRead();

                // Detect and unwrap any compression applied to the tar archive. The decompression stream (if any)
                // and the TarReader are disposed by the enclosing using statements below.
                using Stream? decompressionStream = CreateDecompressionStream(stream);
#pragma warning disable CA2000 // Dispose objects before losing scope because the using declaration disposes the TarReader.
                using TarReader reader = new TarReader(decompressionStream ?? stream, leaveOpen: true);
#pragma warning restore CA2000 // Dispose objects before losing scope

                try
                {
                    await ExtractAsync(reader, destinationDirectory).ConfigureAwait(continueOnCapturedContext: false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception e)
                {
                    // Should only be thrown if the archive could not be read (corrupt file, etc).
                    Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotOpenFile", sourceFile.FullName, e.Message);
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception e)
            {
                // Should only be thrown if the archive could not be opened (Access denied, corrupt file, etc).
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotOpenFile", sourceFile.FullName, e.Message);
            }

            return true;
        }

        /// <summary>
        /// Creates the destination directory, logging an error and returning <see langword="false"/> if it cannot be created.
        /// </summary>
        /// <param name="destinationDirectory">
        /// When this method returns <see langword="true"/>, contains the created destination <see cref="DirectoryInfo"/>; otherwise <see langword="null"/>.
        /// </param>
        /// <returns><see langword="true"/> if the destination directory was created; otherwise <see langword="false"/>.</returns>
        private bool TryCreateDestinationDirectory([NotNullWhen(true)] out DirectoryInfo? destinationDirectory)
        {
            string destinationFolderPath = TaskEnvironment.GetAbsolutePath(DestinationFolder.ItemSpec);

            try
            {
                // CodeQL [SM00414] False positive: DestinationFolder is a trusted task input path in the project file.
                destinationDirectory = Directory.CreateDirectory(destinationFolderPath);

                return true;
            }
            catch (Exception e)
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotCreateDestinationDirectory", destinationFolderPath, e.Message);

                destinationDirectory = null;

                return false;
            }
        }

        /// <summary>
        /// Creates a decompression stream around <paramref name="stream"/> if the archive is compressed.
        /// </summary>
        /// <param name="stream">The seekable <see cref="FileStream"/> positioned at the start of the archive.</param>
        /// <returns>
        /// A decompression <see cref="Stream"/> when GZip or ZStandard compression is detected; otherwise <see langword="null"/>,
        /// in which case the archive should be read directly from <paramref name="stream"/>.
        /// </returns>
        private static Stream? CreateDecompressionStream(FileStream stream)
        {
            Span<byte> magic = stackalloc byte[4];
            int read = stream.Read(magic);
            stream.Position = 0;

            // GZip magic number: 0x1F 0x8B.
            if (read >= 2 && magic[0] == 0x1F && magic[1] == 0x8B)
            {
                return new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
            }

            // ZStandard magic number: 0x28 0xB5 0x2F 0xFD.
            if (read >= 4 && magic[0] == 0x28 && magic[1] == 0xB5 && magic[2] == 0x2F && magic[3] == 0xFD)
            {
                return new ZstandardStream(stream, CompressionMode.Decompress, leaveOpen: true);
            }

            return null;
        }

        /// <summary>
        /// Extracts all entries to the specified directory.
        /// </summary>
        /// <param name="reader">The <see cref="TarReader"/> containing the entries to extract.</param>
        /// <param name="destinationDirectory">The <see cref="DirectoryInfo"/> to extract entries to.</param>
        /// <returns>A <see cref="System.Threading.Tasks.Task"/> that completes when all entries have been processed.</returns>
        private async System.Threading.Tasks.Task ExtractAsync(TarReader reader, DirectoryInfo destinationDirectory)
        {
            AbsolutePath fullDestinationDirectoryPath = TaskEnvironment.GetAbsolutePath(FileUtilities.EnsureTrailingSlash(destinationDirectory.FullName)).GetCanonicalForm();

            List<(string EntryName, string LinkName, FileInfo DestinationPath)>? symbolicLinks = null;

            for (TarEntry? tarEntry = reader.GetNextEntry(); tarEntry is not null && !_cancellationTokenSource.IsCancellationRequested; tarEntry = reader.GetNextEntry())
            {
                string entryName = tarEntry.Name;

                if (ShouldSkipEntry(entryName))
                {
                    Log.LogMessageFromResources(MessageImportance.Low, "Untar.DidNotUntarBecauseOfFilter", entryName);
                    continue;
                }

                AbsolutePath fullDestinationPath = TaskEnvironment.GetAbsolutePath(Path.Combine(destinationDirectory.FullName, entryName)).GetCanonicalForm();

                // Guard against tar-slip: an entry whose name contains ".." traversal segments (or an absolute path)
                // can resolve to a location outside the destination directory. Reject such entries and continue so
                // one malicious entry doesn't abort extraction of the rest of the (benign) archive.
                if (!fullDestinationPath.Value.StartsWith(fullDestinationDirectoryPath, FileUtilities.PathComparison))
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorExtractingResultsInFilesOutsideDestination", fullDestinationPath.Value, fullDestinationDirectoryPath.Value);
                    continue;
                }

                FileInfo destinationPath = new(fullDestinationPath);

                // Directory entries and entries whose name refers to a directory should be created and skipped.
                if (tarEntry.EntryType is TarEntryType.Directory || Path.GetFileName(destinationPath.FullName).Length == 0)
                {
                    try
                    {
                        Directory.CreateDirectory(destinationPath.FullName);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Creating the directory can fail (e.g. a file already exists at that path, or permissions
                        // are denied). Report it against the entry and continue so one bad entry doesn't abort
                        // extraction of the rest of the archive.
                        Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotCreateDestinationDirectory", destinationPath.FullName, e.Message);
                    }

                    continue;
                }

                if (_wave18_15Enabled && tarEntry.EntryType is TarEntryType.HardLink)
                {
                    ExtractHardLink(entryName, tarEntry.LinkName, destinationPath, destinationDirectory, fullDestinationDirectoryPath);
                    continue;
                }

                if (_wave18_15Enabled && tarEntry.EntryType is TarEntryType.SymbolicLink)
                {
                    // Create symbolic links only after every other entry has been extracted so that no entry of this
                    // archive can be written through a link that the archive itself created.
                    (symbolicLinks ??= []).Add((entryName, tarEntry.LinkName, destinationPath));
                    continue;
                }

                // Only regular files are extracted. Other entry types (symbolic/hard links, devices, etc.) are skipped.
                if (tarEntry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                {
                    Log.LogMessageFromResources(MessageImportance.Low, "Untar.DidNotUntarBecauseOfEntryType", entryName, tarEntry.EntryType.ToString());
                    continue;
                }

                if (ShouldSkipEntry(tarEntry, destinationPath))
                {
                    Log.LogMessageFromResources(MessageImportance.Low, "Untar.DidNotUntarBecauseOfFileMatch", entryName, destinationPath.FullName, nameof(SkipUnchangedFiles), "true");
                    continue;
                }
                else if (FailIfNotIncremental)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorFailIfNotIncremental", entryName, destinationPath.FullName);
                    continue;
                }

                try
                {
                    destinationPath.Directory?.Create();
                }
                catch (Exception e)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotCreateDestinationDirectory", destinationPath.DirectoryName, e.Message);
                    continue;
                }

                if (OverwriteReadOnlyFiles && destinationPath.Exists && destinationPath.IsReadOnly)
                {
                    try
                    {
                        destinationPath.IsReadOnly = false;
                    }
                    catch (Exception e)
                    {
                        string lockedFileMessage = LockCheck.GetLockedFileMessage(destinationPath.FullName);
                        Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotMakeFileWriteable", entryName, destinationPath.FullName, e.Message, lockedFileMessage);
                        continue;
                    }
                }

                try
                {
                    Log.LogMessageFromResources(MessageImportance.Normal, "Untar.FileComment", entryName, destinationPath.FullName);

                    // Delegate to the runtime's extraction, which restores the archived modification time and
                    // (on Unix) applies the archived permissions masked to the 9 ownership rwx bits, dropping the
                    // setuid/setgid/sticky bits for security and respecting the process umask. The cancellation
                    // token is flowed through so extraction stops promptly when the task is cancelled.
                    await tarEntry.ExtractToFileAsync(destinationPath.FullName, overwrite: true, _cancellationTokenSource.Token)
                        .ConfigureAwait(continueOnCapturedContext: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Both IOException (e.g. a destination file locked by another process) and
                    // UnauthorizedAccessException (e.g. denied permissions on the destination) are per-entry
                    // failures. Log against the entry being extracted and continue so one problematic
                    // destination doesn't abort extraction of the rest of the archive.
                    Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
                }
            }

            if (symbolicLinks is not null)
            {
                CreateSymbolicLinks(symbolicLinks, destinationDirectory, fullDestinationDirectoryPath);
            }
        }

        /// <summary>
        /// Extracts a hard link entry by linking its destination to the previously extracted file it refers to.
        /// </summary>
        /// <param name="entryName">The name of the entry in the tar archive.</param>
        /// <param name="linkName">The link's target, relative to the root of the archive.</param>
        /// <param name="destinationPath">The destination of the link.</param>
        /// <param name="destinationDirectory">The directory the archive is extracted to.</param>
        /// <param name="fullDestinationDirectoryPath">The canonical full path of <paramref name="destinationDirectory"/>, with a trailing separator.</param>
        private void ExtractHardLink(string entryName, string linkName, FileInfo destinationPath, DirectoryInfo destinationDirectory, AbsolutePath fullDestinationDirectoryPath)
        {
            AbsolutePath fullTargetPath = TaskEnvironment.GetAbsolutePath(Path.Combine(destinationDirectory.FullName, linkName)).GetCanonicalForm();

            if (!fullTargetPath.Value.StartsWith(fullDestinationDirectoryPath, FileUtilities.PathComparison))
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorLinkTargetOutsideDestination", entryName, fullTargetPath.Value, fullDestinationDirectoryPath.Value);
                return;
            }

            FileInfo targetPath = new(fullTargetPath);

            // A file is trivially a hard link to itself.
            if (string.Equals(targetPath.FullName, destinationPath.FullName, FileUtilities.PathComparison))
            {
                return;
            }

            // Hard link entries carry no content, so the file they refer to must already have been extracted.
            if (!targetPath.Exists || targetPath.LinkTarget is not null)
            {
                string reason = Log.FormatResourceString("Untar.HardLinkTargetNotFound", targetPath.FullName);
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, reason);
                return;
            }

            if (SkipUnchangedFiles
                && destinationPath.Exists
                && destinationPath.LinkTarget is null
                && destinationPath.Length == targetPath.Length
                && destinationPath.LastWriteTimeUtc == targetPath.LastWriteTimeUtc)
            {
                Log.LogMessageFromResources(MessageImportance.Low, "Untar.DidNotUntarBecauseOfFileMatch", entryName, destinationPath.FullName, nameof(SkipUnchangedFiles), "true");
                return;
            }

            if (FailIfNotIncremental)
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorFailIfNotIncremental", entryName, destinationPath.FullName);
                return;
            }

            if (!TryPrepareLinkDestination(entryName, destinationPath))
            {
                return;
            }

            try
            {
                Log.LogMessageFromResources(MessageImportance.Normal, "Untar.FileComment", entryName, destinationPath.FullName);
                File.CreateHardLink(destinationPath.FullName, targetPath.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
            }
        }

        /// <summary>
        /// Creates the symbolic link entries of an archive after all of its other entries have been extracted.
        /// </summary>
        /// <remarks>
        /// A link is only created when both its own location and the location it points to physically resolve inside the
        /// destination directory, taking into account links created earlier. Because a later link can change where an
        /// earlier one resolves (for example, by replacing a directory in its target path with a link to "."), every link
        /// extracted by this task, including from earlier archives, is validated again once the archive's links exist, and
        /// any link that now escapes the destination is removed before the next archive is extracted.
        /// Links that existed in the destination before the task ran are trusted, like the destination directory itself.
        /// </remarks>
        /// <param name="symbolicLinks">The symbolic link entries of the archive, in archive order.</param>
        /// <param name="destinationDirectory">The directory the archive is extracted to.</param>
        /// <param name="fullDestinationDirectoryPath">The canonical full path of <paramref name="destinationDirectory"/>, with a trailing separator.</param>
        private void CreateSymbolicLinks(List<(string EntryName, string LinkName, FileInfo DestinationPath)> symbolicLinks, DirectoryInfo destinationDirectory, AbsolutePath fullDestinationDirectoryPath)
        {
            // The destination directory and its ancestors are trusted, but they may themselves involve links (for example,
            // /tmp is a link on macOS), so compare against their physical location.
            string destinationRoot = Path.GetPathRoot(destinationDirectory.FullName)!;
            int remainingLinkHops = MaxSymbolicLinkHops;
            string physicalDestinationDirectory = ResolvePhysicalPath(destinationRoot, destinationDirectory.FullName.AsSpan(destinationRoot.Length), ref remainingLinkHops)
                ?? destinationDirectory.FullName;

            foreach ((string entryName, string linkName, FileInfo destinationPath) in symbolicLinks)
            {
                // Stop creating links when cancelled, but still revalidate the links created so far below.
                if (_cancellationTokenSource.IsCancellationRequested)
                {
                    break;
                }

                // Link names in archives use '/' as the separator, which Windows doesn't resolve in symbolic link targets.
                string linkTarget = Path.DirectorySeparatorChar == '/' ? linkName : linkName.Replace('/', Path.DirectorySeparatorChar);

                bool isTargetInside;
                string? resolvedTarget;
                try
                {
                    isTargetInside = TryResolveSymbolicLinkTarget(destinationPath, linkTarget, physicalDestinationDirectory, fullDestinationDirectoryPath, out resolvedTarget);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
                    continue;
                }

                if (!isTargetInside)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorLinkTargetOutsideDestination", entryName, resolvedTarget ?? linkName, fullDestinationDirectoryPath.Value);
                    continue;
                }

                destinationPath.Refresh();
                if (SkipUnchangedFiles && string.Equals(destinationPath.LinkTarget, linkTarget, StringComparison.Ordinal))
                {
                    Log.LogMessageFromResources(MessageImportance.Low, "Untar.DidNotUntarLinkBecauseOfLinkMatch", entryName, destinationPath.FullName, nameof(SkipUnchangedFiles), "true");
                    _extractedSymbolicLinks.Add((entryName, linkName, destinationPath));
                    continue;
                }

                if (FailIfNotIncremental)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorFailIfNotIncremental", entryName, destinationPath.FullName);
                    continue;
                }

                if (!TryPrepareLinkDestination(entryName, destinationPath))
                {
                    continue;
                }

                try
                {
                    Log.LogMessageFromResources(MessageImportance.Normal, "Untar.FileComment", entryName, destinationPath.FullName);

                    // Windows distinguishes links to directories from links to files.
                    if (Directory.Exists(resolvedTarget))
                    {
                        Directory.CreateSymbolicLink(destinationPath.FullName, linkTarget);
                    }
                    else
                    {
                        File.CreateSymbolicLink(destinationPath.FullName, linkTarget);
                    }

                    _extractedSymbolicLinks.Add((entryName, linkName, destinationPath));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
                }
            }

            // Links extracted from earlier archives are validated again too, because the links extracted from this archive
            // can change where they resolve.
            _extractedSymbolicLinks.RemoveAll(link => RemoveOrUpdateSymbolicLink(link.EntryName, link.LinkName, link.DestinationPath, physicalDestinationDirectory, fullDestinationDirectoryPath));
        }

        /// <summary>
        /// Removes an extracted symbolic link, logging an error, if it no longer physically resolves inside the destination
        /// directory. On Windows, a link that is kept is recreated if its type no longer matches what it points to.
        /// </summary>
        /// <returns><see langword="true"/> if the link was removed or could not be validated; otherwise <see langword="false"/>.</returns>
        private bool RemoveOrUpdateSymbolicLink(string entryName, string linkName, FileInfo destinationPath, string physicalDestinationDirectory, AbsolutePath fullDestinationDirectoryPath)
        {
            try
            {
                int remainingLinkHops = MaxSymbolicLinkHops;
                string? resolvedLink = ResolvePhysicalPath(physicalDestinationDirectory, destinationPath.FullName.AsSpan(fullDestinationDirectoryPath.Value.Length), ref remainingLinkHops);
                if (resolvedLink is not null && IsSameOrNestedPath(physicalDestinationDirectory, resolvedLink))
                {
                    if (OperatingSystem.IsWindows())
                    {
                        UpdateWindowsSymbolicLinkType(destinationPath, resolvedLink);
                    }

                    return false;
                }

                Log.LogErrorWithCodeFromResources("Untar.ErrorLinkTargetOutsideDestination", entryName, resolvedLink ?? linkName, fullDestinationDirectoryPath.Value);
                DeleteFileOrLink(destinationPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
            }

            return true;
        }

        /// <summary>
        /// Recreates a Windows symbolic link as a directory link if it points to a directory, or as a file link otherwise.
        /// </summary>
        /// <remarks>
        /// Windows links are either file or directory links, and a file link to a directory can't be used as a directory (for
        /// example, it can't be enumerated). A link's type is chosen from its target when the link is created, but links are
        /// created in archive order, so a link can point to a directory only through a link created after it. For example, a
        /// macOS framework's "Headers -> Versions/Current/Headers" sorts before "Versions/Current -> A".
        /// </remarks>
        /// <param name="destinationPath">The location of the link.</param>
        /// <param name="resolvedLink">The physical path that the link points to once all links are followed.</param>
        private static void UpdateWindowsSymbolicLinkType(FileInfo destinationPath, string resolvedLink)
        {
            destinationPath.Refresh();

            bool isDirectoryLink = (destinationPath.Attributes & FileAttributes.Directory) != 0;
            if (isDirectoryLink == Directory.Exists(resolvedLink) || destinationPath.LinkTarget is not string linkTarget)
            {
                return;
            }

            DeleteFileOrLink(destinationPath);

            if (isDirectoryLink)
            {
                File.CreateSymbolicLink(destinationPath.FullName, linkTarget);
            }
            else
            {
                Directory.CreateSymbolicLink(destinationPath.FullName, linkTarget);
            }
        }

        /// <summary>
        /// Resolves the physical location that a symbolic link would point to and checks that both the link and its target
        /// are inside the destination directory.
        /// </summary>
        /// <param name="destinationPath">The location of the link.</param>
        /// <param name="linkTarget">The link's target, using the platform's directory separator.</param>
        /// <param name="physicalDestinationDirectory">The physical path of the destination directory.</param>
        /// <param name="fullDestinationDirectoryPath">The canonical full path of the destination directory, with a trailing separator.</param>
        /// <param name="resolvedTarget">The physical path the link would point to, if it could be resolved.</param>
        /// <returns><see langword="true"/> if the link and its target are inside the destination directory; otherwise <see langword="false"/>.</returns>
        private static bool TryResolveSymbolicLinkTarget(FileInfo destinationPath, string linkTarget, string physicalDestinationDirectory, AbsolutePath fullDestinationDirectoryPath, [NotNullWhen(true)] out string? resolvedTarget)
        {
            resolvedTarget = null;

            // Reject targets such as "\Windows" or "C:Windows" on Windows: they are rooted, but which drive or directory they
            // resolve against is only decided when the link is accessed.
            if (Path.IsPathRooted(linkTarget) && !Path.IsPathFullyQualified(linkTarget))
            {
                return false;
            }

            int remainingLinkHops = MaxSymbolicLinkHops;

            // The link's location was already lexically checked against the destination, but a link created earlier may
            // redirect one of its parent directories.
            string? physicalLinkDirectory = ResolvePhysicalPath(physicalDestinationDirectory, destinationPath.DirectoryName.AsSpan(fullDestinationDirectoryPath.Value.Length - 1), ref remainingLinkHops);
            if (physicalLinkDirectory is null || !IsSameOrNestedPath(physicalDestinationDirectory, physicalLinkDirectory))
            {
                return false;
            }

            if (Path.IsPathFullyQualified(linkTarget))
            {
                string root = Path.GetPathRoot(linkTarget)!;
                resolvedTarget = ResolvePhysicalPath(root, linkTarget.AsSpan(root.Length), ref remainingLinkHops);
            }
            else
            {
                resolvedTarget = ResolvePhysicalPath(physicalLinkDirectory, linkTarget, ref remainingLinkHops);
            }

            return resolvedTarget is not null && IsSameOrNestedPath(physicalDestinationDirectory, resolvedTarget);
        }

        /// <summary>
        /// Resolves a path to the physical location the operating system would access, following symbolic links and junctions
        /// in every component. Unlike <see cref="Path.GetFullPath(string)"/>, ".." segments are applied to the physical
        /// location reached so far, which is how the operating system resolves them.
        /// </summary>
        /// <param name="physicalBasePath">The physical path that <paramref name="relativePath"/> is relative to.</param>
        /// <param name="relativePath">The path to resolve, relative to <paramref name="physicalBasePath"/>.</param>
        /// <param name="remainingLinkHops">The number of links that may still be followed; used to detect link cycles.</param>
        /// <returns>The resolved physical path, or <see langword="null"/> if too many links had to be followed.</returns>
        private static string? ResolvePhysicalPath(string physicalBasePath, ReadOnlySpan<char> relativePath, ref int remainingLinkHops)
        {
            string current = physicalBasePath;

            foreach (Range range in relativePath.SplitAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                ReadOnlySpan<char> component = relativePath[range];

                if (component.IsEmpty || component is ".")
                {
                    continue;
                }

                if (component is "..")
                {
                    current = Path.GetDirectoryName(current) ?? current;
                    continue;
                }

                current = Path.Join(current, component);

                // LinkTarget doesn't follow the link, so this also detects links whose target doesn't exist.
                string? linkTarget = new FileInfo(current).LinkTarget;
                if (linkTarget is null)
                {
                    continue;
                }

                if (--remainingLinkHops < 0)
                {
                    return null;
                }

                string? resolvedLink;
                if (Path.IsPathFullyQualified(linkTarget))
                {
                    string root = Path.GetPathRoot(linkTarget)!;
                    resolvedLink = ResolvePhysicalPath(root, linkTarget.AsSpan(root.Length), ref remainingLinkHops);
                }
                else
                {
                    resolvedLink = ResolvePhysicalPath(Path.GetDirectoryName(current)!, linkTarget, ref remainingLinkHops);
                }

                if (resolvedLink is null)
                {
                    return null;
                }

                current = resolvedLink;
            }

            return current;
        }

        /// <summary>
        /// Determines whether <paramref name="path"/> is <paramref name="directory"/> or is nested inside it.
        /// </summary>
        private static bool IsSameOrNestedPath(string directory, string path)
        {
            ReadOnlySpan<char> directorySpan = directory.AsSpan().TrimEnd(Path.DirectorySeparatorChar);
            ReadOnlySpan<char> pathSpan = path.AsSpan().TrimEnd(Path.DirectorySeparatorChar);

            return pathSpan.StartsWith(directorySpan, FileUtilities.PathComparison)
                && (pathSpan.Length == directorySpan.Length || pathSpan[directorySpan.Length] == Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Creates the parent directory of a link and removes any file or link that already exists at its location.
        /// </summary>
        /// <returns><see langword="true"/> if the link can be created; otherwise <see langword="false"/> after logging an error.</returns>
        private bool TryPrepareLinkDestination(string entryName, FileInfo destinationPath)
        {
            try
            {
                destinationPath.Directory?.Create();
            }
            catch (Exception e)
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotCreateDestinationDirectory", destinationPath.DirectoryName, e.Message);
                return false;
            }

            if (OverwriteReadOnlyFiles && destinationPath.Exists && destinationPath.LinkTarget is null && destinationPath.IsReadOnly)
            {
                try
                {
                    destinationPath.IsReadOnly = false;
                }
                catch (Exception e)
                {
                    string lockedFileMessage = LockCheck.GetLockedFileMessage(destinationPath.FullName);
                    Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotMakeFileWriteable", entryName, destinationPath.FullName, e.Message, lockedFileMessage);
                    return false;
                }
            }

            try
            {
                DeleteFileOrLink(destinationPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Deletes the file or link at <paramref name="path"/>, if any. A link is removed without affecting its target, and a
        /// directory that isn't a link is left in place so that creating the new entry over it fails.
        /// </summary>
        private static void DeleteFileOrLink(FileInfo path)
        {
            path.Refresh();

            if (path.LinkTarget is not null)
            {
                // Windows removes links to directories as directories; everywhere else they are removed like files.
                if (OperatingSystem.IsWindows() && (path.Attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(path.FullName);
                }
                else
                {
                    File.Delete(path.FullName);
                }
            }
            else if (path.Exists)
            {
                File.Delete(path.FullName);
            }
        }

        /// <summary>
        /// Determines whether or not an entry should be skipped when untarring by filtering.
        /// </summary>
        /// <param name="entryName">The full name of the entry in the tar archive.</param>
        /// <returns><code>true</code> if the entry should be skipped, otherwise <code>false</code>.</returns>
        private bool ShouldSkipEntry(string entryName)
        {
            if (_includePatterns.Length == 0 && _excludePatterns.Length == 0)
            {
                return false;
            }

            string normalizedEntryName = FileMatcher.Normalize(_wave18_15Enabled ? StripCurrentDirectoryPrefix(entryName) : entryName);

            // The "./" entry that archives created from "." start with names the destination directory itself.
            if (normalizedEntryName.Length == 0)
            {
                return _includePatterns.Length > 0;
            }

            bool result = false;

            if (_includePatterns.Length > 0)
            {
                result = _includePatterns.All(pattern => !GlobPattern.MatchesName(normalizedEntryName.AsSpan(), pattern));
            }

            if (_excludePatterns.Length > 0)
            {
                result |= _excludePatterns.Any(pattern => GlobPattern.MatchesName(normalizedEntryName.AsSpan(), pattern));
            }

            return result;
        }

        /// <summary>
        /// Removes any leading "./" segments, which archives created from "." (for example, with <c>tar -czf archive.tar.gz .</c>)
        /// prefix every entry name with, so that patterns can be written relative to the root of the archive.
        /// </summary>
        private static string StripCurrentDirectoryPrefix(string path)
        {
            int start = 0;

            while (path.Length - start >= 2 && path[start] == '.' && IsDirectorySeparator(path[start + 1]))
            {
                start += 2;

                while (start < path.Length && IsDirectorySeparator(path[start]))
                {
                    start++;
                }
            }

            return start == 0 ? path : path.Substring(start);

            static bool IsDirectorySeparator(char c) => c == '/' || c == Path.DirectorySeparatorChar;
        }

        /// <summary>
        /// Determines whether or not an entry should be skipped when untarring.
        /// </summary>
        /// <param name="tarEntry">The <see cref="TarEntry"/> object containing information about the entry in the tar archive.</param>
        /// <param name="fileInfo">A <see cref="FileInfo"/> object containing information about the destination file.</param>
        /// <returns><code>true</code> if the entry should be skipped, otherwise <code>false</code>.</returns>
        private bool ShouldSkipEntry(TarEntry tarEntry, FileInfo fileInfo)
        {
            return SkipUnchangedFiles
                   && fileInfo.Exists
                   && (!_wave18_15Enabled || fileInfo.LinkTarget is null)
                   && tarEntry.ModificationTime.UtcDateTime == fileInfo.LastWriteTimeUtc
                   && tarEntry.Length == fileInfo.Length;
        }

        private void ParseIncludeExclude()
        {
            ParsePattern(Include, out _includePatterns);
            ParsePattern(Exclude, out _excludePatterns);
        }

        private void ParsePattern(string? pattern, out string[] patterns)
        {
            patterns = [];
            if (!string.IsNullOrWhiteSpace(pattern))
            {
                if (FileMatcher.HasPropertyOrItemReferences(pattern))
                {
                    // Supporting property references would require access to Expander which is unavailable in Microsoft.Build.Tasks
                    Log.LogErrorWithCodeFromResources("Untar.ErrorParsingPatternPropertyReferences", pattern);
                }
                else if (pattern.AsSpan().IndexOfAny(FileUtilities.InvalidPathChars) >= 0)
                {
                    Log.LogErrorWithCodeFromResources("Untar.ErrorParsingPatternInvalidPath", pattern);
                }
                else
                {
                    if (_wave18_15Enabled)
                    {
                        // Normalize every pattern like the entry names they are matched against, including when only a
                        // single pattern is specified.
                        patterns = pattern.Split([';'], StringSplitOptions.RemoveEmptyEntries)
                                          .Select(p => FileMatcher.Normalize(StripCurrentDirectoryPrefix(p)))
                                          .Where(p => p.Length > 0)
                                          .ToArray();
                    }
                    else
                    {
                        patterns = pattern.Contains(';')
                                       ? pattern.Split([';'], StringSplitOptions.RemoveEmptyEntries).Select(FileMatcher.Normalize).ToArray()
                                       : [pattern];
                    }
                }
            }
        }
    }
}
