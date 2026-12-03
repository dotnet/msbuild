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
                    // Replace a link at the destination, like tar does, rather than writing to wherever it points. The runtime
                    // replaces links that point to an existing file, but not links whose target doesn't exist.
                    if (_wave18_15Enabled && destinationPath.LinkTarget is not null)
                    {
                        DeleteFileOrLink(destinationPath);
                    }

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
                CreateSymbolicLinks(symbolicLinks, fullDestinationDirectoryPath);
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
            try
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

                Log.LogMessageFromResources(MessageImportance.Normal, "Untar.FileComment", entryName, destinationPath.FullName);
                File.CreateHardLink(destinationPath.FullName, targetPath.FullName);
            }
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
            }
        }

        /// <summary>
        /// Creates the symbolic link entries of an archive after all of its other entries have been extracted.
        /// </summary>
        /// <remarks>
        /// A link is only created when both its own location and the location it points to resolve inside the destination
        /// directory, taking into account links created earlier. Windows and the other operating systems resolve ".." in link
        /// targets differently (see <see cref="ResolveWindowsPath"/> and <see cref="ResolvePosixPath"/>), so a link must stay
        /// inside under both sets of rules; that way an archive is accepted or rejected the same way on every platform.
        /// Because a later link can change where an earlier one resolves (for example, by replacing a directory in its target
        /// path with a link to "."), every link extracted by this task, including from earlier archives, is validated again once
        /// the archive's links exist, and any link that now leads outside the destination is removed before the next archive is
        /// extracted. Links that existed in the destination before this task ran, including links extracted by other
        /// invocations of the task, are trusted like the destination directory itself.
        /// </remarks>
        /// <param name="symbolicLinks">The symbolic link entries of the archive, in archive order.</param>
        /// <param name="fullDestinationDirectoryPath">The canonical full path of the destination directory, with a trailing separator.</param>
        private void CreateSymbolicLinks(List<(string EntryName, string LinkName, FileInfo DestinationPath)> symbolicLinks, AbsolutePath fullDestinationDirectoryPath)
        {
            ResolvedDestination destination = ResolveDestination(fullDestinationDirectoryPath);

            try
            {
                foreach ((string entryName, string linkName, FileInfo destinationPath) in symbolicLinks)
                {
                    // Stop creating links when cancelled, but still revalidate the links created so far below.
                    if (_cancellationTokenSource.IsCancellationRequested)
                    {
                        break;
                    }

                    CreateSymbolicLink(entryName, linkName, destinationPath, destination);
                }
            }
            finally
            {
                // Links extracted from earlier archives are validated again too, because the links extracted from this archive
                // can change where they resolve. This also runs if creating a link failed unexpectedly, so that no link that
                // leads outside the destination is left behind.
                _extractedSymbolicLinks.RemoveAll(link => RemoveOrUpdateSymbolicLink(link.EntryName, link.LinkName, link.DestinationPath, destination));
            }
        }

        /// <summary>
        /// Creates a single symbolic link entry if it resolves inside the destination directory, logging an error otherwise.
        /// </summary>
        private void CreateSymbolicLink(string entryName, string linkName, FileInfo destinationPath, ResolvedDestination destination)
        {
            // Link names in archives use '/' as the separator, which Windows doesn't resolve in symbolic link targets.
            string linkTarget = Path.DirectorySeparatorChar == '/' ? linkName : linkName.Replace('/', Path.DirectorySeparatorChar);

            try
            {
                LinkResolution resolution = ResolveSymbolicLinkTarget(destinationPath.FullName, linkTarget, destination, out string? resolvedTarget);
                if (resolution != LinkResolution.Inside)
                {
                    LogUnusableSymbolicLink(entryName, linkName, destinationPath, resolution, resolvedTarget, destination);
                    return;
                }

                destinationPath.Refresh();
                if (SkipUnchangedFiles && string.Equals(destinationPath.LinkTarget, linkTarget, StringComparison.Ordinal))
                {
                    Log.LogMessageFromResources(MessageImportance.Low, "Untar.DidNotUntarLinkBecauseOfLinkMatch", entryName, destinationPath.FullName, nameof(SkipUnchangedFiles), "true");
                    _extractedSymbolicLinks.Add((entryName, linkName, destinationPath));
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
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, e.Message);
            }
        }

        /// <summary>
        /// Logs why a symbolic link isn't created or is removed.
        /// </summary>
        private void LogUnusableSymbolicLink(string entryName, string linkName, FileInfo destinationPath, LinkResolution resolution, string? resolvedPath, ResolvedDestination destination)
        {
            if (resolution == LinkResolution.Unresolvable)
            {
                string reason = Log.FormatResourceString("Untar.SymbolicLinkCannotBeResolved", MaxSymbolicLinkHops);
                Log.LogErrorWithCodeFromResources("Untar.ErrorCouldNotExtractFile", entryName, destinationPath.FullName, reason);
            }
            else
            {
                Log.LogErrorWithCodeFromResources("Untar.ErrorLinkTargetOutsideDestination", entryName, resolvedPath ?? linkName, destination.FullPath);
            }
        }

        /// <summary>
        /// Removes an extracted symbolic link, logging an error, if it no longer resolves inside the destination directory. On
        /// Windows, a link that is kept is recreated if its type no longer matches what it points to.
        /// </summary>
        /// <returns><see langword="true"/> if the link was removed or could not be validated; otherwise <see langword="false"/>.</returns>
        private bool RemoveOrUpdateSymbolicLink(string entryName, string linkName, FileInfo destinationPath, ResolvedDestination destination)
        {
            try
            {
                LinkResolution resolution = ResolveInDestination(destinationPath.FullName, destination, out string? resolvedLink);
                if (resolution == LinkResolution.Inside)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        UpdateWindowsSymbolicLinkType(destinationPath, resolvedLink!);
                    }

                    return false;
                }

                LogUnusableSymbolicLink(entryName, linkName, destinationPath, resolution, resolvedLink, destination);
                DeleteFileOrLink(destinationPath);
            }
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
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
        /// Resolves where a new symbolic link at <paramref name="linkFullPath"/> with the target <paramref name="linkTarget"/>
        /// would lead, and whether both the link and that location are inside the destination directory.
        /// </summary>
        /// <param name="linkFullPath">The canonical full path of the link, which is inside the destination directory.</param>
        /// <param name="linkTarget">The link's target, using the platform's directory separator.</param>
        /// <param name="destination">The destination directory.</param>
        /// <param name="resolvedTarget">The location the link leads to under this platform's rules, if it could be resolved.</param>
        private static LinkResolution ResolveSymbolicLinkTarget(string linkFullPath, string linkTarget, ResolvedDestination destination, out string? resolvedTarget)
        {
            resolvedTarget = null;

            // Reject targets such as "\Windows" or "C:Windows" on Windows: they are rooted, but which drive or directory they
            // resolve against is only decided when the link is accessed.
            if (Path.IsPathRooted(linkTarget) && !Path.IsPathFullyQualified(linkTarget))
            {
                return LinkResolution.Outside;
            }

            int remainingPosixLinkHops = MaxSymbolicLinkHops;
            int remainingWindowsLinkHops = MaxSymbolicLinkHops;

            if (Path.IsPathFullyQualified(linkTarget))
            {
                // Don't access a location outside the destination just to find out where it leads: a target such as a network
                // share would make the build connect to it.
                string fullTarget = Path.GetFullPath(linkTarget);
                if (!IsSameOrNestedPath(destination.FullPath, fullTarget)
                    && !IsSameOrNestedPath(destination.PosixPath, fullTarget)
                    && !IsSameOrNestedPath(destination.WindowsPath, fullTarget))
                {
                    resolvedTarget = fullTarget;
                    return LinkResolution.Outside;
                }

                string root = Path.GetPathRoot(linkTarget)!;
                return ClassifyResolvedPaths(
                    ResolvePosixPath(root, linkTarget.AsSpan(root.Length), ref remainingPosixLinkHops),
                    ResolveWindowsPath(fullTarget, ref remainingWindowsLinkHops),
                    destination,
                    out resolvedTarget);
            }

            // The link's location was already checked as written, but a link created earlier may redirect one of its parent
            // directories, and a relative target is resolved from where the link's directory actually is.
            ReadOnlySpan<char> relativeLinkDirectory = GetPathRelativeToDestination(Path.GetDirectoryName(linkFullPath)!, destination);
            string? posixLinkDirectory = ResolvePosixPath(destination.PosixPath, relativeLinkDirectory, ref remainingPosixLinkHops);
            string? windowsLinkDirectory = ResolveWindowsPath(Path.Join(destination.WindowsPath, relativeLinkDirectory), ref remainingWindowsLinkHops);

            LinkResolution linkDirectoryResolution = ClassifyResolvedPaths(posixLinkDirectory, windowsLinkDirectory, destination, out resolvedTarget);
            if (linkDirectoryResolution != LinkResolution.Inside)
            {
                return linkDirectoryResolution;
            }

            return ClassifyResolvedPaths(
                ResolvePosixPath(posixLinkDirectory!, linkTarget, ref remainingPosixLinkHops),
                ResolveWindowsPath(Path.GetFullPath(linkTarget, windowsLinkDirectory!), ref remainingWindowsLinkHops),
                destination,
                out resolvedTarget);
        }

        /// <summary>
        /// Resolves where a path inside the destination directory leads once the links in it are followed, and whether that
        /// location is inside the destination directory.
        /// </summary>
        /// <param name="fullPath">A canonical full path inside the destination directory.</param>
        /// <param name="destination">The destination directory.</param>
        /// <param name="resolvedPath">The location the path leads to under this platform's rules, if it could be resolved.</param>
        private static LinkResolution ResolveInDestination(string fullPath, ResolvedDestination destination, out string? resolvedPath)
        {
            ReadOnlySpan<char> relativePath = GetPathRelativeToDestination(fullPath, destination);
            int remainingPosixLinkHops = MaxSymbolicLinkHops;
            int remainingWindowsLinkHops = MaxSymbolicLinkHops;

            return ClassifyResolvedPaths(
                ResolvePosixPath(destination.PosixPath, relativePath, ref remainingPosixLinkHops),
                ResolveWindowsPath(Path.Join(destination.WindowsPath, relativePath), ref remainingWindowsLinkHops),
                destination,
                out resolvedPath);
        }

        /// <summary>
        /// Resolves the destination directory under each set of rules. The destination directory and its ancestors are
        /// trusted, but they may themselves involve links (for example, /tmp is a link on macOS), so paths are compared
        /// against where they lead.
        /// </summary>
        private static ResolvedDestination ResolveDestination(AbsolutePath fullDestinationDirectoryPath)
        {
            string fullPath = fullDestinationDirectoryPath.Value;
            string root = Path.GetPathRoot(fullPath)!;
            int remainingPosixLinkHops = MaxSymbolicLinkHops;
            int remainingWindowsLinkHops = MaxSymbolicLinkHops;

            return new ResolvedDestination(
                fullPath,
                ResolvePosixPath(root, fullPath.AsSpan(root.Length), ref remainingPosixLinkHops) ?? fullPath,
                ResolveWindowsPath(fullPath, ref remainingWindowsLinkHops) ?? fullPath);
        }

        /// <summary>
        /// Gets the part of a canonical full path inside the destination directory that follows the destination directory.
        /// </summary>
        private static ReadOnlySpan<char> GetPathRelativeToDestination(string fullPath, ResolvedDestination destination)
            => fullPath.Length > destination.FullPath.Length ? fullPath.AsSpan(destination.FullPath.Length) : [];

        /// <summary>
        /// Combines the results of resolving a path under both sets of rules.
        /// </summary>
        /// <param name="posixPath">The result of <see cref="ResolvePosixPath"/>.</param>
        /// <param name="windowsPath">The result of <see cref="ResolveWindowsPath"/>.</param>
        /// <param name="destination">The destination directory.</param>
        /// <param name="resolvedPath">The location the path leads to under this platform's rules.</param>
        /// <returns>
        /// <see cref="LinkResolution.Inside"/> only if the path leads inside the destination directory under both sets of rules.
        /// </returns>
        private static LinkResolution ClassifyResolvedPaths(string? posixPath, string? windowsPath, ResolvedDestination destination, out string? resolvedPath)
        {
            resolvedPath = OperatingSystem.IsWindows() ? windowsPath : posixPath;

            if (posixPath is null || windowsPath is null)
            {
                return LinkResolution.Unresolvable;
            }

            return IsSameOrNestedPath(destination.PosixPath, posixPath) && IsSameOrNestedPath(destination.WindowsPath, windowsPath)
                ? LinkResolution.Inside
                : LinkResolution.Outside;
        }

        /// <summary>
        /// Resolves a path the way Linux and macOS follow symbolic links: every component is followed, and a ".." segment
        /// refers to the parent of the location reached so far, even if it was reached through a link.
        /// </summary>
        /// <param name="physicalBasePath">The resolved path that <paramref name="relativePath"/> is relative to.</param>
        /// <param name="relativePath">The path to resolve, relative to <paramref name="physicalBasePath"/>.</param>
        /// <param name="remainingLinkHops">The number of links that may still be followed; used to detect link cycles.</param>
        /// <returns>The resolved path, or <see langword="null"/> if too many links had to be followed.</returns>
        private static string? ResolvePosixPath(string physicalBasePath, ReadOnlySpan<char> relativePath, ref int remainingLinkHops)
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
                    resolvedLink = ResolvePosixPath(root, linkTarget.AsSpan(root.Length), ref remainingLinkHops);
                }
                else
                {
                    resolvedLink = ResolvePosixPath(Path.GetDirectoryName(current)!, linkTarget, ref remainingLinkHops);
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
        /// Resolves a path the way Windows follows symbolic links and junctions: a link's target is joined to the location the
        /// link was reached at and its ".." segments are removed textually, before the links in the result are followed.
        /// </summary>
        /// <param name="fullPath">The full path to resolve, without "." or ".." segments.</param>
        /// <param name="remainingLinkHops">The number of links that may still be followed; used to detect link cycles.</param>
        /// <returns>The resolved path, or <see langword="null"/> if too many links had to be followed.</returns>
        private static string? ResolveWindowsPath(string fullPath, ref int remainingLinkHops)
        {
            string root = Path.GetPathRoot(fullPath)!;
            ReadOnlySpan<char> relativePath = fullPath.AsSpan(root.Length);
            string current = root;

            foreach (Range range in relativePath.SplitAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                ReadOnlySpan<char> component = relativePath[range];

                if (component.IsEmpty)
                {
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

                string? resolvedLink = ResolveWindowsPath(Path.GetFullPath(linkTarget, Path.GetDirectoryName(current)!), ref remainingLinkHops);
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

        /// <summary>
        /// The outcome of resolving where a path leads once the symbolic links in it are followed.
        /// </summary>
        private enum LinkResolution
        {
            /// <summary>
            /// The path leads inside the destination directory.
            /// </summary>
            Inside,

            /// <summary>
            /// The path leads outside the destination directory.
            /// </summary>
            Outside,

            /// <summary>
            /// The path can't be resolved because it involves a cycle of links or too many links.
            /// </summary>
            Unresolvable,
        }

        /// <summary>
        /// The destination directory, as specified and as reached under each set of rules for following links.
        /// </summary>
        /// <param name="FullPath">The canonical full path of the destination directory, with a trailing separator.</param>
        /// <param name="PosixPath">The destination directory resolved by <see cref="ResolvePosixPath"/>.</param>
        /// <param name="WindowsPath">The destination directory resolved by <see cref="ResolveWindowsPath"/>.</param>
        private readonly record struct ResolvedDestination(string FullPath, string PosixPath, string WindowsPath);
    }
}
