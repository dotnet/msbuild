// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

using Microsoft.Build.Eventing;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Build.Utilities;
#if FEATURE_WINDOWSINTEROP
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
#endif

#nullable disable

namespace Microsoft.Build.Tasks
{
    /// <summary>
    /// A task that copies files.
    /// </summary>
    [MSBuildMultiThreadableTask]
    public class Copy : TaskExtension, IIncrementalTask, ICancelableTask, IMultiThreadableTask
    {

        // Default parallelism determined empirically - times below are in seconds spent in the Copy task building this repo
        // and comparing the task timings from the default and selfhost binlogs with different settings for this parallelism
        // number (via env var override). >=3 samples averaged for each number.
        //
        //                            Parallelism: | 1     2     3     4     5     6     8     MaxInt
        // ----------------------------------------+-------------------------------------------------
        // 2-core (4 hyperthreaded) M.2 SSD laptop | 22.3  17.5  13.4  12.6  13.1  9.52  11.3  10.9
        // 12-core (24 HT) SATA2 SSD 2012 desktop  | 15.1  10.2  9.57  7.29  7.64  7.41  7.67  7.79
        // 12-core (24 HT) 1TB spinny disk         | 22.7  15.03 11.1  9.23  11.7  11.1  9.27  11.1
        //
        // However note that since we are relying on synchronous File.Copy() - which will hold threadpool
        // threads at the advantage of performing file copies more quickly in the kernel - we must avoid
        // taking up the whole threadpool esp. when hosted in Visual Studio. IOW we use a specific number
        // instead of int.MaxValue.
        private static readonly int DefaultCopyParallelism = NativeMethodsShared.GetLogicalCoreCount() > 4 ? 6 : 4;
        private static Thread[] copyThreads;
        private static AutoResetEvent[] copyThreadSignals;
        private AutoResetEvent _signalCopyTasksCompleted;

        private static ConcurrentQueue<Action> _copyActionQueue = new ConcurrentQueue<Action>();

        private static void InitializeCopyThreads()
        {
            lock (_copyActionQueue)
            {
                if (copyThreads == null)
                {
                    copyThreadSignals = new AutoResetEvent[DefaultCopyParallelism];
                    copyThreads = new Thread[DefaultCopyParallelism];
                    for (int i = 0; i < copyThreads.Length; ++i)
                    {
                        AutoResetEvent autoResetEvent = new AutoResetEvent(false);
                        copyThreadSignals[i] = autoResetEvent;
                        Thread newThread = new Thread(ParallelCopyTask);
                        newThread.IsBackground = true;
                        newThread.Name = "Parallel Copy Thread";
                        newThread.Start(autoResetEvent);
                        copyThreads[i] = newThread;
                    }
                }
            }
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        public Copy()
        {
            RetryDelayMilliseconds = RetryDelayMillisecondsDefault;
            _signalCopyTasksCompleted = new AutoResetEvent(false);
        }

        // Initialized by the type initializer, which runs once and publishes these to all threads safely.
        // Lazily initializing them per instance is racy when many Copy tasks are constructed concurrently (e.g. -mt).
        private static readonly string CreatesDirectory = AssemblyResources.GetString("Copy.CreatesDirectory");
        private static readonly string DidNotCopyBecauseOfFileMatch = AssemblyResources.GetString("Copy.DidNotCopyBecauseOfFileMatch");
        private static readonly string FileComment = AssemblyResources.GetString("Copy.FileComment");
        private static readonly string HardLinkComment = AssemblyResources.GetString("Copy.HardLinkComment");
        private static readonly string RetryingAsFileCopy = AssemblyResources.GetString("Copy.RetryingAsFileCopy");
        private static readonly string RetryingAsSymbolicLink = AssemblyResources.GetString("Copy.RetryingAsSymbolicLink");
        private static readonly string RemovingReadOnlyAttribute = AssemblyResources.GetString("Copy.RemovingReadOnlyAttribute");
        private static readonly string SymbolicLinkComment = AssemblyResources.GetString("Copy.SymbolicLinkComment");

        #region Properties

        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

        // Bool is just a placeholder, we're mainly interested in a threadsafe key set.
        private readonly ConcurrentDictionary<string, bool> _directoriesKnownToExist = new ConcurrentDictionary<string, bool>(DefaultCopyParallelism, DefaultCopyParallelism, FileUtilities.PathComparer);

        internal const string AlwaysRetryEnvVar = "MSBUILDALWAYSRETRY";
        internal const string AlwaysOverwriteReadOnlyFilesEnvVar = "MSBUILDALWAYSOVERWRITEREADONLYFILES";

        /// <summary>
        /// Force the copy to retry even when it hits ERROR_ACCESS_DENIED -- normally we wouldn't retry in this case since
        /// normally there's no point, but occasionally things get into a bad state temporarily, and retrying does actually
        /// succeed.  So keeping around a secret environment variable to allow forcing that behavior if necessary.
        /// Initialized from TaskEnvironment in Execute() for MT-safety.
        /// </summary>
        private bool _alwaysRetryCopy;

        private static readonly bool s_copyInParallel = GetParallelismFromEnvironment();

        /// <summary>
        /// Default milliseconds to wait between necessary retries
        /// </summary>
        private const int RetryDelayMillisecondsDefault = 1000;

        public ITaskItem[] SourceFiles { get; set; }

        public ITaskItem[] SourceFolders { get; set; }

        public ITaskItem DestinationFolder { get; set; }

        /// <summary>
        /// Gets or sets the number of times to attempt to copy, if all previous attempts failed.
        /// Warning: using retries may mask a synchronization problem in your build process.
        /// </summary>
        public int Retries { get; set; } = 10;

        /// <summary>
        /// Gets or sets the delay, in milliseconds, between any necessary retries.
        /// Defaults to <see cref="RetryDelayMillisecondsDefault">RetryDelayMillisecondsDefault</see>
        /// </summary>
        public int RetryDelayMilliseconds { get; set; }

        /// <summary>
        /// Gets or sets a value that indicates whether to use hard links for the copied files
        /// rather than copy the files, if it's possible to do so.
        /// </summary>
        public bool UseHardlinksIfPossible { get; set; }

        /// <summary>
        /// Gets or sets a value that indicates whether to create symbolic links for the copied files
        /// rather than copy the files, if it's possible to do so.
        /// The MSBuildUseSymboliclinksIfPossible env var sets the default; explicit task parameter overrides it.
        /// </summary>
        public bool UseSymboliclinksIfPossible
        {
            get => _useSymboliclinksIfPossible ?? false;
            set
            {
                _useSymboliclinksIfPossible = value;
                _useSymboliclinksIfPossibleExplicitlySet = true;
            }
        }

        private bool? _useSymboliclinksIfPossible;
        private bool _useSymboliclinksIfPossibleExplicitlySet;

        /// <summary>
        /// Fail if unable to create a symbolic or hard link instead of falling back to copy
        /// </summary>
        public bool ErrorIfLinkFails { get; set; }

        public bool SkipUnchangedFiles { get; set; }

        [Output]
        public ITaskItem[] DestinationFiles { get; set; }

        /// <summary>
        /// The subset of files that were successfully copied.
        /// </summary>
        [Output]
        public ITaskItem[] CopiedFiles { get; private set; }

        [Output]
        public bool WroteAtLeastOneFile { get; private set; }

        /// <summary>
        /// Gets or sets a value that indicates whether to overwrite files in the destination
        /// that have the read-only attribute set.
        /// </summary>
        public bool OverwriteReadOnlyFiles { get; set; }

        public bool FailIfNotIncremental { get; set; }

        /// <inheritdoc />
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        #endregion

        /// <summary>
        /// Stop and return (in an undefined state) as soon as possible.
        /// </summary>
        public void Cancel()
        {
            _cancellationTokenSource.Cancel();
        }

        #region ITask Members

        /// <summary>
        /// Method compares two files and returns true if their size and timestamp are identical.
        /// </summary>
        /// <param name="sourceFile">The source file</param>
        /// <param name="destinationFile">The destination file</param>
        private static bool IsMatchingSizeAndTimeStamp(
            FileState sourceFile,
            FileState destinationFile)
        {
            // If the destination doesn't exist, then it is not a matching file.
            if (!destinationFile.FileExists)
            {
                return false;
            }

            if (sourceFile.LastWriteTimeUtcFast != destinationFile.LastWriteTimeUtcFast)
            {
                return false;
            }

            if (sourceFile.Length != destinationFile.Length)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// If MSBUILDALWAYSRETRY is set, also log useful diagnostic information -- as
        /// a warning, so it's easily visible.
        /// </summary>
        private void LogAlwaysRetryDiagnosticFromResources(string messageResourceName, params object[] messageArgs)
        {
            if (_alwaysRetryCopy)
            {
                Log.LogWarningWithCodeFromResources(messageResourceName, messageArgs);
            }
        }

        /// <summary>
        /// Copy one file from source to destination. Create the target directory if necessary and
        /// leave the file read-write.
        /// </summary>
        /// <returns>Return true to indicate success, return false to indicate failure and NO retry, return NULL to indicate retry.</returns>
        private bool? CopyFileWithLogging(
            FileState sourceFileState,
            FileState destinationFileState)
        {
            if (destinationFileState.DirectoryExists)
            {
                Log.LogErrorWithCodeFromResources("Copy.DestinationIsDirectory", sourceFileState.Path.OriginalValue, destinationFileState.Path.OriginalValue);
                return false;
            }

            if (sourceFileState.DirectoryExists)
            {
                // If the source file passed in is actually a directory instead of a file, log a nice
                // error telling the user so.  Otherwise, .NET Framework's File.Copy method will throw
                // an UnauthorizedAccessException saying "access is denied", which is not very useful
                // to the user.
                Log.LogErrorWithCodeFromResources("Copy.SourceIsDirectory", sourceFileState.Path.OriginalValue);
                return false;
            }

            if (!sourceFileState.FileExists)
            {
                Log.LogErrorWithCodeFromResources("Copy.SourceFileNotFound", sourceFileState.Path.OriginalValue);
                return false;
            }

            string destinationFolder = Path.GetDirectoryName(destinationFileState.Path);
            string originalDestinationFolder = Path.GetDirectoryName(destinationFileState.Path.OriginalValue);

            if (!string.IsNullOrEmpty(destinationFolder) && !_directoriesKnownToExist.ContainsKey(destinationFolder))
            {
                if (!FileSystems.Default.DirectoryExists(destinationFolder))
                {
                    if (FailIfNotIncremental)
                    {
                        Log.LogError(CreatesDirectory, originalDestinationFolder);
                        return false;
                    }
                    else
                    {
                        Log.LogMessage(MessageImportance.Normal, CreatesDirectory, originalDestinationFolder);
                        Directory.CreateDirectory(destinationFolder);
                    }
                }

                // It's very common for a lot of files to be copied to the same folder.
                // Eg., "c:\foo\a"->"c:\bar\a", "c:\foo\b"->"c:\bar\b" and so forth.
                // We don't want to check whether this folder exists for every single file we copy. So store which we've checked.
                _directoriesKnownToExist.TryAdd(destinationFolder, true);
            }

            if (FailIfNotIncremental)
            {
                // Before the introduction of AbsolutePath, this logged full paths, so preserve that behavior
                Log.LogError(FileComment, sourceFileState.Path, destinationFileState.Path);
                return false;
            }

            if (OverwriteReadOnlyFiles)
            {
                MakeFileWriteable(destinationFileState, true);
            }

            // We delete the destination first so that the copy below replaces the directory entry
            // instead of writing *through* a hard or symbolic link and modifying whatever the link
            // points at - e.g. a file in the NuGet global packages folder. See #8273.
            bool destinationDeleteAttempted = false;
            if (!Traits.Instance.EscapeHatches.CopyWithoutDelete &&
                destinationFileState.FileExists &&
                !destinationFileState.IsReadOnly)
            {
                FileUtilities.DeleteNoThrow(destinationFileState.Path);
                destinationDeleteAttempted = true;
            }

            bool symbolicLinkCreated = false;
            bool hardLinkCreated = false;
            string errorMessage = string.Empty;

            // Create hard links if UseHardlinksIfPossible is true
            if (UseHardlinksIfPossible)
            {
                TryCopyViaLink(HardLinkComment, MessageImportance.Normal, sourceFileState, destinationFileState, out hardLinkCreated, ref errorMessage, (source, destination, errMessage) => NativeMethods.MakeHardLink(destination, source, ref errorMessage, Log));
                if (!hardLinkCreated)
                {
                    if (UseSymboliclinksIfPossible)
                    {
                        // This is a message for fallback to SymbolicLinks if HardLinks fail when UseHardlinksIfPossible and UseSymboliclinksIfPossible are true
                        // Before the introduction of AbsolutePath, this logged full paths, so preserve that behavior
                        Log.LogMessage(MessageImportance.Normal, RetryingAsSymbolicLink, sourceFileState.Path, destinationFileState.Path, errorMessage);
                    }
                    else
                    {
                        Log.LogMessage(MessageImportance.Normal, RetryingAsFileCopy, sourceFileState.Path, destinationFileState.Path, errorMessage);
                    }
                }
            }

            // Create symbolic link if UseSymboliclinksIfPossible is true and hard link is not created
            if (!hardLinkCreated && UseSymboliclinksIfPossible)
            {
                TryCopyViaLink(SymbolicLinkComment, MessageImportance.Normal, sourceFileState, destinationFileState, out symbolicLinkCreated, ref errorMessage, (source, destination, errMessage) => NativeMethodsShared.MakeSymbolicLink(destination, source, ref errorMessage));
                if (!symbolicLinkCreated)
                {
                    if (!NativeMethodsShared.IsWindows)
                    {
                        errorMessage = Log.FormatResourceString("Copy.NonWindowsLinkErrorMessage", "symlink()", errorMessage);
                    }

                    Log.LogMessage(MessageImportance.Normal, RetryingAsFileCopy, sourceFileState.Path, destinationFileState.Path, errorMessage);
                }
            }

            if (ErrorIfLinkFails && !hardLinkCreated && !symbolicLinkCreated)
            {
                Log.LogErrorWithCodeFromResources("Copy.LinkFailed", sourceFileState.Path, destinationFileState.Path);
                return false;
            }

            // If the link was not created (either because the user didn't want one, or because it couldn't be created)
            // then let's copy the file
            if (!hardLinkCreated && !symbolicLinkCreated)
            {
                // DeleteNoThrow swallows its failures. If the delete above did not actually remove
                // the destination, File.Copy(..., overwrite: true) could write through a surviving
                // link and silently corrupt its target. Refuse instead.
                if (ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15) &&
                    destinationDeleteAttempted &&
                    DestinationCannotBeSafelyOverwritten(destinationFileState.Path))
                {
                    destinationFileState.Reset();

                    if (NativeMethodsShared.IsWindows)
                    {
                        // A failed delete on Windows is usually a sharing violation, which can clear up, so
                        // let DoCopyWithRetries surface it like any other locked destination.
                        throw new IOException(ResourceUtilities.FormatResourceStringStripCodeAndKeyword(
                            "Copy.DestinationNotDeleted",
                            destinationFileState.Path.OriginalValue));
                    }

                    // On Unix, unlink fails for permission reasons that do not change between attempts, so retrying
                    // would only stall the build.
                    Log.LogErrorWithCodeFromResources("Copy.DestinationNotDeleted", destinationFileState.Path.OriginalValue);
                    return false;
                }

                // Do not log a fake command line as well, as it's superfluous, and also potentially expensive
                Log.LogMessage(MessageImportance.Normal, FileComment, sourceFileState.Path, destinationFileState.Path);

                File.Copy(sourceFileState.Path, destinationFileState.Path, true);
            }

            // If the destinationFile file exists, then make sure it's read-write.
            // The File.Copy command copies attributes, but our copy needs to
            // leave the file writeable.
            if (sourceFileState.IsReadOnly)
            {
                destinationFileState.Reset();
                MakeFileWriteable(destinationFileState, false);
            }

            // Files were successfully copied or linked. Those are equivalent here.
            WroteAtLeastOneFile = true;

            return true;
        }

        /// <summary>
        /// Returns true when <paramref name="path"/> survived the attempt to delete it and is a link
        /// that must not be overwritten in place. On Windows, checks for symbolic links, reparse points
        /// and multiple hard links. On Unix, checks for symbolic links only.
        /// </summary>
        /// <remarks>
        /// Checks existence after every attempted delete. Attribute and hard-link checks are only
        /// reached when the destination still exists. The BCL does not expose the hard-link count on
        /// Unix, and a plain file in a directory that is not writable can legitimately be overwritten
        /// in place, so such a file is not refused.
        /// </remarks>
        private static bool DestinationCannotBeSafelyOverwritten(AbsolutePath path)
        {
            if (!FileSystems.Default.FileExists(path))
            {
                // The delete worked. File.Copy will create a fresh directory entry.
                return false;
            }

            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                {
                    // A symbolic link (or another reparse point we must not write through).
                    return true;
                }
            }
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
            {
                // Could not read the attributes; on Windows the hard link check below still applies.
            }

#if FEATURE_WINDOWSINTEROP
            if (NativeMethodsShared.IsWindows)
            {
                return HasMultipleHardLinks(path);
            }
#endif

            return false;
        }

#if FEATURE_WINDOWSINTEROP
        /// <summary>
        /// Returns true when more than one directory entry points at the file's record, i.e. the
        /// file is one of several hard links. Returns true as well when that cannot be determined,
        /// since this is only called when we already failed to delete the destination.
        /// </summary>
        private static unsafe bool HasMultipleHardLinks(string path)
        {
            try
            {
                // Query metadata without requiring read-data access, which may be denied by
                // the destination's sharing mode or ACL even when an in-place copy is allowed.
#pragma warning disable CA1416 // Only reached on Windows; see the caller.
                HANDLE nativeHandle = Windows.Win32.PInvoke.CreateFile(
                    path,
                    0,
                    FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
                    null,
                    FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                    FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                    HANDLE.Null);

                using SafeFileHandle handle = new((IntPtr)nativeHandle.Value, ownsHandle: true);
                return handle.IsInvalid ||
                    !Windows.Win32.PInvoke.GetFileInformationByHandle(
                        (HANDLE)handle.DangerousGetHandle(),
                        out BY_HANDLE_FILE_INFORMATION info) ||
                    info.nNumberOfLinks > 1;
#pragma warning restore CA1416
            }
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
            {
                return true;
            }
        }
#endif

        private void TryCopyViaLink(string linkComment, MessageImportance messageImportance, FileState sourceFileState, FileState destinationFileState, out bool linkCreated, ref string errorMessage, Func<string, string, string, bool> createLink)
        {
            // Do not log a fake command line as well, as it's superfluous, and also potentially expensive
            Log.LogMessage(MessageImportance.Normal, linkComment, sourceFileState.Path, destinationFileState.Path);

            linkCreated = createLink(sourceFileState.Path, destinationFileState.Path, errorMessage);
        }

        /// <summary>
        /// Ensure the read-only attribute on the specified file is off, so
        /// the file is writeable.
        /// </summary>
        private void MakeFileWriteable(FileState file, bool logActivity)
        {
            if (file.FileExists)
            {
                if (file.IsReadOnly)
                {
                    if (logActivity)
                    {
                        Log.LogMessage(MessageImportance.Low, RemovingReadOnlyAttribute, file.Path.OriginalValue);
                    }

                    File.SetAttributes(file.Path, FileAttributes.Normal);
                    file.Reset();
                }
            }
        }

        /// <summary>
        /// Copy the files.
        /// </summary>
        /// <param name="copyFile">Delegate used to copy the files.</param>
        /// <param name="copyInParallel">
        /// Thread parallelism allowed during copies. 1 uses the original algorithm, >1 uses newer algorithm.
        /// </param>
        internal bool Execute(
            CopyFileWithState copyFile,
            bool copyInParallel)
        {
            // If there are no source files then just return success.
            if (IsSourceSetEmpty())
            {
                DestinationFiles = Array.Empty<ITaskItem>();
                CopiedFiles = Array.Empty<ITaskItem>();
                return true;
            }

            if (!(ValidateInputs() && InitializeDestinationFiles()))
            {
                return false;
            }

            // Environment variable stomps on user-requested value if it's set.
            if (TaskEnvironment.GetEnvironmentVariable(AlwaysOverwriteReadOnlyFilesEnvVar) != null)
            {
                OverwriteReadOnlyFiles = true;
            }

            _alwaysRetryCopy = TaskEnvironment.GetEnvironmentVariable(AlwaysRetryEnvVar) != null;

            // Env var sets the default for UseSymboliclinksIfPossible, but explicit task parameter wins.
            if (!_useSymboliclinksIfPossibleExplicitlySet
                && TaskEnvironment.GetEnvironmentVariable("MSBuildUseSymboliclinksIfPossible") != null)
            {
                _useSymboliclinksIfPossible = true;
            }

            // Track successfully copied subset.
            List<ITaskItem> destinationFilesSuccessfullyCopied;

            // Use single-threaded code path when requested or when there is only copy to make
            // (no need to create all the parallel infrastructure for that case).
            bool success = false;

            try
            {
                success = !copyInParallel || DestinationFiles.Length == 1
                    ? CopySingleThreaded(copyFile, out destinationFilesSuccessfullyCopied)
                    : CopyParallel(copyFile, out destinationFilesSuccessfullyCopied);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            // copiedFiles contains only the copies that were successful.
            CopiedFiles = destinationFilesSuccessfullyCopied.ToArray();

            return success && !_cancellationTokenSource.IsCancellationRequested;
        }

        /// <summary>
        /// Original copy code that performs single-threaded copies.
        /// Used for single-file copies and when parallelism is 1.
        /// </summary>
        private bool CopySingleThreaded(
            CopyFileWithState copyFile,
            out List<ITaskItem> destinationFilesSuccessfullyCopied)
        {
            bool success = true;
            destinationFilesSuccessfullyCopied = new List<ITaskItem>(DestinationFiles.Length);

            // Set of files we actually copied and the location from which they were originally copied.  The purpose
            // of this collection is to let us skip copying duplicate files.  We will only copy the file if it
            // either has never been copied to this destination before (key doesn't exist) or if we have copied it but
            // from a different location (value is different.)
            // { dest -> source }
            var filesActuallyCopied = new Dictionary<string, string>(
                DestinationFiles.Length, // Set length to common case of 1:1 source->dest.
                FileUtilities.PathComparer);

            // Now that we have a list of destinationFolder files, copy from source to destinationFolder.
            for (int i = 0; i < SourceFiles.Length && !_cancellationTokenSource.IsCancellationRequested; ++i)
            {
                bool copyComplete = false;
                string sourceSpec = SourceFiles[i].ItemSpec;
                string destSpec = DestinationFiles[i].ItemSpec;

                // Compute absolute paths once - reused for ETW, deduplication dictionary, and FileState
                AbsolutePath sourceAbsolutePath;
                AbsolutePath destAbsolutePath;
                try
                {
                    sourceAbsolutePath = TaskEnvironment.GetAbsolutePath(sourceSpec);
                    destAbsolutePath = TaskEnvironment.GetAbsolutePath(destSpec);
                }
                catch (ArgumentException ex)
                {
                    Log.LogErrorWithCodeFromResources("Copy.Error", sourceSpec, destSpec, ex.Message);
                    success = false;
                    continue;
                }

                MSBuildEventSource.Log.CopyUpToDateStart(destAbsolutePath);
                if (filesActuallyCopied.TryGetValue(destAbsolutePath, out string originalSource))
                {
                    if (originalSource == sourceAbsolutePath)
                    {
                        // Already copied from this location, don't copy again.
                        copyComplete = true;
                    }
                }

                if (!copyComplete)
                {
                    if (DoCopyIfNecessary(new FileState(sourceAbsolutePath), new FileState(destAbsolutePath), copyFile))
                    {
                        filesActuallyCopied[destAbsolutePath] = sourceAbsolutePath;
                        copyComplete = true;
                    }
                    else
                    {
                        success = false;
                    }
                }
                else
                {
                    MSBuildEventSource.Log.CopyUpToDateStop(destAbsolutePath.OriginalValue, true);
                }

                if (copyComplete)
                {
                    SourceFiles[i].CopyMetadataTo(DestinationFiles[i]);
                    destinationFilesSuccessfullyCopied.Add(DestinationFiles[i]);
                }
            }

            return success;
        }

        private static void ParallelCopyTask(object state)
        {
            AutoResetEvent autoResetEvent = (AutoResetEvent)state;
            while (true)
            {
                if (_copyActionQueue.TryDequeue(out Action copyAction))
                {
                    copyAction();
                }
                else
                {
                    autoResetEvent.WaitOne();
                }
            }
        }

        /// <summary>
        /// Parallelize I/O with the same semantics as the single-threaded copy method above.
        /// ResolveAssemblyReferences tends to generate longer and longer lists of files to send
        /// to CopyTask as we get further and further down the dependency graph.
        /// The OS can handle a lot of parallel I/O so let's minimize wall clock time to get
        /// it all done.
        /// </summary>
        private bool CopyParallel(
            CopyFileWithState copyFile,
            out List<ITaskItem> destinationFilesSuccessfullyCopied)
        {
            bool success = true;

            // We must supply the same semantics as the single-threaded version above:
            //
            // - For copy operations in the list that have the same destination, we must
            //   provide for in-order copy attempts that allow re-copying different files
            //   and avoiding copies for later files that match SkipUnchangedFiles semantics.
            //   We must also add a destination file copy item for each attempt.
            // - The order of entries in destinationFilesSuccessfullyCopied must match
            //   the order of entries passed in, along with copied metadata.
            // - Metadata must not be copied to destination item if the copy operation failed.
            //
            // We split the work into different Tasks:
            //
            // - Entries with unique destination file paths each get their own parallel operation.
            // - Each subset of copies into the same destination get their own Task to run
            //   the single-threaded logic in order.
            //
            // At the end we reassemble the result list in the same order as was passed in.

            // Map: Destination path -> indexes in SourceFiles/DestinationItems array indices (ordered low->high).
            var partitionsByDestination = new Dictionary<string, List<int>>(
                DestinationFiles.Length, // Set length to common case of 1:1 source->dest.
                FileUtilities.PathComparer);

            for (int i = 0; i < SourceFiles.Length && !_cancellationTokenSource.IsCancellationRequested; ++i)
            {
                ITaskItem destItem = DestinationFiles[i];
                string destPath = destItem.ItemSpec;
                if (!partitionsByDestination.TryGetValue(destPath, out List<int> sourceIndices))
                {
                    // Use 1 for list length - common case is for no destination overlap.
                    sourceIndices = new List<int>(1);
                    partitionsByDestination[destPath] = sourceIndices;
                }
                sourceIndices.Add(i);
            }

            // Lockless flags updated from each thread - each needs to be a processor word for atomicity.
            var successFlags = new IntPtr[DestinationFiles.Length];

            ConcurrentQueue<List<int>> partitionQueue = new ConcurrentQueue<List<int>>(partitionsByDestination.Values);

            int activeCopyThreads = DefaultCopyParallelism;
            for (int i = 0; i < DefaultCopyParallelism; ++i)
            {
                _copyActionQueue.Enqueue(ProcessPartition);
            }

            InitializeCopyThreads();

            for (int i = 0; i < DefaultCopyParallelism; ++i)
            {
                copyThreadSignals[i].Set();
            }

            _signalCopyTasksCompleted.WaitOne();

            // Assemble an in-order list of destination items that succeeded.
            destinationFilesSuccessfullyCopied = new List<ITaskItem>(DestinationFiles.Length);
            for (int i = 0; i < successFlags.Length; i++)
            {
                if (successFlags[i] != (IntPtr)0)
                {
                    destinationFilesSuccessfullyCopied.Add(DestinationFiles[i]);
                }
            }

            return success;

            void ProcessPartition()
            {
                try
                {
                    while (partitionQueue.TryDequeue(out List<int> partition))
                    {
                        // Cache the previous source absolute path to avoid recomputing it
                        AbsolutePath prevSourceAbsolutePath = default;

                        for (int partitionIndex = 0; partitionIndex < partition.Count && !_cancellationTokenSource.IsCancellationRequested; partitionIndex++)
                        {
                            int fileIndex = partition[partitionIndex];
                            ITaskItem sourceItem = SourceFiles[fileIndex];
                            ITaskItem destItem = DestinationFiles[fileIndex];
                            string sourceSpec = sourceItem.ItemSpec;
                            string destSpec = destItem.ItemSpec;

                            // Compute absolute paths once - reused for ETW, deduplication check, and FileState
                            AbsolutePath sourceAbsolutePath;
                            AbsolutePath destAbsolutePath;
                            try
                            {
                                sourceAbsolutePath = TaskEnvironment.GetAbsolutePath(sourceSpec);
                                destAbsolutePath = TaskEnvironment.GetAbsolutePath(destSpec);
                            }
                            catch (ArgumentException ex)
                            {
                                Log.LogErrorWithCodeFromResources("Copy.Error", sourceSpec, destSpec, ex.Message);
                                success = false;
                                continue;
                            }

                            // Check if we just copied from this location to the destination, don't copy again.
                            MSBuildEventSource.Log.CopyUpToDateStart(destAbsolutePath);
                            bool copyComplete = false;
                            if (partitionIndex > 0)
                            {
                                // Use cached absolute path from previous iteration instead of recomputing
                                copyComplete = sourceAbsolutePath == prevSourceAbsolutePath;
                            }

                            if (!copyComplete)
                            {
                                if (DoCopyIfNecessary(
                                    new FileState(sourceAbsolutePath),
                                    new FileState(destAbsolutePath),
                                    copyFile))
                                {
                                    copyComplete = true;
                                }
                                else
                                {
                                    // Thread race to set outer variable but they race to set the same (false) value.
                                    success = false;
                                }
                            }
                            else
                            {
                                MSBuildEventSource.Log.CopyUpToDateStop(destAbsolutePath.OriginalValue, true);
                            }

                            if (copyComplete)
                            {
                                sourceItem.CopyMetadataTo(destItem);
                                successFlags[fileIndex] = (IntPtr)1;
                            }

                            // Cache for next iteration's duplicate check
                            prevSourceAbsolutePath = sourceAbsolutePath;
                        }
                    }
                }
                finally
                {
                    int count = System.Threading.Interlocked.Decrement(ref activeCopyThreads);
                    if (count == 0)
                    {
                        _signalCopyTasksCompleted.Set();
                    }
                }
            }
        }

        private bool IsSourceSetEmpty()
        {
            return (SourceFiles == null || SourceFiles.Length == 0) && (SourceFolders == null || SourceFolders.Length == 0);
        }

        /// <summary>
        /// Verify that the inputs are correct.
        /// </summary>
        /// <returns>False on an error, implying that the overall copy operation should be aborted.</returns>
        private bool ValidateInputs()
        {
            if (Retries < 0)
            {
                Log.LogErrorWithCodeFromResources("Copy.InvalidRetryCount", Retries);
                return false;
            }

            if (RetryDelayMilliseconds < 0)
            {
                Log.LogErrorWithCodeFromResources("Copy.InvalidRetryDelay", RetryDelayMilliseconds);
                return false;
            }

            // There must be a destination (either files or directory).
            if (DestinationFiles == null && DestinationFolder == null)
            {
                Log.LogErrorWithCodeFromResources("Copy.NeedsDestination", "DestinationFiles", "DestinationFolder");
                return false;
            }

            // There can't be two kinds of destination.
            if (DestinationFiles != null && DestinationFolder != null)
            {
                Log.LogErrorWithCodeFromResources("Copy.ExactlyOneTypeOfDestination", "DestinationFiles", "DestinationFolder");
                return false;
            }

            // SourceFolders and DestinationFiles can't be used together.
            if (SourceFolders != null && DestinationFiles != null)
            {
                Log.LogErrorWithCodeFromResources("Copy.IncompatibleParameters", "SourceFolders", "DestinationFiles");
                return false;
            }

            // If the caller passed in DestinationFiles, then its length must match SourceFiles.
            if (DestinationFiles != null && DestinationFiles.Length != SourceFiles.Length)
            {
                Log.LogErrorWithCodeFromResources("General.TwoVectorsMustHaveSameLength", DestinationFiles.Length, SourceFiles.Length, "DestinationFiles", "SourceFiles");
                return false;
            }

            if (ErrorIfLinkFails && !UseHardlinksIfPossible && !UseSymboliclinksIfPossible)
            {
                Log.LogErrorWithCodeFromResources("Copy.ErrorIfLinkFailsSetWithoutLinkOption");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Set up our list of destination files.
        /// For SourceFiles: Apply DestinationFolder to each SourceFiles item to create a DestinationFiles item.
        /// For SourceFolders: With each SourceFolders item, get the files in the represented directory. Create both SourceFiles and DestinationFiles items.
        /// </summary>
        /// <returns>False if an error occurred, implying aborting the overall copy operation.</returns>
        private bool InitializeDestinationFiles()
        {
            bool isSuccess = true;

            try
            {
                // If the caller passed in DestinationFolder, convert it to DestinationFiles
                if (DestinationFiles == null && SourceFiles != null)
                {
                    DestinationFiles = new ITaskItem[SourceFiles.Length];

                    for (int i = 0; i < SourceFiles.Length; ++i)
                    {
                        // Build the correct path.
                        if (!TryPathOperation(
                                () => Path.Combine(DestinationFolder.ItemSpec, Path.GetFileName(SourceFiles[i].ItemSpec)),
                                SourceFiles[i].ItemSpec,
                                DestinationFolder.ItemSpec,
                                out string destinationFile))
                        {
                            isSuccess = false;
                            break;
                        }

                        // Initialize the destinationFolder item.
                        // ItemSpec is unescaped, and the TaskItem constructor expects an escaped input, so we need to
                        // make sure to re-escape it here.
                        DestinationFiles[i] = new TaskItem(EscapingUtilities.Escape(destinationFile));

                        // Copy meta-data from source to destinationFolder.
                        SourceFiles[i].CopyMetadataTo(DestinationFiles[i]);
                    }
                }

                if (isSuccess && SourceFolders != null && SourceFolders.Length > 0)
                {
                    var sourceFiles = SourceFiles != null ? new List<ITaskItem>(SourceFiles) : new List<ITaskItem>();
                    var destinationFiles = DestinationFiles != null ? new List<ITaskItem>(DestinationFiles) : new List<ITaskItem>();

                    foreach (ITaskItem sourceFolder in SourceFolders)
                    {
                        ArgumentException.ThrowIfNullOrEmpty(sourceFolder.ItemSpec);
                        AbsolutePath src = FileUtilities.NormalizePath(TaskEnvironment.GetAbsolutePath(sourceFolder.ItemSpec));
                        string srcName = Path.GetFileName(src);

                        (string[] filesInFolder, _, _, string globFailure) = FileMatcher.Default.GetFiles(src, "**");
                        if (globFailure != null)
                        {
                            Log.LogMessage(MessageImportance.Low, globFailure);
                        }

                        foreach (string file in filesInFolder)
                        {
                            if (!TryPathOperation(
                                    () => Path.Combine(src, file),
                                    sourceFolder.ItemSpec,
                                    DestinationFolder.ItemSpec,
                                    out string sourceFile))
                            {
                                isSuccess = false;
                                break;
                            }

                            if (!TryPathOperation(
                                    () => Path.Combine(DestinationFolder.ItemSpec, srcName, file),
                                    sourceFolder.ItemSpec,
                                    DestinationFolder.ItemSpec,
                                    out string destinationFile))
                            {
                                isSuccess = false;
                                break;
                            }


                            var item = new TaskItem(EscapingUtilities.Escape(sourceFile));
                            sourceFolder.CopyMetadataTo(item);
                            sourceFiles.Add(item);

                            item = new TaskItem(EscapingUtilities.Escape(destinationFile));
                            sourceFolder.CopyMetadataTo(item);
                            destinationFiles.Add(item);
                        }
                    }

                    SourceFiles = sourceFiles.ToArray();
                    DestinationFiles = destinationFiles.ToArray();
                }
            }
            finally
            {
                if (!isSuccess)
                {
                    // Clear the outputs.
                    DestinationFiles = Array.Empty<ITaskItem>();
                }
            }

            return isSuccess;
        }

        /// <summary>
        /// Tries the path operation. Logs a 'Copy.Error' if an exception is thrown.
        /// </summary>
        /// <param name="operation">The operation.</param>
        /// <param name="src">The source to use for the log message.</param>
        /// <param name="dest">The destination to use for the log message.</param>
        /// <param name="resultPathOperation">The result of the path operation.</param>
        /// <returns></returns>
        private bool TryPathOperation(Func<string> operation, string src, string dest, out string resultPathOperation)
        {
            resultPathOperation = string.Empty;

            try
            {
                resultPathOperation = operation();
            }
            catch (ArgumentException e)
            {
                Log.LogErrorWithCodeFromResources("Copy.Error", src, dest, e.Message);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Copy source to destination, unless SkipUnchangedFiles is true and they are equivalent.
        /// </summary>
        /// <returns>True if the file was copied or, on SkipUnchangedFiles, the file was equivalent.</returns>
        private bool DoCopyIfNecessary(FileState sourceFileState, FileState destinationFileState, CopyFileWithState copyFile)
        {
            bool success = true;

            try
            {
                if (SkipUnchangedFiles && IsMatchingSizeAndTimeStamp(sourceFileState, destinationFileState))
                {
                    // If we got here, then the file's time and size match AND
                    // the user set the SkipUnchangedFiles flag which means we
                    // should skip matching files.
                    Log.LogMessage(
                        MessageImportance.Low,
                        DidNotCopyBecauseOfFileMatch,
                        sourceFileState.Path.OriginalValue,
                        destinationFileState.Path.OriginalValue,
                        "SkipUnchangedFiles",
                        "true");
                    MSBuildEventSource.Log.CopyUpToDateStop(destinationFileState.Path.OriginalValue, true);
                }
                else if (!PathsAreIdentical(sourceFileState, destinationFileState))
                {
                    MSBuildEventSource.Log.CopyUpToDateStop(destinationFileState.Path.OriginalValue, false);
                    if (FailIfNotIncremental)
                    {
                        Log.LogError(FileComment, sourceFileState.Path.OriginalValue, destinationFileState.Path.OriginalValue);
                        success = false;
                    }
                    else
                    {
                        success = DoCopyWithRetries(sourceFileState, destinationFileState, copyFile);
                    }
                }
                else
                {
                    MSBuildEventSource.Log.CopyUpToDateStop(destinationFileState.Path.OriginalValue, true);
                }
            }
            catch (OperationCanceledException)
            {
                success = false;
            }
            catch (PathTooLongException e)
            {
                Log.LogErrorWithCodeFromResources("Copy.Error", sourceFileState.Path.OriginalValue, destinationFileState.Path.OriginalValue, e.Message);
                success = false;
            }
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
            {
                Log.LogErrorWithCodeFromResources("Copy.Error", sourceFileState.Path.OriginalValue, destinationFileState.Path.OriginalValue, e.Message);
                success = false;
            }

            return success;
        }

        /// <summary>
        /// Copy one file with the appropriate number of retries if it fails.
        /// </summary>
        private bool DoCopyWithRetries(FileState sourceFileState, FileState destinationFileState, CopyFileWithState copyFile)
        {
            int retries = 0;

            while (!_cancellationTokenSource.IsCancellationRequested)
            {
                try
                {
                    bool? result = copyFile(sourceFileState, destinationFileState);
                    if (result.HasValue)
                    {
                        return result.Value;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
                {
                    switch (e)
                    {
                        case ArgumentException: // Invalid chars
                        case NotSupportedException: // Colon in the middle of the path
                        case PathTooLongException:
                            throw;
                        case UnauthorizedAccessException:
                        case IOException: // Not clear why we can get one and not the other
                            int code = Marshal.GetHRForException(e);

                            LogAlwaysRetryDiagnosticFromResources("Copy.IOException", e.ToString(), sourceFileState.Path.OriginalValue, destinationFileState.Path.OriginalValue, code);
#if FEATURE_WINDOWSINTEROP
                            // HRESULT_FROM_WIN32(WIN32_ERROR.ERROR_ACCESS_DENIED)
                            if (code == (int)(HRESULT)WIN32_ERROR.ERROR_ACCESS_DENIED)
                            {
                                // ERROR_ACCESS_DENIED can either mean there's an ACL preventing us, or the file has the readonly bit set.
                                // In either case, that's likely not a race, and retrying won't help.
                                // Retrying is mainly for ERROR_SHARING_VIOLATION, where someone else is using the file right now.
                                // However, there is a limited set of circumstances where a copy failure will show up as access denied due
                                // to a failure to reset the readonly bit properly, in which case retrying will succeed.  This seems to be
                                // a pretty edge scenario, but since some of our internal builds appear to be hitting it, provide a secret
                                // environment variable to allow overriding the default behavior and forcing retries in this circumstance as well.
                                // On at least some non-Windows platforms (e.g. macOS https://github.com/dotnet/msbuild/issues/13463), access denied can also indicate a
                                // transient lock conflict (e.g. EACCES from a concurrent clonefile/flock), so we only skip retries for
                                // access denied on Windows.
                                if (!_alwaysRetryCopy && (NativeMethodsShared.IsWindows || !ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_7)))
                                {
                                    throw;
                                }
                                else
                                {
                                    LogAlwaysRetryDiagnosticFromResources("Copy.RetryingOnAccessDenied");
                                }
                            }
                            // HRESULT_FROM_WIN32(WIN32_ERROR.ERROR_INVALID_NAME) -- illegal characters in name
                            else if (code == (int)(HRESULT)WIN32_ERROR.ERROR_INVALID_NAME)
                            {
                                // Invalid characters used in file name; no point retrying.
                                throw;
                            }
#endif

                            if (e is UnauthorizedAccessException)
                            {
                                break;
                            }

                            if (DestinationFolder != null && FileSystems.Default.FileExists(TaskEnvironment.GetAbsolutePath(DestinationFolder.ItemSpec)))
                            {
                                // We failed to create the DestinationFolder because it's an existing file. No sense retrying.
                                // We don't check for this case upstream because it'd be another hit to the filesystem.
                                throw;
                            }

                            break;
                    }

                    if (retries < Retries)
                    {
                        retries++;
                        Log.LogWarningWithCodeFromResources("Copy.Retrying", sourceFileState.Path.OriginalValue,
                            destinationFileState.Path.OriginalValue, retries, RetryDelayMilliseconds, e.Message,
                            LockCheck.GetLockedFileMessage(destinationFileState.Path));

                        // if we have to retry for some reason, wipe the state -- it may not be correct anymore.
                        destinationFileState.Reset();

                        Thread.Sleep(RetryDelayMilliseconds);
                        continue;
                    }
                    else if (Retries > 0)
                    {
                        // Exception message is logged in caller
                        Log.LogErrorWithCodeFromResources("Copy.ExceededRetries", sourceFileState.Path.OriginalValue,
                            destinationFileState.Path.OriginalValue, Retries, LockCheck.GetLockedFileMessage(destinationFileState.Path));
                        throw;
                    }
                    else
                    {
                        throw;
                    }
                }

                if (retries < Retries)
                {
                    retries++;
                    Log.LogWarningWithCodeFromResources("Copy.Retrying", sourceFileState.Path.OriginalValue,
                        destinationFileState.Path.OriginalValue, retries, RetryDelayMilliseconds, String.Empty /* no details */,
                        LockCheck.GetLockedFileMessage(destinationFileState.Path));

                    // if we have to retry for some reason, wipe the state -- it may not be correct anymore.
                    destinationFileState.Reset();

                    Thread.Sleep(RetryDelayMilliseconds);
                }
                else if (Retries > 0)
                {
                    Log.LogErrorWithCodeFromResources("Copy.ExceededRetries", sourceFileState.Path.OriginalValue,
                        destinationFileState.Path.OriginalValue, Retries, LockCheck.GetLockedFileMessage(destinationFileState.Path));
                    return false;
                }
                else
                {
                    return false;
                }
            }

            // Canceling
            return false;
        }

        /// <summary>
        /// Standard entry point.
        /// </summary>
        /// <returns></returns>
        public override bool Execute()
        {
            return Execute(CopyFileWithLogging, s_copyInParallel);
        }

        #endregion

        /// <summary>
        /// Compares two paths to see if they refer to the same file. We can't solve the general
        /// canonicalization problem, so we just compare strings on the full paths.
        /// </summary>
        /// <remarks>
        /// This method has a side effect of canonicalizing the paths before comparison to avoid
        /// false negatives due to different path representations. This operation may throw in certain cases (e.g. invalid paths on Windows).
        /// TODO: refactor this task not to rely on this side effect for correct exception handling and caching
        /// </remarks>
        private static bool PathsAreIdentical(FileState source, FileState destination)
        {
            source.Path = source.Path.GetCanonicalForm();
            destination.Path = destination.Path.GetCanonicalForm();
            return source.Path == destination.Path;
        }

        private static bool GetParallelismFromEnvironment()
        {
            int parallelism = Traits.Instance.CopyTaskParallelism;
            return parallelism != 1;
        }
    }
}
