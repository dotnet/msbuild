// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.ComponentModel;
#if FEATURE_SYSTEM_CONFIGURATION
using System.Configuration;
#endif
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Build.Collections;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Eventing;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.ProjectCache;
using Microsoft.Build.Framework;
using Microsoft.Build.Framework.Telemetry;
using Microsoft.Build.Graph;
using Microsoft.Build.Internal;
using Microsoft.Build.Logging;
using Microsoft.Build.Server;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.Debugging;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Build.Tasks.AssemblyDependency;
using Microsoft.Build.CommandLine.Experimental;
using BinaryLogger = Microsoft.Build.Logging.BinaryLogger;
using ConsoleLogger = Microsoft.Build.Logging.ConsoleLogger;
using FileLogger = Microsoft.Build.Logging.FileLogger;
using ForwardingLoggerRecord = Microsoft.Build.Logging.ForwardingLoggerRecord;
using LoggerDescription = Microsoft.Build.Logging.LoggerDescription;
using SimpleErrorLogger = Microsoft.Build.Logging.SimpleErrorLogger.SimpleErrorLogger;
using TerminalLogger = Microsoft.Build.Logging.TerminalLogger;

#if NETFRAMEWORK
// Use I/O operations from Microsoft.IO.Redist which is generally higher perf
// and also works around https://github.com/dotnet/msbuild/issues/10540.
// Unnecessary on .NET 6+ because the perf improvements are in-box there.
using Microsoft.IO;
using Directory = Microsoft.IO.Directory;
using File = Microsoft.IO.File;
using FileInfo = Microsoft.IO.FileInfo;
using Path = Microsoft.IO.Path;
#endif

#nullable disable

namespace Microsoft.Build.CommandLine
{
    /// <summary>
    /// This class implements the MSBuild.exe command-line application. It processes
    /// command-line arguments and invokes the build engine.
    /// </summary>
    public static partial class MSBuildApp
    {
        /// <summary>
        /// Enumeration of the various ways in which the MSBuild.exe application can exit.
        /// </summary>
        [SuppressMessage("Microsoft.Design", "CA1034:NestedTypesShouldNotBeVisible", Justification = "shipped already")]
        public enum ExitType
        {
            /// <summary>
            /// The application executed successfully.
            /// </summary>
            Success,
            /// <summary>
            /// There was a syntax error in a command line argument.
            /// </summary>
            SwitchError,
            /// <summary>
            /// A command line argument was not valid.
            /// </summary>
            InitializationError,
            /// <summary>
            /// The build failed.
            /// </summary>
            BuildError,
            /// <summary>
            /// A logger aborted the build.
            /// </summary>
            LoggerAbort,
            /// <summary>
            /// A logger failed unexpectedly.
            /// </summary>
            LoggerFailure,
            /// <summary>
            /// The build stopped unexpectedly, for example,
            /// because a child died or hung.
            /// </summary>
            Unexpected,
            /// <summary>
            /// A project cache failed unexpectedly.
            /// </summary>
            ProjectCacheFailure,
            /// <summary>
            /// The client for MSBuild server failed unexpectedly, for example,
            /// because the server process died or hung.
            /// </summary>
            MSBuildClientFailure
        }

        /// <summary>
        /// Whether the static constructor ran successfully.
        /// </summary>
        private static bool s_initialized;

        /// <summary>
        /// The object used to synchronize access to shared build state
        /// </summary>
        private static readonly LockType s_buildLock = new LockType();

        /// <summary>
        /// Whether a build has started.
        /// </summary>
        private static bool s_hasBuildStarted;

        /// <summary>
        /// Event signaled when the build is complete.
        /// </summary>
        private static readonly ManualResetEvent s_buildComplete = new ManualResetEvent(false);

        /// <summary>
        /// Event signaled when the cancel method is complete.
        /// </summary>
        private static readonly ManualResetEvent s_cancelComplete = new ManualResetEvent(true);

        /// <summary>
        /// Cancel when handling Ctrl-C
        /// </summary>
        private static readonly CancellationTokenSource s_buildCancellationSource = new CancellationTokenSource();

        private static readonly char[] s_commaSemicolon = { ',', ';' };

        private static CommandLineParser commandLineParser;

        /// <summary>
        /// Static constructor
        /// </summary>
#pragma warning disable CA1810 // Initialize reference type static fields inline
        static MSBuildApp()
#pragma warning restore CA1810 // Initialize reference type static fields inline
        {
            try
            {
                ////////////////////////////////////////////////////////////////////////////////
                //  Only initialize static fields here, not inline!                           //
                //  This forces the type to initialize in this static constructor and thus    //
                //  any configuration file exceptions can be caught here.                     //
                ////////////////////////////////////////////////////////////////////////////////
                s_exePath = Path.GetDirectoryName(typeof(MSBuildApp).GetAssemblyPath());
                commandLineParser = new CommandLineParser();

                s_initialized = true;
            }
#if FEATURE_SYSTEM_CONFIGURATION
            catch (ConfigurationException ex)
            {
                HandleConfigurationException(ex);
            }
#endif
            catch (Exception ex)
            {
                // Last line of defense: if any type initializer in the startup chain fails
                // (e.g., DebugUtils → FileUtilities → EscapingUtilities), the CLR caches
                // the failure as a TypeInitializationException and re-throws it at every
                // subsequent access. By the time we see it here, the original cause may be
                // buried under multiple TypeInitializationException wrappers or even lost
                // entirely (InnerException == null).
                //
                // Instead of crashing the process with no diagnostics, we:
                //   1. Record crash telemetry (including InnermostExceptionType) so the
                //      root cause is visible in Kusto/Prism.
                //   2. Write a message to stderr so the user sees something.
                //   3. Set s_initialized = false so Main() returns exit code 1 gracefully.
                HandleStaticConstructorException(ex);
            }
        }

        /// <summary>
        /// Static no-op method to force static constructor to run and initialize resources.
        /// This is useful for unit tests.
        /// </summary>
        internal static void Initialize()
        {
        }

#if FEATURE_SYSTEM_CONFIGURATION
        /// <summary>
        /// Dump any exceptions reading the configuration file, nicely
        /// </summary>
        private static void HandleConfigurationException(Exception ex)
        {
            // Error reading the configuration file - eg., unexpected element
            // Since we expect users to edit it to add toolsets, this is not unreasonable to expect
            StringBuilder builder = new StringBuilder();

            Exception exception = ex;
            do
            {
                string message = exception.Message.TrimEnd();

                builder.Append(message);

                // One of the exceptions is missing a period!
                if (message[message.Length - 1] != '.')
                {
                    builder.Append('.');
                }
                builder.Append(' ');

                exception = exception.InnerException;
            }
            while (exception != null);

            Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("InvalidConfigurationFile", builder.ToString()));

            s_initialized = false;
        }
#endif

        /// <summary>
        /// Handles an unexpected exception from the MSBuildApp static constructor.
        /// Records crash telemetry, writes a diagnostic message, and prevents the
        /// process from crashing by setting <see cref="s_initialized"/> to false.
        /// </summary>
        private static void HandleStaticConstructorException(Exception ex)
        {
            try
            {
                // Record and flush immediately — the process may not survive past
                // this point, and TelemetryManager may not be initialized yet.
                CrashTelemetryRecorder.RecordAndFlushCrashTelemetry(
                    ex,
                    CrashExitType.UnhandledException,
                    isUnhandled: false,
                    isCritical: ExceptionHandling.IsCriticalException(ex));
            }
            catch
            {
                // Telemetry must never cause a secondary failure.
            }

            try
            {
                Console.Error.WriteLine("MSBuild could not start: " + ex);
            }
            catch
            {
                // Console may not be available (e.g. redirected to a broken pipe).
            }

            s_initialized = false;
        }

        /// <summary>
        /// This is the entry point for the application.
        /// </summary>
        /// <remarks>
        /// MSBuild no longer runs any arbitrary code (tasks or loggers) on the main thread, so it never needs the
        /// main thread to be in an STA. Accordingly, to avoid ambiguity, we explicitly use the [MTAThread] attribute.
        /// This doesn't actually do any work unless COM interop occurs for some reason.
        /// We use the MultiDomain loader policy because we may create secondary AppDomains and need NGEN images
        /// for our as well as Framework assemblies to be loaded domain neutral so their native images can be used.
        /// See <see cref="NuGetFrameworkWrapper"/>.
        /// </remarks>
        /// <returns>0 on success, 1 on failure</returns>
        [MTAThread]
#if FEATURE_APPDOMAIN
        [LoaderOptimization(LoaderOptimization.MultiDomain)]
#endif
        public static int Main(string[] args)
        {
            // When running on CoreCLR(.NET), insert the command executable path as the first element of the args array.
            // Use the native process path if available.
#if NET
            args = [BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, .. args];
#else
            args = QuotingUtilities.SplitUnquoted(Environment.CommandLine).ToArray();
#endif

            // Setup the console UI.
            using AutomaticEncodingRestorer _ = new();
            SetConsoleUI();

            DebuggerLaunchCheck();

            // Initialize new build telemetry and record start of this build.
            KnownTelemetry.PartialBuildTelemetry = new BuildTelemetry { StartAt = DateTime.UtcNow, IsStandaloneExecution = true };

            // This process may create and own a telemetry session. It does so lazily, right before it builds
            // (see InitializeTelemetryForInProcessBuild), or when it crashes (see CrashTelemetryRecorder).
            TelemetryManager.IsStandaloneProcess = true;

            try
            {
                return RunMain(args);
            }
            finally
            {
                // No-op if no session was created.
                TelemetryManager.Instance.Dispose();
            }
        }

        /// <summary>
        /// Only the entry process and the server node report builds, so worker, task host and RAR nodes don't create a session for builds.
        /// </summary>
        /// <remarks>
        /// The node mode comes from the command line (see <see cref="DebugUtils.GetProcessNodeMode"/>),
        /// so a node mode that is supplied only through a response file is not detected and the process is treated as an entry process.
        /// MSBuild itself always launches nodes with <c>/nodemode:N</c> on the command line.
        /// </remarks>
        internal static bool OwnsProcessTelemetrySession(NodeMode? nodeMode) => nodeMode is null or NodeMode.OutOfProcServerNode;

        /// <summary>
        /// Creates this process's telemetry session right before it runs a build in-process, unless the process doesn't report builds.
        /// </summary>
        /// <remarks>
        /// Creating a session takes about 200 ms and, in automated environments, shutting it down can wait for the network.
        /// So a process that doesn't report a build doesn't create one: worker, task host and RAR nodes (see <see cref="OwnsProcessTelemetrySession"/>),
        /// and the thin client while the MSBuild server runs the build. The client creates its session only if it falls back to building in-process.
        /// This is not done in <see cref="Execute(string[])"/> because tests call it in-process without wanting a session.
        /// </remarks>
        internal static void InitializeTelemetryForInProcessBuild()
        {
            if (OwnsProcessTelemetrySession(DebugUtils.GetProcessNodeMode()))
            {
                TelemetryManager.Instance.Initialize(isStandalone: true);
            }
        }

        private static int RunMain(string[] args)
        {
            // Consume the SDK's server default before routing, so no build sees it.
            bool sdkRequestsServer = ConsumeSdkServerDefault();

            using PerformanceLogEventListener eventListener = PerformanceLogEventListener.Create();

            if (Environment.GetEnvironmentVariable("MSBUILDDUMPPROCESSCOUNTERS") == "1")
            {
                DumpCounters(true /* initialize only */);
            }

            // Perform the single authoritative command-line parse for this process. It yields:
            //   - canRunServer: whether the command line is compatible with hosting the build on the server;
            //   - multiThreaded: the response-file-aware /mt determination (includes the auto-response file,
            //     any project Directory.Build.rsp, @response files, and the multi-threading environment variables);
            //   - shutdownServerAfterBuild: whether the server must tear itself down after this build;
            //   - the gathered switches, which the in-proc build path below reuses so it does not re-parse.
            bool canRunServer = CanRunServerBasedOnCommandLineSwitches(
                args,
                out bool multiThreaded,
                out bool shutdownServerAfterBuild,
                out CommandLineSwitches switchesFromAutoResponseFile,
                out CommandLineSwitches switchesNotFromAutoResponseFile,
                out ServerNotUsedReason? serverDisabled);

            int exitCode;
            bool shouldUseServer = ShouldUseMSBuildServer(multiThreaded, out string serverEnableReason, sdkRequestsServer);
            bool stdOutHatchPreventsServer = Traits.Instance.EscapeHatches.EnsureStdOutForChildNodesIsPrimaryStdout;
            if (
                canRunServer &&
                shouldUseServer &&
                !stdOutHatchPreventsServer)
            {
                Console.CancelKeyPress += Console_CancelKeyPress;

                if (KnownTelemetry.PartialBuildTelemetry is not null)
                {
                    KnownTelemetry.PartialBuildTelemetry.ServerEnableReason = serverEnableReason;
                }
                EnsureWindowsConsoleShutdownHandlersRegistered();

                // Hand the build off to the MSBuild Server client. The server (not this process) decides
                // Server GC for itself from the multiThreaded value we pass through.
                // When shutdownServerAfterBuild is set (a /mt build with node reuse off), the server tears itself down after this build.
                exitCode = ((s_initialized && MSBuildClientApp.Execute(args, multiThreaded, shutdownServerAfterBuild, s_buildCancellationSource.Token) == ExitType.Success) ? 0 : 1);
            }
            else
            {
                // If the server was requested but this build runs in-process instead, record why so the build
                // log explains it. Skip when the server was never requested (an ordinary build logs nothing) or
                // when the client fallback path already recorded a more specific reason (s_serverNotUsed set).
                if (shouldUseServer && s_serverNotUsed is null)
                {
                    // canRunServer here means only the stdout escape hatch blocked the server; otherwise the
                    // switches disabled it and serverDisabled carries the reason.
                    s_serverNotUsed = canRunServer
                        ? new ServerNotUsedReason(
                            ResourceUtilities.FormatResourceStringStripCodeAndKeyword("MSBuildServerReasonStdOutForChildNodes"),
                            ServerNotUsedReasonCodeStdOutRedirected)
                        : serverDisabled;
                }

                // This process builds, so (unless it is a worker, task host or RAR node) it reports the build and needs a telemetry session.
                InitializeTelemetryForInProcessBuild();

                // return 0 on success, non-zero on failure. Reuse the switches already gathered above (when the
                // parse succeeded) so the command line is not parsed a second time; on parse failure they are null
                // and Execute re-parses to surface the error.
                exitCode = ((s_initialized && Execute(args, switchesFromAutoResponseFile, switchesNotFromAutoResponseFile) == ExitType.Success) ? 0 : 1);
            }

            if (Environment.GetEnvironmentVariable("MSBUILDDUMPPROCESSCOUNTERS") == "1")
            {
                DumpCounters(false /* log to console */);
            }

            return exitCode;
        }

        /// <summary>
        /// Returns true if arguments allows or make sense to leverage msbuild server.
        /// </summary>
        /// <remarks>
        /// Will not throw. If arguments processing fails, we will not run it on server - no reason as it will not run any build anyway.
        /// This performs the single authoritative command-line parse for the process: the gathered switches are
        /// returned so the in-proc build path (<see cref="Execute(string[], CommandLineSwitches, CommandLineSwitches)"/>)
        /// can reuse them instead of parsing a second time.
        /// </remarks>
        /// <param name="commandLine">Raw command-line arguments.</param>
        /// <param name="multiThreaded">Set to whether this is a multithreaded (/mt) build, determined from
        /// the fully-parsed switches (which expand response files - including any project <c>Directory.Build.rsp</c> -
        /// and honor the multi-threading environment variables) using the same logic as the in-proc build path.</param>
        /// <param name="shutdownServerAfterBuild">Set to <see langword="true"/> when the server should tear itself
        /// down after this build instead of staying resident for reuse.</param>
        /// <param name="switchesFromAutoResponseFile">The gathered response-file switches (auto-response file plus any
        /// project <c>Directory.Build.rsp</c>), or <see langword="null"/> if parsing failed.</param>
        /// <param name="switchesNotFromAutoResponseFile">The gathered command-line/environment switches, or
        /// <see langword="null"/> if parsing failed.</param>
        /// <param name="serverDisabled">When the return value is <see langword="false"/>, the localized,
        /// human-readable reason the switches preclude MSBuild Server (e.g. node reuse disabled) paired with a
        /// stable reason code; <see langword="null"/> when the server can run.</param>
        private static bool CanRunServerBasedOnCommandLineSwitches(
            string[] commandLine,
            out bool multiThreaded,
            out bool shutdownServerAfterBuild,
            out CommandLineSwitches switchesFromAutoResponseFile,
            out CommandLineSwitches switchesNotFromAutoResponseFile,
            out ServerNotUsedReason? serverDisabled)
        {
            bool canRunServer = true;
            multiThreaded = false;
            shutdownServerAfterBuild = false;
            switchesFromAutoResponseFile = null;
            switchesNotFromAutoResponseFile = null;
            serverDisabled = null;
            bool switchesFullyGathered = false;
            try
            {
                commandLineParser.GatherAllSwitches(
                    commandLine,
                    s_globalMessagesToLogInBuildLoggers,
                    out switchesFromAutoResponseFile,
                    out switchesNotFromAutoResponseFile,
                    out string fullCommandLine,
                    out s_exeName);

                CommandLineSwitches commandLineSwitches = CombineSwitchesRespectingPriority(switchesFromAutoResponseFile, switchesNotFromAutoResponseFile, fullCommandLine);
                if (commandLineParser.CheckAndGatherProjectAutoResponseFile(switchesFromAutoResponseFile, commandLineSwitches, false, fullCommandLine))
                {
                    commandLineSwitches = CombineSwitchesRespectingPriority(switchesFromAutoResponseFile, switchesNotFromAutoResponseFile, fullCommandLine);
                }

                UpdateResponseFileTelemetry();

                // From here the switches are fully gathered (including any project Directory.Build.rsp), so the
                // in-proc build path can safely reuse them - and the gather's response-file bookkeeping
                // (commandLineParser.IncludedResponseFiles) stays intact - even if a validation step below throws.
                // ProcessProjectSwitch only resolves/validates the project path (it can throw on an ambiguous or
                // missing project) and reads no further response files, so the flag is set before it runs to keep
                // the gathered switches on those error paths instead of forcing Execute to re-read response files.
                switchesFullyGathered = true;

                string projectFile = ResolveProjectPathAgainstLogicalCurrentDirectory(
                    ProcessProjectSwitch(
                        commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Project],
                        commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.IgnoreProjectExtensions],
                        Directory.GetFiles));

                // Determine multithreaded mode from the fully-parsed switches (which include any
                // response-file-provided switches) using the same logic as the in-proc build path.
                multiThreaded = IsMultiThreadedEnabled(commandLineSwitches, Traits.IsSdkMultiThreadedDefault);

                bool nodeReuse = ProcessNodeReuseSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.NodeReuse]);

                // These switches are fundamentally incompatible with hosting the build in a separate server
                // process (help/version produce immediate output, -nodeMode is itself a node, and a binary-log
                // "project" is replayed, not built), so they always disqualify the server.
                bool serverIncompatibleSwitch =
                    commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.Help] ||
                    commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.NodeMode) ||
                    commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.Version] ||
                    FileUtilities.IsBinaryLogFilename(projectFile);

                // Node reuse being disabled normally disqualifies the server. The exception is a multithreaded (/mt)
                // build: it requires the server purely to enable Server GC, so it uses a short-lived server instead
                // of falling back in-process.
                bool nodeReuseDisqualifies = !nodeReuse && !multiThreaded;

                if (serverIncompatibleSwitch)
                {
                    canRunServer = false;
                    serverDisabled = new ServerNotUsedReason(
                        ResourceUtilities.FormatResourceStringStripCodeAndKeyword("MSBuildServerReasonIncompatibleInvocation"),
                        ServerNotUsedReasonCodeIncompatibleInvocation);
                    if (KnownTelemetry.PartialBuildTelemetry is not null)
                    {
                        KnownTelemetry.PartialBuildTelemetry.ServerFallbackReason = "Arguments";
                    }
                }
                else if (nodeReuseDisqualifies)
                {
                    canRunServer = false;
                    serverDisabled = new ServerNotUsedReason(
                        ResourceUtilities.FormatResourceStringStripCodeAndKeyword("MSBuildServerReasonNodeReuseDisabled"),
                        ServerNotUsedReasonCodeNodeReuseDisabled);
                    if (KnownTelemetry.PartialBuildTelemetry is not null)
                    {
                        KnownTelemetry.PartialBuildTelemetry.ServerFallbackReason = "Arguments";
                    }
                }

                // When /mt forced the server on despite node reuse being disabled, the server must not persist
                // past this build (a "short-lived" server: fresh process, torn down afterward).
                shutdownServerAfterBuild = canRunServer && multiThreaded && !nodeReuse;
            }
            catch (Exception ex)
            {
                CommunicationsUtilities.Trace($"Unexpected exception during command line parsing. Can not determine if it is allowed to use Server. Fall back to old behavior. Exception: {ex}");
                serverDisabled = new ServerNotUsedReason(
                    ResourceUtilities.FormatResourceStringStripCodeAndKeyword("MSBuildServerReasonIncompatibleInvocation"),
                    ServerNotUsedReasonCodeCommandLineParseError);
                if (KnownTelemetry.PartialBuildTelemetry is not null)
                {
                    KnownTelemetry.PartialBuildTelemetry.ServerFallbackReason = "ErrorParsingCommandLine";
                }
                canRunServer = false;

                if (!switchesFullyGathered)
                {
                    // Gathering itself did not complete (e.g. a malformed @response file); discard the partial
                    // results so the in-proc path re-parses from scratch and surfaces the error exactly as it
                    // would without the server check. When the switches were fully gathered and only a later
                    // validation step threw, keep them so Execute reuses the single parse and surfaces the error
                    // with consistent response-file state.
                    switchesFromAutoResponseFile = null;
                    switchesNotFromAutoResponseFile = null;
                }
            }

            return canRunServer;
        }

        /// <summary>
        /// Returns true if MSBuild Server should be used for this invocation.
        /// </summary>
        /// <remarks>
        /// Decision tree:
        /// <list type="bullet">
        ///   <item><c>MSBUILDUSESERVER=1</c> → use server (existing explicit opt-in).</item>
        ///   <item>The SDK's <c>auto</c> value (consumed before this point) → use server, like <c>1</c>.</item>
        ///   <item><c>MSBUILDUSESERVER</c> set to any other non-empty value (e.g. <c>0</c>, <c>false</c>) →
        ///         do NOT use server (explicit opt-out, takes precedence over -mt). Only <c>1</c> opts in,
        ///         matching the pre-existing "only <c>1</c> enables the server" semantics.</item>
        ///   <item><c>MSBUILDUSESERVER</c> unset AND this is a <c>-mt</c> (multithreaded) build → use server.
        ///         Rationale: <c>-mt</c> already shares process state, so server reuse adds little risk while
        ///         recovering per-invocation warm-up cost. See <see href="https://github.com/dotnet/msbuild/issues/9379">#9379</see>.</item>
        ///   <item>Otherwise → no server (existing default).</item>
        /// </list>
        /// </remarks>
        /// <param name="isMultiThreaded">Whether this is a multithreaded (<c>-mt</c>) build, as determined by the
        /// authoritative response-file-aware parse in <see cref="CanRunServerBasedOnCommandLineSwitches"/>.</param>
        /// <param name="serverEnableReason">Telemetry-friendly reason: "EnvVar", "ImpliedByMt", or empty when not enabled.</param>
        /// <param name="sdkRequestsServer">Whether the .NET SDK requested the server for this invocation with
        /// <c>MSBUILDUSESERVER=auto</c>, as returned by <see cref="ConsumeSdkServerDefault"/>.</param>
        /// <returns>True if server should be used.</returns>
        internal static bool ShouldUseMSBuildServer(bool isMultiThreaded, out string serverEnableReason, bool sdkRequestsServer = false)
        {
            serverEnableReason = string.Empty;
            string envVar = Environment.GetEnvironmentVariable(Traits.UseMSBuildServerEnvVarName);

            if (envVar == "1" || (sdkRequestsServer && string.IsNullOrEmpty(envVar)))
            {
                serverEnableReason = "EnvVar";
                return true;
            }

            // Any explicit non-empty MSBUILDUSESERVER value other than "1" opts out (e.g. "0", "false").
            // Only a genuinely unset/empty value falls through to the implicit -mt opt-in, preserving the
            // pre-existing rule that only "1" engages the server.
            if (!string.IsNullOrEmpty(envVar))
            {
                return false;
            }

            // Implicit opt-in via -mt. -mt is itself experimental and opt-in (MSBUILDUSESERVER=0 remains the
            // explicit escape hatch), so it does not need a separate opt-out gate.
            if (isMultiThreaded)
            {
                serverEnableReason = "ImpliedByMt";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Consumes the .NET SDK's <c>MSBUILDUSESERVER=auto</c> default before routing. <c>auto</c> requests the
        /// server for this invocation only; clearing it keeps it from tasks, child processes and server builds.
        /// Older MSBuild versions treat <c>auto</c> as an opt-out because only <c>1</c> enables the server.
        /// </summary>
        /// <returns>True if the SDK requested the server for this invocation.</returns>
        internal static bool ConsumeSdkServerDefault()
        {
            if (Environment.GetEnvironmentVariable(Traits.UseMSBuildServerEnvVarName) == "auto")
            {
                Environment.SetEnvironmentVariable(Traits.UseMSBuildServerEnvVarName, null);
                return true;
            }

            return false;
        }


        /// <summary>
        /// Append output file with elapsedTime
        /// </summary>
        /// <comments>
        /// This is a non-supported feature to facilitate timing multiple runs
        /// </comments>
        private static void AppendOutputFile(string path, long elapsedTime)
        {
            if (!FileSystems.Default.FileExists(path))
            {
                using StreamWriter sw = File.CreateText(path);
                sw.WriteLine(elapsedTime);
            }
            else
            {
                using StreamWriter sw = File.AppendText(path);
                sw.WriteLine(elapsedTime);
            }
        }

        /// <summary>
        /// Dump process counters in parseable format.
        /// These can't be gotten after the process ends, so log them here.
        /// These are for the current process only: remote nodes are not counted.
        /// </summary>
        /// <comments>
        /// Because some of these counters give bogus results or are poorly defined,
        /// we only dump counters if an undocumented environment variable is set.
        /// Also, the strings are not localized.
        /// Before execution, this is called with initialize only, causing counters to get called with NextValue() to
        /// initialize them.
        /// </comments>
        private static void DumpCounters(bool initializeOnly)
        {
            using Process currentProcess = Process.GetCurrentProcess();

            if (!initializeOnly)
            {
                Console.WriteLine("\n{0}{1}{0}", new string('=', 41 - ("Process".Length / 2)), "Process");
                Console.WriteLine("||{0,50}|{1,20:N0}|{2,8}|", "Peak Working Set", currentProcess.PeakWorkingSet64, "bytes");
                Console.WriteLine("||{0,50}|{1,20:N0}|{2,8}|", "Peak Paged Memory", currentProcess.PeakPagedMemorySize64, "bytes"); // Not very useful one
                Console.WriteLine("||{0,50}|{1,20:N0}|{2,8}|", "Peak Virtual Memory", currentProcess.PeakVirtualMemorySize64, "bytes"); // Not very useful one
                Console.WriteLine("||{0,50}|{1,20:N0}|{2,8}|", "Peak Privileged Processor Time", currentProcess.PrivilegedProcessorTime.TotalMilliseconds, "ms");
                Console.WriteLine("||{0,50}|{1,20:N0}|{2,8}|", "Peak User Processor Time", currentProcess.UserProcessorTime.TotalMilliseconds, "ms");
                Console.WriteLine("||{0,50}|{1,20:N0}|{2,8}|", "Peak Total Processor Time", currentProcess.TotalProcessorTime.TotalMilliseconds, "ms");

                Console.WriteLine("{0}{0}", new string('=', 41));
            }

#if FEATURE_PERFORMANCE_COUNTERS
            // Now some Windows performance counters

            // First get the instance name of this process, in order to look them up.
            // Generally, the instance names, such as "msbuild" and "msbuild#2" are non deterministic; we want this process.
            // Don't use the "ID Process" counter out of the "Process" category, as it doesn't use the same naming scheme
            // as the .NET counters. However, the "Process ID" counter out of the ".NET CLR Memory" category apparently uses
            // the same scheme as the other .NET categories.
            string currentInstance = null;
            PerformanceCounterCategory processCategory = new PerformanceCounterCategory("Process");
            foreach (string instance in processCategory.GetInstanceNames())
            {
                using PerformanceCounter counter = new PerformanceCounter(".NET CLR Memory", "Process ID", instance, true);
                try
                {
                    if ((int)counter.RawValue == EnvironmentUtilities.CurrentProcessId)
                    {
                        currentInstance = instance;
                        break;
                    }
                }
                catch (InvalidOperationException) // Instance 'WmiApSrv' does not exist in the specified Category. (??)
                {
                }
            }

            foreach (PerformanceCounterCategory category in PerformanceCounterCategory.GetCategories())
            {
                DumpAllInCategory(currentInstance, category, initializeOnly);
            }
#endif
        }

#if FEATURE_PERFORMANCE_COUNTERS
        /// <summary>
        /// Dumps all counters in the category
        /// </summary>
        private static void DumpAllInCategory(string currentInstance, PerformanceCounterCategory category, bool initializeOnly)
        {
            if (category.CategoryName.IndexOf("remoting", StringComparison.OrdinalIgnoreCase) != -1) // not interesting
            {
                return;
            }

            PerformanceCounter[] counters;
            try
            {
                counters = category.GetCounters(currentInstance);
            }
            catch (InvalidOperationException)
            {
                // This is a system-wide category, ignore those
                return;
            }

            if (!initializeOnly)
            {
                Console.WriteLine("\n{0}{1}{0}", new string('=', 41 - (category.CategoryName.Length / 2)), category.CategoryName);
            }

            foreach (PerformanceCounter counter in counters)
            {
                DumpCounter(counter, initializeOnly);
            }

            if (!initializeOnly)
            {
                Console.WriteLine("{0}{0}", new string('=', 41));
            }
        }

        /// <summary>
        /// Dumps one counter
        /// </summary>
        private static void DumpCounter(PerformanceCounter counter, bool initializeOnly)
        {
            try
            {
                if (counter.CounterName.IndexOf("not displayed", StringComparison.OrdinalIgnoreCase) != -1)
                {
                    return;
                }

                float value = counter.NextValue();

                if (!initializeOnly)
                {
                    string friendlyCounterType = GetFriendlyCounterType(counter.CounterType, counter.CounterName);

                    // At least some (such as % in GC; maybe all) "%" counters are already multiplied by 100. So we don't do that here.

                    // Show decimal places if meaningful
                    string valueFormat = value < 10 ? "{0,20:N2}" : "{0,20:N0}";

                    string valueString = string.Format(CultureInfo.CurrentCulture, valueFormat, value);

                    Console.WriteLine("||{0,50}|{1}|{2,8}|", counter.CounterName, valueString, friendlyCounterType);
                }
            }
            catch (InvalidOperationException) // Instance 'WmiApSrv' does not exist in the specified Category. (??)
            {
            }
        }

        /// <summary>
        /// Gets a friendly representation of the counter units
        /// </summary>
        private static string GetFriendlyCounterType(PerformanceCounterType type, string name)
        {
            if (name.IndexOf("bytes", StringComparison.OrdinalIgnoreCase) != -1)
            {
                return "bytes";
            }

            if (name.IndexOf("threads", StringComparison.OrdinalIgnoreCase) != -1)
            {
                return "threads";
            }

            switch (type)
            {
                case PerformanceCounterType.ElapsedTime:
                case PerformanceCounterType.AverageTimer32:
                    return "s";

                case PerformanceCounterType.Timer100Ns:
                case PerformanceCounterType.Timer100NsInverse:
                    return "100ns";

                case PerformanceCounterType.SampleCounter:
                case PerformanceCounterType.AverageCount64:
                case PerformanceCounterType.NumberOfItems32:
                case PerformanceCounterType.NumberOfItems64:
                case PerformanceCounterType.NumberOfItemsHEX32:
                case PerformanceCounterType.NumberOfItemsHEX64:
                case PerformanceCounterType.RateOfCountsPerSecond32:
                case PerformanceCounterType.RateOfCountsPerSecond64:
                case PerformanceCounterType.CountPerTimeInterval32:
                case PerformanceCounterType.CountPerTimeInterval64:
                case PerformanceCounterType.CounterTimer:
                case PerformanceCounterType.CounterTimerInverse:
                case PerformanceCounterType.CounterMultiTimer:
                case PerformanceCounterType.CounterMultiTimerInverse:
                case PerformanceCounterType.CounterDelta32:
                case PerformanceCounterType.CounterDelta64:
                    return "#";

                case PerformanceCounterType.CounterMultiTimer100Ns:
                case PerformanceCounterType.CounterMultiTimer100NsInverse:
                case PerformanceCounterType.RawFraction:
                case PerformanceCounterType.SampleFraction:
                    return "%";

                case PerformanceCounterType.AverageBase:
                case PerformanceCounterType.RawBase:
                case PerformanceCounterType.SampleBase:
                case PerformanceCounterType.CounterMultiBase:
                default:
                    return "?";
            }
        }
#endif
        /// <summary>
        /// Launch debugger if it's requested by environment variable "MSBUILDDEBUGONSTART".
        /// </summary>
        private static void DebuggerLaunchCheck()
        {
            if (Debugger.IsAttached)
            {
                return;
            }

            switch (Environment.GetEnvironmentVariable("MSBUILDDEBUGONSTART"))
            {
#if FEATURE_DEBUG_LAUNCH
                case "1":
                case "4" when s_isServerNode:
                    Debugger.Launch();
                    break;
                case "3":
                    // Value "3" debugs the main MSBuild process but skips debugging child TaskHost processes
                    if (!DebugUtils.IsInTaskHostNode())
                    {
                        Debugger.Launch();
                    }
                    break;
#endif
                case "2":
                    // Sometimes easier to attach rather than deal with JIT prompt
                    Console.WriteLine($"Waiting for debugger to attach ({EnvironmentUtilities.ProcessPath} PID {EnvironmentUtilities.CurrentProcessId}).  Press enter to continue...");
                    Console.ReadLine();

                    break;

                case "5" when s_isServerNode:
                    // The server has connected and redirected its output, but cannot read the client's stdin.
                    Console.WriteLine($"Waiting for debugger to attach ({EnvironmentUtilities.ProcessPath} PID {EnvironmentUtilities.CurrentProcessId}).");
                    Console.Out.Flush();
                    while (!Debugger.IsAttached)
                    {
                        Thread.Sleep(100);
                    }
                    break;
            }
        }

        /// <summary>
        /// Orchestrates the execution of the application, and is also responsible
        /// for top-level error handling.
        /// </summary>
        /// <param name="commandLine">The command line to process. The first argument
        /// on the command line is assumed to be the name/path of the executable, and
        /// is ignored.</param>
        /// <returns>A value of type ExitType that indicates whether the build succeeded,
        /// or the manner in which it failed.</returns>
        public static ExitType Execute(string[] commandLine) => Execute(commandLine, null, null);

        /// <summary>
        /// Orchestrates the execution of the application, optionally reusing command-line switches
        /// that have already been gathered (e.g. by the MSBuild Server eligibility check in
        /// <see cref="Main"/>) so the command line is not parsed a second time.
        /// </summary>
        /// <param name="commandLine">The command line to process. The first argument
        /// on the command line is assumed to be the name/path of the executable, and
        /// is ignored.</param>
        /// <param name="preGatheredSwitchesFromAutoResponseFile">Switches already gathered from response files
        /// (auto-response file plus any project <c>Directory.Build.rsp</c>), or <see langword="null"/> to gather here.</param>
        /// <param name="preGatheredSwitchesNotFromAutoResponseFile">Switches already gathered from the command line
        /// (and environment), or <see langword="null"/> to gather here. Must be non-null iff
        /// <paramref name="preGatheredSwitchesFromAutoResponseFile"/> is non-null.</param>
        /// <returns>A value of type ExitType that indicates whether the build succeeded,
        /// or the manner in which it failed.</returns>
        internal static ExitType Execute(
            string[] commandLine,
            CommandLineSwitches preGatheredSwitchesFromAutoResponseFile,
            CommandLineSwitches preGatheredSwitchesNotFromAutoResponseFile)
        {
            // Consume the SDK's default before evaluating projects or launching any build nodes.
            // A server receives it from the client per request, not in its startup environment.
            bool sdkMultiThreadedDefault = Traits.IsSdkMultiThreadedDefault;
            if (sdkMultiThreadedDefault)
            {
                Environment.SetEnvironmentVariable(Traits.EnableMultiThreadedEnvVarName, null);
            }

            DebuggerLaunchCheck();

            // Resets the build completion event, signaling that a new build process is starting.
            s_buildComplete.Reset();

            // Initialize new build telemetry and record start of this build, if not initialized already
            KnownTelemetry.PartialBuildTelemetry ??= new BuildTelemetry { StartAt = DateTime.UtcNow };

            // Indicate to the engine that it can toss extraneous file content
            // when it loads microsoft.*.targets. We can't do this in the general case,
            // because tasks in the build can (and occasionally do) load MSBuild format files
            // with our OM and modify and save them. They'll never do this for Microsoft.*.targets, though,
            // and those form the great majority of our unnecessary memory use.
            string oldMSBuildLoadMicrosoftTargetsReadOnly = Environment.GetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly");
            Environment.SetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly", "true");

            ArgumentException.ThrowIfNullOrEmpty(commandLine);

            AppDomain.CurrentDomain.UnhandledException += DebugUtils.UnhandledExceptionHandler;

            ExitType exitType = ExitType.Success;

            ConsoleCancelEventHandler cancelHandler = Console_CancelKeyPress;

            TextWriter preprocessWriter = null;
            TextWriter targetsWriter = null;
            try
            {
                if (MSBuildEventSource.Log.IsEnabled())
                {
                    MSBuildEventSource.Log.MSBuildExeStart(string.Join(" ", commandLine));
                }

                Console.CancelKeyPress += cancelHandler;

                EnsureWindowsConsoleShutdownHandlersRegistered();

                // check the operating system the code is running on
                VerifyThrowSupportedOS();

                // reset the application state for this new build. When we are reusing switches already gathered by
                // the MSBuild Server eligibility check in Main, skip this: ResetBuildState clears the parser's
                // response-file bookkeeping (IncludedResponseFiles / SwitchesFromResponseFiles), which is normally
                // repopulated by the GatherAllSwitches call below - but on the reuse path that call is skipped, so
                // clearing it here would discard the bookkeeping the in-proc path still needs (e.g. for the
                // "switches read from response file" notice). The single gather in Main already reset this state.
                if (preGatheredSwitchesFromAutoResponseFile is null)
                {
                    ResetBuildState();
                }

                // process the detected command line switches -- gather build information, take action on non-build switches, and
                // check for non-trivial errors
                string projectFile = null;
                string[] targets = [];
                string toolsVersion = null;
                Dictionary<string, string> globalProperties = null;
                Dictionary<string, string> restoreProperties = null;
                ILogger[] loggers = Array.Empty<ILogger>();
                LoggerVerbosity verbosity = LoggerVerbosity.Normal;
                LoggerVerbosity originalVerbosity = LoggerVerbosity.Normal;
                List<DistributedLoggerRecord> distributedLoggerRecords = null;
#if FEATURE_XML_SCHEMA_VALIDATION
                bool needToValidateProject = false;
                string schemaFile = null;
#endif
                int cpuCount = 1;
                bool multiThreaded = false;
                bool precompute = false;
                bool enableNodeReuse = true;
                bool detailedSummary = false;
                ISet<string> warningsAsErrors = null;
                ISet<string> warningsNotAsErrors = null;
                ISet<string> warningsAsMessages = null;
                bool enableRestore = Traits.Instance.EnableRestoreFirst;
                ProfilerLogger profilerLogger = null;
                bool enableProfiler = false;
                bool interactive = false;
                ProjectIsolationMode isolateProjects = ProjectIsolationMode.False;
                GraphBuildOptions graphBuildOptions = null;
                bool lowPriority = false;
                string[] inputResultsCaches = null;
                string outputResultsCache = null;
                bool question = false;
                bool isTaskInputLoggingRequired = false;
                bool isBuildCheckEnabled = false;
                string[] getProperty = [];
                string[] getItem = [];
                string[] getTargetResult = [];
                string getResultOutputFile = string.Empty;
                BuildResult result = null;
                FilteredBinlogReplay filteredReplay = null;
#if FEATURE_REPORTFILEACCESSES
                bool reportFileAccesses = false;
#endif

                CommandLineSwitches switchesFromAutoResponseFile;
                CommandLineSwitches switchesNotFromAutoResponseFile;
                bool switchesAlreadyGathered;
                if (preGatheredSwitchesFromAutoResponseFile is not null)
                {
                    // The MSBuild Server eligibility check in Main already gathered every switch (including any
                    // project Directory.Build.rsp). Reuse that single parse instead of re-reading response files.
                    switchesFromAutoResponseFile = preGatheredSwitchesFromAutoResponseFile;
                    switchesNotFromAutoResponseFile = preGatheredSwitchesNotFromAutoResponseFile;
                    switchesAlreadyGathered = true;
                }
                else
                {
                    commandLineParser.GatherAllSwitches(commandLine, s_globalMessagesToLogInBuildLoggers, out switchesFromAutoResponseFile, out switchesNotFromAutoResponseFile, out _, out s_exeName);
                    switchesAlreadyGathered = false;
                }

                bool buildCanBeInvoked = ProcessCommandLineSwitches(
                                            switchesFromAutoResponseFile,
                                            switchesNotFromAutoResponseFile,
                                            sdkMultiThreadedDefault,
                                            ref projectFile,
                                            ref targets,
                                            ref toolsVersion,
                                            ref globalProperties,
                                            ref loggers,
                                            ref verbosity,
                                            ref originalVerbosity,
                                            ref distributedLoggerRecords,
#if FEATURE_XML_SCHEMA_VALIDATION
                                            ref needToValidateProject,
                                            ref schemaFile,
#endif
                                            ref cpuCount,
                                            ref multiThreaded,
                                            ref precompute,
                                            ref enableNodeReuse,
                                            ref preprocessWriter,
                                            ref targetsWriter,
                                            ref detailedSummary,
                                            ref warningsAsErrors,
                                            ref warningsNotAsErrors,
                                            ref warningsAsMessages,
                                            ref enableRestore,
                                            ref interactive,
                                            ref profilerLogger,
                                            ref enableProfiler,
                                            ref restoreProperties,
                                            ref isolateProjects,
                                            ref graphBuildOptions,
                                            ref inputResultsCaches,
                                            ref outputResultsCache,
#if FEATURE_REPORTFILEACCESSES
                                            ref reportFileAccesses,
#endif
                                            ref lowPriority,
                                            ref question,
                                            ref isTaskInputLoggingRequired,
                                            ref isBuildCheckEnabled,
                                            ref getProperty,
                                            ref getItem,
                                            ref getTargetResult,
                                            ref getResultOutputFile,
                                            ref filteredReplay,
                                            recursing: false,
                                            string.Join(" ", commandLine),
                                            switchesAlreadyGathered);

                UpdateResponseFileTelemetry();
                CommandLineSwitches.SwitchesFromResponseFiles = null;

                if (buildCanBeInvoked)
                {
                    // Unfortunately /m isn't the default, and we are not yet brave enough to make it the default.
                    // However we want to give a hint to anyone who is building single proc without realizing it that there
                    // is a better way.
                    // Only display the message if /m isn't provided
                    if (cpuCount == 1 && FileUtilities.IsSolutionFilename(projectFile) && verbosity > LoggerVerbosity.Minimal
                        && switchesNotFromAutoResponseFile[CommandLineSwitches.ParameterizedSwitch.MaxCPUCount].Length == 0
                        && switchesFromAutoResponseFile[CommandLineSwitches.ParameterizedSwitch.MaxCPUCount].Length == 0
                        && preprocessWriter != null
                        && targetsWriter != null)
                    {
                        Console.WriteLine(ResourceUtilities.GetResourceString("PossiblyOmittedMaxCPUSwitch"));
                    }

                    if (preprocessWriter != null && !BuildEnvironmentHelper.Instance.RunningTests)
                    {
                        // Indicate to the engine that it can NOT toss extraneous file content: we want to
                        // see that in preprocessing/debugging
                        Environment.SetEnvironmentVariable("MSBUILDLOADALLFILESASWRITEABLE", "1");
                    }

                    DateTime t1 = DateTime.Now;

                    bool outputPropertiesItemsOrTargetResults = getProperty.Length > 0 || getItem.Length > 0 || getTargetResult.Length > 0;

                    // If the primary file passed to MSBuild is a .binlog file, play it back into passed loggers
                    // as if a build is happening
                    if (filteredReplay is not null)
                    {
                        ILogger[] replayLoggers = distributedLoggerRecords
                            .Select(record => record.CentralLogger)
                            .Where(logger => logger is not null)
                            .Concat(loggers)
                            .ToArray();
                        exitType = filteredReplay.Replay(replayLoggers, cpuCount, s_buildCancellationSource.Token)
                            ? ExitType.Success
                            : ExitType.BuildError;
                    }
                    else if (FileUtilities.IsBinaryLogFilename(projectFile))
                    {
                        ReplayBinaryLog(projectFile, loggers, distributedLoggerRecords, cpuCount, isBuildCheckEnabled);
                    }
                    else if (outputPropertiesItemsOrTargetResults && FileUtilities.IsSolutionFilename(projectFile))
                    {
                        exitType = ExitType.BuildError;
                        CommandLineSwitchException.Throw("SolutionBuildInvalidForCommandLineEvaluation",
                            getProperty.Length > 0 ? "getProperty" :
                            getItem.Length > 0 ? "getItem" :
                            "getTargetResult");
                    }
                    else if ((getProperty.Length > 0 || getItem.Length > 0) && (targets is null || targets.Length == 0))
                    {
                        try
                        {
                            using (ProjectCollection collection = new(globalProperties, loggers, ToolsetDefinitionLocations.Default))
                            {
                                // globalProperties collection contains values only from CommandLine at this stage populated by ProcessCommandLineSwitches
                                collection.PropertiesFromCommandLine = [.. globalProperties.Keys];

                                // -getProperty/-getItem without a target only read data produced by the early
                                // evaluation passes, so stop evaluation as soon as the requested data is available
                                // instead of running a full evaluation. Property values are final after the
                                // Properties pass; items require the Items pass. This skips the later passes
                                // (using-tasks and target registration) entirely. Gated behind change wave 18.10
                                // so the historical full-evaluation behavior can be restored if needed.
                                // A ProjectInstance (an uncached evaluation snapshot) is used rather than a Project
                                // because this is a read-only "evaluate, read, discard" scenario and partial
                                // evaluation is only supported on ProjectInstance.
                                ProjectEvaluationStage evaluationStage =
                                    ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_10)
                                        ? (getItem.Length == 0 ? ProjectEvaluationStage.Properties : ProjectEvaluationStage.Items)
                                        : ProjectEvaluationStage.Full;

                                ProjectInstance project = ProjectInstance.FromFile(projectFile, new ProjectOptions
                                {
                                    ProjectCollection = collection,
                                    GlobalProperties = globalProperties,
                                    ToolsVersion = toolsVersion,
                                    EvaluationStage = evaluationStage,
                                });

                                if (getResultOutputFile.Length == 0)
                                {
                                    exitType = OutputPropertiesAfterEvaluation(getProperty, getItem, project, Console.Out);
                                }
                                else
                                {
                                    using (var streamWriter = new StreamWriter(getResultOutputFile))
                                    {
                                        exitType = OutputPropertiesAfterEvaluation(getProperty, getItem, project, streamWriter);
                                    }
                                }
                                collection.LogBuildFinishedEvent(exitType == ExitType.Success);
                            }
                        }
                        catch (InvalidProjectFileException ex)
                        {
                            // ProjectInstance evaluation logs semantic evaluation errors through the collection's
                            // loggers, but a pre-evaluation failure (for example malformed project XML) throws
                            // before any logging occurs. Surface the latter in canonical format so the CLI still
                            // reports the project load error (for example MSB4025) rather than failing silently.
                            if (!ex.HasBeenLogged)
                            {
                                Console.WriteLine($"MSBUILD : error {ex.ErrorCode}: {ex.Message}");
                            }

                            exitType = ExitType.BuildError;
                        }
                    }
                    else // regular build
                    {
                        // if everything checks out, and sufficient information is available to start building
                        if (
                            !BuildProject(
                                projectFile,
                                targets,
                                toolsVersion,
                                globalProperties,
                                restoreProperties,
                                loggers,
                                verbosity,
                                distributedLoggerRecords.ToArray(),
#if FEATURE_XML_SCHEMA_VALIDATION
                                needToValidateProject, schemaFile,
#endif
                                    cpuCount,
                                    multiThreaded,
                                    precompute,
                                    enableNodeReuse,
                                    preprocessWriter,
                                    targetsWriter,
                                    detailedSummary,
                                    warningsAsErrors,
                                    warningsNotAsErrors,
                                    warningsAsMessages,
                                    enableRestore,
                                    profilerLogger,
                                    enableProfiler,
                                    interactive,
                                    isolateProjects,
                                    graphBuildOptions,
                                    lowPriority,
                                    question,
                                    isTaskInputLoggingRequired,
                                    isBuildCheckEnabled,
                                    inputResultsCaches,
                                    outputResultsCache,
                                    saveProjectResult: outputPropertiesItemsOrTargetResults,
                                    ref result,
#if FEATURE_REPORTFILEACCESSES
                                    reportFileAccesses,
#endif
                                    commandLine))
                        {
                            exitType = ExitType.BuildError;
                        }
                    } // end of build

                    DateTime t2 = DateTime.Now;

                    TimeSpan elapsedTime = t2.Subtract(t1);

                    string timerOutputFilename = Environment.GetEnvironmentVariable("MSBUILDTIMEROUTPUTS");

                    if (outputPropertiesItemsOrTargetResults && targets?.Length > 0 && result is not null)
                    {
                        if (getResultOutputFile.Length == 0)
                        {
                            exitType = OutputBuildInformationInJson(result, getProperty, getItem, getTargetResult, loggers, exitType, Console.Out);
                        }
                        else
                        {
                            using (var streamWriter = new StreamWriter(getResultOutputFile))
                            {
                                exitType = OutputBuildInformationInJson(result, getProperty, getItem, getTargetResult, loggers, exitType, streamWriter);
                            }
                        }
                    }

                    if (filteredReplay is null && !string.IsNullOrEmpty(timerOutputFilename))
                    {
                        AppendOutputFile(timerOutputFilename, (long)elapsedTime.TotalMilliseconds);
                    }
                }
                else
                {
                    // if there was no need to start the build e.g. because /help was triggered
                    // do nothing
                }
            }
            /**********************************************************************************************************************
             * WARNING: Do NOT add any more catch blocks below! Exceptions should be caught as close to their point of origin as
             * possible, and converted into one of the known exceptions. The code that causes an exception best understands the
             * reason for the exception, and only that code can provide the proper error message. We do NOT want to display
             * messages from unknown exceptions, because those messages are most likely neither localized, nor composed in the
             * canonical form with the correct prefix.
             *********************************************************************************************************************/
            // handle switch errors
            catch (CommandLineSwitchException e)
            {
                if (commandLineParser.IncludedResponseFiles.Count > 0)
                {
                    PrintResponseFileNotices();
                }

                Console.WriteLine(e.Message);
                Console.WriteLine();
                // prompt user to display help for proper switch usage
                ShowHelpPrompt();

                exitType = ExitType.SwitchError;
            }
            // handle configuration exceptions: problems reading toolset information from msbuild.exe.config or the registry
            catch (InvalidToolsetDefinitionException e)
            {
                // Brief prefix to indicate that it's a configuration failure, and provide the "error" indication
                Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("ConfigurationFailurePrefixNoErrorCode", e.ErrorCode, e.Message));

                exitType = ExitType.InitializationError;
            }
            // handle initialization failures
            catch (InitializationException e)
            {
                Console.WriteLine(e.Message);

                exitType = ExitType.InitializationError;
            }
            // handle polite logger failures: don't dump the stack or trigger watson for these
            catch (LoggerException e)
            {
                // display the localized message from the outer exception in canonical format
                if (e.ErrorCode != null)
                {
                    // Brief prefix to indicate that it's a logger failure, and provide the "error" indication
                    Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("LoggerFailurePrefixNoErrorCode", e.ErrorCode, e.Message));
                }
                else
                {
                    // Brief prefix to indicate that it's a logger failure, adding a generic error code to make sure
                    // there's something for the user to look up in the documentation
                    Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("LoggerFailurePrefixWithErrorCode", e.Message));
                }

                if (e.InnerException != null)
                {
                    // write out exception details -- don't bother triggering Watson, because most of these exceptions will be coming
                    // from buggy loggers written by users
                    Console.WriteLine(e.InnerException.ToString());
                }

                exitType = ExitType.LoggerAbort;
                RecordCrashTelemetry(e, exitType);
            }
            // handle logger failures (logger bugs)
            catch (InternalLoggerException e)
            {
                if (!e.InitializationException)
                {
                    // display the localized message from the outer exception in canonical format
                    Console.WriteLine($"MSBUILD : error {e.ErrorCode}: {e.Message}");
#if DEBUG
                    Console.WriteLine("This is an unhandled exception from a logger -- PLEASE OPEN A BUG AGAINST THE LOGGER OWNER.");
#endif
                    // write out exception details -- don't bother triggering Watson, because most of these exceptions will be coming
                    // from buggy loggers written by users
                    Console.WriteLine(e.InnerException.ToString());

                    exitType = ExitType.LoggerFailure;
                }
                else
                {
                    Console.WriteLine(
                        $"MSBUILD : error {e.ErrorCode}: {e.Message}{(e.InnerException != null ? $" {e.InnerException.Message}" : "")}");
                    exitType = ExitType.InitializationError;
                }

                RecordCrashTelemetry(e, exitType);
            }
#pragma warning disable CS0618 // Microsoft.Build.Experimental.ProjectCache.ProjectCacheException is obsolete, but we need to support both namespaces for now
            catch (Exception e) when (e is ProjectCacheException || e is Microsoft.Build.Experimental.ProjectCache.ProjectCacheException)
            {

                ProjectCacheException pce = e as ProjectCacheException;
                Microsoft.Build.Experimental.ProjectCache.ProjectCacheException exppce = e as Microsoft.Build.Experimental.ProjectCache.ProjectCacheException;

                Console.WriteLine($"MSBUILD : error {pce?.ErrorCode ?? exppce?.ErrorCode}: {e.Message}");

#if DEBUG
                if (!(pce?.HasBeenLoggedByProjectCache ?? exppce.HasBeenLoggedByProjectCache) && e.InnerException != null)
                {
                    Console.WriteLine("This is an unhandled exception from a project cache -- PLEASE OPEN A BUG AGAINST THE PROJECT CACHE OWNER.");
                }
#endif

                if (e.InnerException is not null)
                {
                    Console.WriteLine(e.InnerException.ToString());
                }

                exitType = ExitType.ProjectCacheFailure;
                RecordCrashTelemetry(e, exitType);
            }
#pragma warning restore CS0618 // Type is obsolete
            catch (BuildAbortedException e)
            {
                Console.WriteLine(
                    $"MSBUILD : error {e.ErrorCode}: {e.Message}{(e.InnerException != null ? $" {e.InnerException.Message}" : string.Empty)}");

                exitType = ExitType.Unexpected;
                RecordCrashTelemetry(e, exitType);
            }
            catch (PathTooLongException e)
            {
                Console.WriteLine(
                    $"{e.Message}{(e.InnerException != null ? $" {e.InnerException.Message}" : string.Empty)}");

                exitType = ExitType.Unexpected;
                RecordCrashTelemetry(e, exitType);
            }
            // handle fatal errors
            catch (Exception e)
            {
                // display a generic localized message for the user
                Console.WriteLine("{0}\r\n{1}", AssemblyResources.GetString("FatalError"), e.ToString());
#if DEBUG
                Console.WriteLine("This is an unhandled exception in MSBuild Engine -- PLEASE OPEN A BUG AGAINST THE MSBUILD TEAM.\r\n{0}", e.ToString());
#endif
                RecordCrashTelemetry(e, ExitType.Unexpected, isUnhandled: true);

                // rethrow, in case Watson is enabled on the machine -- if not, the CLR will write out exception details
                // allow the build lab to set an env var to avoid jamming the build
                if (Environment.GetEnvironmentVariable("MSBUILDDONOTLAUNCHDEBUGGER") != "1")
                {
                    throw;
                }
            }
            finally
            {
                CrashTelemetryRecorder.FlushCrashTelemetry();

                s_buildComplete.Set();
                Console.CancelKeyPress -= cancelHandler;

                // Wait for any pending cancel, so that we get any remaining messages
                s_cancelComplete.WaitOne();

                NativeMethodsShared.RestoreConsoleMode(s_originalConsoleMode);

                Environment.SetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly", oldMSBuildLoadMicrosoftTargetsReadOnly);

                preprocessWriter?.Dispose();
                targetsWriter?.Dispose();

                if (MSBuildEventSource.Log.IsEnabled())
                {
                    MSBuildEventSource.Log.MSBuildExeStop(string.Join(" ", commandLine));
                }
            }
            /**********************************************************************************************************************
             * WARNING: Do NOT add any more catch blocks above!
             *********************************************************************************************************************/

            return exitType;
        }

        /// <summary>
        /// Records crash telemetry data for later emission.
        /// </summary>
        private static void RecordCrashTelemetry(Exception exception, ExitType exitType, bool isUnhandled = false)
        {
            // Convert from MSBuildApp.ExitType to CrashExitType (names match).
            if (!Enum.TryParse<CrashExitType>(exitType.ToString(), out CrashExitType crashExitType))
            {
                crashExitType = CrashExitType.Unknown;
            }

            CrashTelemetryRecorder.RecordCrashTelemetry(
                exception,
                crashExitType,
                isUnhandled,
                ExceptionHandling.IsCriticalException(exception),
                ProjectCollection.Version?.ToString(),
                NativeMethodsShared.FrameworkName,
                BuildEnvironmentState.GetHostName(),
                isStandaloneExecution: !s_isNodeMode);
        }

        private static ExitType OutputPropertiesAfterEvaluation(string[] getProperty, string[] getItem, ProjectInstance project, TextWriter outputStream)
        {
            // Special case if the user requests exactly one property: skip json formatting
            if (getProperty.Length == 1 && getItem.Length == 0)
            {
                outputStream.WriteLine(project.GetPropertyValue(getProperty[0]));
            }
            else
            {
                JsonOutputFormatter jsonOutputFormatter = new();
                jsonOutputFormatter.AddPropertiesInJsonFormat(getProperty, property => project.GetPropertyValue(property));
                jsonOutputFormatter.AddItemInstancesInJsonFormat(getItem, project);
                outputStream.WriteLine(jsonOutputFormatter.ToString());
            }

            outputStream.Flush();

            return ExitType.Success;
        }

        private static ExitType OutputBuildInformationInJson(BuildResult result, string[] getProperty, string[] getItem, string[] getTargetResult, ILogger[] loggers, ExitType exitType, TextWriter outputStream)
        {
            ProjectInstance builtProject = result.ProjectStateAfterBuild;

            ILogger logger = loggers.FirstOrDefault(l => l is SimpleErrorLogger);
            if (logger is not null)
            {
                exitType = exitType == ExitType.Success && (logger as SimpleErrorLogger).HasLoggedErrors ? ExitType.BuildError : exitType;
            }

            if (builtProject is null)
            {
                // Build failed; do not proceed
                Console.Error.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("BuildFailedWithPropertiesItemsOrTargetResultsRequested"));
            }
            // Special case if the user requests exactly one property: skip the json formatting
            else if (getProperty.Length == 1 && getItem.Length == 0 && getTargetResult.Length == 0)
            {
                outputStream.WriteLine(builtProject.GetPropertyValue(getProperty[0]));
            }
            else
            {
                JsonOutputFormatter jsonOutputFormatter = new();
                jsonOutputFormatter.AddPropertiesInJsonFormat(getProperty, property => builtProject.GetPropertyValue(property));
                jsonOutputFormatter.AddItemInstancesInJsonFormat(getItem, builtProject);
                jsonOutputFormatter.AddTargetResultsInJsonFormat(getTargetResult, result);
                outputStream.WriteLine(jsonOutputFormatter.ToString());
            }

            outputStream.Flush();

            return exitType;
        }

        /// <summary>
        /// Handler for when CTRL-C or CTRL-BREAK is called.
        /// CTRL-BREAK means "die immediately"
        /// CTRL-C means "try to stop work and exit cleanly"
        /// </summary>
        private static void Console_CancelKeyPress(object sender, ConsoleCancelEventArgs e)
        {
            if (e.SpecialKey == ConsoleSpecialKey.ControlBreak)
            {
                Environment.Exit(1); // the process will now be terminated rudely
            }

            e.Cancel = true; // do not terminate rudely

            QueueGracefulShutdownFromExternalConsoleSignal();
        }

        /// <summary>
        /// Begins the same graceful cancellation path as Ctrl+C, for signals that do not go through
        /// <see cref="Console.CancelKeyPress"/> (e.g. Windows Restart Manager / installer shutdown via
        /// <c>CTRL_CLOSE_EVENT</c>, <c>CTRL_LOGOFF_EVENT</c>, <c>CTRL_SHUTDOWN_EVENT</c>).
        /// </summary>
        private static void QueueGracefulShutdownFromExternalConsoleSignal()
        {
            if (s_buildCancellationSource.IsCancellationRequested)
            {
                return;
            }

            s_buildCancellationSource.Cancel();

            // The OS takes a lock in
            // kernel32.dll!_SetConsoleCtrlHandler, so if a task
            // waits for that lock somehow before quitting, it would hang
            // because we're in it here. One way a task can end up here is
            // by calling Microsoft.Win32.SystemEvents.Initialize.
            // So do our work asynchronously so we can return immediately.
            // We're already on a threadpool thread anyway.
            WaitCallback callback = delegate
            {
                try
                {
                    s_cancelComplete.Reset();

                    // If the build is already complete, just exit.
                    if (s_buildComplete.WaitOne(0))
                    {
                        s_cancelComplete.Set();
                        return;
                    }

                    // If the build has already started (or already finished), we will cancel it
                    // If the build has not yet started, it will cancel itself, because
                    // we set alreadyCalled=1
                    bool hasBuildStarted;
                    lock (s_buildLock)
                    {
                        hasBuildStarted = s_hasBuildStarted;
                    }

                    if (hasBuildStarted)
                    {
                        BuildManager.DefaultBuildManager.CancelAllSubmissions();
                        s_buildComplete.WaitOne();
                    }

                    // Worker nodes never set s_hasBuildStarted, so they must be told to shut down explicitly.
                    // Both calls are no-ops when the corresponding node type is not running in this process.
                    if (s_isNodeMode && !s_isServerNode)
                    {
                        OutOfProcNode.RequestExternalShutdown();
                        OutOfProcTaskHostNode.RequestExternalShutdown();
                    }

                    s_cancelComplete.Set(); // This will release our main Execute method so we can finally exit.
                }
                finally
                {
                    // Server node shall terminate after it received CancelKey press.
                    if (s_isServerNode)
                    {
                        // Environment.Exit skips the finally block of Main, so the server saves or uploads its telemetry here.
                        // This is bounded by the shutdown budget, and a second call from Main waits for this one instead of repeating it.
                        TelemetryManager.Instance.Dispose();

                        Environment.Exit(0); // the process can now be terminated as everything has already been gracefully cancelled.
                    }
                }
            };

            ThreadPoolExtensions.QueueThreadPoolWorkItemWithCulture(callback, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        }

        /// <summary>
        /// Registers a console ctrl handler on Windows so that Restart Manager / installer shutdown
        /// (<c>CTRL_CLOSE_EVENT</c>, <c>CTRL_LOGOFF_EVENT</c>, <c>CTRL_SHUTDOWN_EVENT</c>) triggers the
        /// same graceful cancellation path as Ctrl+C. No-op on non-Windows.
        /// </summary>
        private static void EnsureWindowsConsoleShutdownHandlersRegistered()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return;
            }

            s_consoleCtrlHandler = ConsoleCtrlHandler;
            SetConsoleCtrlHandler(s_consoleCtrlHandler, Add: true);
        }

#if NETFRAMEWORK || NETCOREAPP
        private static ConsoleCtrlHandlerDelegate s_consoleCtrlHandler;

        private delegate bool ConsoleCtrlHandlerDelegate(uint dwCtrlType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerDelegate handler, bool Add);

        private static bool ConsoleCtrlHandler(uint dwCtrlType)
        {
            // CTRL_CLOSE_EVENT (2), CTRL_LOGOFF_EVENT (5), CTRL_SHUTDOWN_EVENT (6) - Restart Manager / installer
            if (dwCtrlType is 2 or 5 or 6)
            {
                QueueGracefulShutdownFromExternalConsoleSignal();
                return true; // We handled it
            }

            return false;
        }
#endif

        /// <summary>
        /// Clears out any state accumulated from previous builds, and resets
        /// member data in preparation for a new build.
        /// </summary>
        private static void ResetBuildState()
        {
            commandLineParser.ResetGatheringSwitchesState();
            s_globalMessagesToLogInBuildLoggers.Clear();

            if (s_originalProcessPriority is { } originalProcessPriority)
            {
                try
                {
                    using Process currentProcess = Process.GetCurrentProcess();
                    currentProcess.PriorityClass = originalProcessPriority;
                    s_originalProcessPriority = null;
                }
                // Restoring priority can fail due to platform permissions; priority changes are best effort.
                catch (Win32Exception) { }
            }
        }

        private static void UpdateResponseFileTelemetry()
        {
            if (KnownTelemetry.PartialBuildTelemetry is not null)
            {
                KnownTelemetry.PartialBuildTelemetry.ResponseFileUsed = commandLineParser.IncludedResponseFiles.Count > 0;
            }
        }

        /// <summary>
        /// The location of the application executable.
        /// </summary>
        /// <remarks>
        /// Initialized in the static constructor. See comment there.
        /// </remarks>
        private static readonly string s_exePath; // Do not initialize

        /// <summary>
        /// Name of the exe (presumably msbuild.exe)
        /// </summary>
        private static string s_exeName;

        /// <summary>
        /// Default name for the msbuild log file
        /// </summary>
        private const string msbuildLogFileName = "msbuild.log";

        /// <summary>
        /// List of messages to be sent to the logger when it is attached
        /// </summary>
        private static readonly List<BuildManager.DeferredBuildMessage> s_globalMessagesToLogInBuildLoggers = new();

        /// <summary>
        /// The process priority to restore after a low-priority build.
        /// </summary>
        private static ProcessPriorityClass? s_originalProcessPriority;

        /// <summary>
        /// The original console output mode if we changed it as part of initialization.
        /// </summary>
        private static uint? s_originalConsoleMode = null;

        /// <summary>
        /// Initializes the build engine, and starts the project building.
        /// </summary>
        /// <returns>true, if build succeeds</returns>
        [SuppressMessage("Microsoft.Maintainability", "CA1506:AvoidExcessiveClassCoupling", Justification = "Not going to refactor it right now")]
        internal static bool BuildProject(
            string projectFile,
            string[] targets,
            string toolsVersion,
            Dictionary<string, string> globalProperties,
            Dictionary<string, string> restoreProperties,
            ILogger[] loggers,
            LoggerVerbosity verbosity,
            DistributedLoggerRecord[] distributedLoggerRecords,
#if FEATURE_XML_SCHEMA_VALIDATION
            bool needToValidateProject,
            string schemaFile,
#endif
            int cpuCount,
            bool multiThreaded,
            bool precompute,
            bool enableNodeReuse,
            TextWriter preprocessWriter,
            TextWriter targetsWriter,
            bool detailedSummary,
            ISet<string> warningsAsErrors,
            ISet<string> warningsNotAsErrors,
            ISet<string> warningsAsMessages,
            bool enableRestore,
            ProfilerLogger profilerLogger,
            bool enableProfiler,
            bool interactive,
            ProjectIsolationMode isolateProjects,
            GraphBuildOptions graphBuildOptions,
            bool lowPriority,
            bool question,
            bool isTaskAndTargetItemLoggingRequired,
            bool isBuildCheckEnabled,
            string[] inputResultsCaches,
            string outputResultsCache,
            bool saveProjectResult,
            ref BuildResult result,
#if FEATURE_REPORTFILEACCESSES
            bool reportFileAccesses,
#endif
            string[] commandLine)
        {
            if (FileUtilities.IsVCProjFilename(projectFile) || FileUtilities.IsDspFilename(projectFile))
            {
                InitializationException.Throw(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("XMake.ProjectUpgradeNeededToVcxProj", projectFile), null);
            }

            if (multiThreaded && ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_12))
            {
                // Requests are created after BeginBuild enters the sentinel, so resolve the project path now.
                projectFile = FileUtilities.NormalizePath(projectFile);
            }

            bool success = true;

            ProjectCollection projectCollection = null;
            bool onlyLogCriticalEvents = false;

            try
            {
                List<ForwardingLoggerRecord> remoteLoggerRecords = new List<ForwardingLoggerRecord>();
                foreach (DistributedLoggerRecord distRecord in distributedLoggerRecords)
                {
                    remoteLoggerRecords.Add(new ForwardingLoggerRecord(distRecord.CentralLogger, distRecord.ForwardingLoggerDescription));
                }

                // Targeted perf optimization for the case where we only have our own parallel console logger, and verbosity is quiet. In such a case
                // we know we won't emit any messages except for errors and warnings, so the engine should not bother even logging them.
                // Telling the engine to not bother logging non-critical messages means that typically it can avoid loading any resources in the successful
                // build case.
                if (loggers.Length == 1 &&
                    remoteLoggerRecords.Count == 0 &&
                    verbosity == LoggerVerbosity.Quiet &&
                    loggers[0].Parameters != null &&
                    loggers[0].Parameters.IndexOf("ENABLEMPLOGGING", StringComparison.OrdinalIgnoreCase) != -1 &&
                    loggers[0].Parameters.IndexOf("V=", StringComparison.OrdinalIgnoreCase) == -1 &&                // Console logger could have had a verbosity
                    loggers[0].Parameters.IndexOf("VERBOSITY=", StringComparison.OrdinalIgnoreCase) == -1)          // override with the /clp switch
                {
                    // Must be exactly the console logger, not a derived type like the file logger.
                    Type t1 = loggers[0].GetType();
                    Type t2 = typeof(ConsoleLogger);
                    if (t1 == t2)
                    {
                        onlyLogCriticalEvents = true;
                    }
                }

                // HACK HACK: this enables task parameter logging.
                // This is a hack for now to make sure the perf hit only happens
                // on diagnostic. This should be changed to pipe it through properly,
                // perhaps as part of a fuller tracing feature.
                bool logTaskInputs = verbosity == LoggerVerbosity.Diagnostic || isTaskAndTargetItemLoggingRequired;

                if (!logTaskInputs)
                {
                    foreach (var logger in loggers)
                    {
                        if (logger.Parameters != null &&
                            (logger.Parameters.IndexOf("V=DIAG", StringComparison.OrdinalIgnoreCase) != -1 ||
                             logger.Parameters.IndexOf("VERBOSITY=DIAG", StringComparison.OrdinalIgnoreCase) != -1))
                        {
                            logTaskInputs = true;
                            break;
                        }
                    }
                }

                if (!logTaskInputs)
                {
                    foreach (var logger in distributedLoggerRecords)
                    {
                        if (logger.CentralLogger?.Parameters != null &&
                            (logger.CentralLogger.Parameters.IndexOf("V=DIAG", StringComparison.OrdinalIgnoreCase) != -1 ||
                             logger.CentralLogger.Parameters.IndexOf("VERBOSITY=DIAG", StringComparison.OrdinalIgnoreCase) != -1))
                        {
                            logTaskInputs = true;
                            break;
                        }
                    }
                }

                ToolsetDefinitionLocations toolsetDefinitionLocations = ToolsetDefinitionLocations.Default;

                bool isPreprocess = preprocessWriter != null;
                bool isTargets = targetsWriter != null;

                ILogger[] evaluationLoggers =
                    [
                        // all of the loggers that are single-node only
                        .. loggers,
                        // all of the central loggers for multi-node systems. These need to be resilient to multiple calls
                        // to Initialize. Filter out null loggers (e.g., DistributedFileLogger uses null central logger).
                        .. distributedLoggerRecords.Select(d => d.CentralLogger).Where(l => l is not null)
                    ];

                projectCollection = new ProjectCollection(
                    globalProperties,
                    // When using the switch -preprocess, the project isn't built. No logger is needed to pass to avoid the crash when loading project.
                    isPreprocess ? null : evaluationLoggers,
                    null,
                    toolsetDefinitionLocations,
                    cpuCount,
                    onlyLogCriticalEvents,
                    enableTargetOutputLogging: isTaskAndTargetItemLoggingRequired,
                    loadProjectsReadOnly: !isPreprocess,
                    useAsynchronousLogging: true,
                    reuseProjectRootElementCache: s_isServerNode,
                    parseConfigDirectory: Path.GetDirectoryName(Path.GetFullPath(projectFile)));

                // globalProperties collection contains values only from CommandLine at this stage populated by ProcessCommandLineSwitches
                projectCollection.PropertiesFromCommandLine = [.. globalProperties.Keys];

                if (toolsVersion != null && !projectCollection.ContainsToolset(toolsVersion))
                {
                    ThrowInvalidToolsVersionInitializationException(projectCollection.Toolsets, toolsVersion);
                }

                bool isSolution = FileUtilities.IsSolutionFilename(projectFile);

#if FEATURE_XML_SCHEMA_VALIDATION
                // If the user has requested that the schema be validated, do that here.
                if (needToValidateProject && !isSolution)
                {
                    Microsoft.Build.Evaluation.Project project = projectCollection.LoadProject(projectFile, globalProperties, toolsVersion);
                    Microsoft.Build.Evaluation.Toolset toolset = projectCollection.GetToolset(toolsVersion ?? project.ToolsVersion);

                    if (toolset == null)
                    {
                        ThrowInvalidToolsVersionInitializationException(projectCollection.Toolsets, project.ToolsVersion);
                    }

                    ProjectSchemaValidationHandler.VerifyProjectSchema(projectFile, schemaFile, toolset.ToolsPath);

                    // If there are schema validation errors, an InitializationException is thrown, so if we get here,
                    // we can safely assume that the project successfully validated.
                    projectCollection.UnloadProject(project);
                }
#endif

                if (isPreprocess)
                {
                    success = false;

                    // TODO: Support /preprocess for solution files. https://github.com/dotnet/msbuild/issues/7697
                    if (isSolution)
                    {
                        Console.WriteLine(ResourceUtilities.GetResourceString("UnsupportedSwitchForSolutionFiles"), CommandLineSwitches.ParameterizedSwitch.Preprocess);
                    }
                    else
                    {
                        Project project = projectCollection.LoadProject(projectFile, globalProperties, toolsVersion);

                        project.SaveLogicalProject(preprocessWriter);

                        projectCollection.UnloadProject(project);

                        success = true;
                    }
                }

                if (isTargets && success)
                {
                    success = false;

                    // TODO: Support /targets for solution files. https://github.com/dotnet/msbuild/issues/7697
                    if (isSolution)
                    {
                        Console.WriteLine(ResourceUtilities.GetResourceString("UnsupportedSwitchForSolutionFiles"), CommandLineSwitches.ParameterizedSwitch.Targets);
                    }
                    else
                    {
                        success = PrintTargets(projectFile, toolsVersion, globalProperties, targetsWriter, projectCollection);
                    }
                }

                if (!isPreprocess && !isTargets)
                {
                    success = false;
                    BuildParameters parameters = new BuildParameters(projectCollection);

                    // By default we log synchronously to the console for compatibility with previous versions,
                    // but it is slightly slower
                    if (!string.Equals(Environment.GetEnvironmentVariable("MSBUILDLOGASYNC"), "1", StringComparison.Ordinal))
                    {
                        parameters.UseSynchronousLogging = true;
                    }

                    parameters.EnableNodeReuse = enableNodeReuse;
                    parameters.LowPriority = lowPriority;
                    parameters.NodeExeLocation = BuildEnvironmentHelper.Instance.CurrentMSBuildExePath;
                    parameters.MaxNodeCount = cpuCount;
                    parameters.MultiThreaded = multiThreaded;
                    parameters.Precompute = precompute;
                    parameters.Loggers = projectCollection.Loggers;
                    parameters.ForwardingLoggers = remoteLoggerRecords;
                    parameters.ToolsetDefinitionLocations = Microsoft.Build.Evaluation.ToolsetDefinitionLocations.ConfigurationFile | Microsoft.Build.Evaluation.ToolsetDefinitionLocations.Registry;
                    parameters.DetailedSummary = detailedSummary;
                    parameters.LogTaskInputs = logTaskInputs;
                    parameters.WarningsAsErrors = warningsAsErrors;
                    parameters.WarningsNotAsErrors = warningsNotAsErrors;
                    parameters.WarningsAsMessages = warningsAsMessages;
                    parameters.Interactive = interactive;
                    parameters.ProjectIsolationMode = isolateProjects;
                    parameters.InputResultsCacheFiles = inputResultsCaches;
                    parameters.OutputResultsCacheFile = outputResultsCache;
                    parameters.Question = question;
                    parameters.IsBuildCheckEnabled = isBuildCheckEnabled;
#if FEATURE_REPORTFILEACCESSES
                    parameters.ReportFileAccesses = reportFileAccesses;
#endif
                    parameters.EnableTargetOutputLogging = isTaskAndTargetItemLoggingRequired;

                    // Propagate the profiler flag into the project load settings so the evaluator
                    // can pick it up
                    if (profilerLogger != null || enableProfiler)
                    {
                        parameters.ProjectLoadSettings |= ProjectLoadSettings.ProfileEvaluation;
                    }

                    if (!string.IsNullOrEmpty(toolsVersion))
                    {
                        parameters.DefaultToolsVersion = toolsVersion;
                    }

                    string memoryUseLimit = Environment.GetEnvironmentVariable("MSBUILDMEMORYUSELIMIT");
                    if (!string.IsNullOrEmpty(memoryUseLimit))
                    {
                        parameters.MemoryUseLimit = Convert.ToInt32(memoryUseLimit, CultureInfo.InvariantCulture);

                        // The following ensures that when we divide the use by node count to get the per-limit amount, we always end up with a
                        // positive value - otherwise setting it too low will result in a zero, which will enable only the default cache behavior
                        // which is not what is intended by using this environment variable.
                        if (parameters.MemoryUseLimit < parameters.MaxNodeCount)
                        {
                            parameters.MemoryUseLimit = parameters.MaxNodeCount;
                        }
                    }

                    if (Traits.Instance.EnableRarNode)
                    {
                        parameters.EnableRarNode = true;
                    }

                    List<BuildManager.DeferredBuildMessage> messagesToLogInBuildLoggers = new();

                    BuildManager buildManager = BuildManager.DefaultBuildManager;

                    result = null;
                    GraphBuildResult graphResult = null;

                    if (!Traits.Instance.EscapeHatches.DoNotSendDeferredMessagesToBuildManager)
                    {
                        var commandLineString =
                            string.Join(" ", commandLine);

                        messagesToLogInBuildLoggers.AddRange(GetMessagesToLogInBuildLoggers(commandLineString));

                        // Log a message for every response file and include it in log
                        foreach (var responseFilePath in commandLineParser.IncludedResponseFiles)
                        {
                            messagesToLogInBuildLoggers.Add(
                                new BuildManager.DeferredBuildMessage(
                                    ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                                        "PickedUpSwitchesFromAutoResponse",
                                        responseFilePath),
                                    MessageImportance.Low,
                                    responseFilePath));
                        }
                    }

                    buildManager.BeginBuild(parameters, messagesToLogInBuildLoggers);

                    Exception exception = null;
                    try
                    {
                        try
                        {
                            // Determine if the user specified /Target:Restore which means we should only execute a restore in the fancy way that /restore is executed
                            bool restoreOnly = targets.Length == 1 && string.Equals(targets[0], MSBuildConstants.RestoreTargetName, StringComparison.OrdinalIgnoreCase);

                            // ExecuteRestore below changes the current working directory and does not change back. Therefore, if we try to create the request after
                            // the restore call we end up with incorrectly normalized paths to the project. To avoid that, we are preparing the request before the first
                            // build (restore) request.
                            // PS: We couldn't find a straight forward way to make the restore invocation clean up after itself, so we should this ugly but less risky
                            // approach.
                            GraphBuildRequestData graphBuildRequest = null;
                            BuildRequestData buildRequest = null;
                            if (!restoreOnly)
                            {
                                // By default, the project state is thrown out after a build. The ProvideProjectStateAfterBuild flag adds the project state after build
                                // to the BuildResult passed back at the end of the build. This can then be used to find the value of properties, items, etc. after the
                                // build is complete.
                                BuildRequestDataFlags flags = BuildRequestDataFlags.None;
                                if (saveProjectResult)
                                {
                                    flags |= BuildRequestDataFlags.ProvideProjectStateAfterBuild;
                                }

                                if (graphBuildOptions != null)
                                {
                                    graphBuildRequest = new GraphBuildRequestData([new ProjectGraphEntryPoint(projectFile, globalProperties)], targets, null, flags, graphBuildOptions);
                                }
                                else
                                {
                                    buildRequest = new BuildRequestData(projectFile, globalProperties, toolsVersion, targets, null, flags);
                                }
                            }

                            if (enableRestore || restoreOnly)
                            {
                                result = ExecuteRestore(projectFile, toolsVersion, buildManager, restoreProperties.Count > 0 ? restoreProperties : globalProperties, saveProjectResult: saveProjectResult);

                                if (result.OverallResult != BuildResultCode.Success)
                                {
                                    return false;
                                }
                                else
                                {
                                    success = result.OverallResult == BuildResultCode.Success;
                                }
                            }

                            if (!restoreOnly)
                            {
                                if (graphBuildOptions != null)
                                {
                                    graphResult = ExecuteGraphBuild(buildManager, graphBuildRequest);

                                    if (saveProjectResult)
                                    {
                                        ProjectGraphEntryPoint entryPoint = graphBuildRequest.ProjectGraphEntryPoints.Single();
                                        if (!entryPoint.GlobalProperties.ContainsKey(PropertyNames.IsGraphBuild))
                                        {
                                            entryPoint.GlobalProperties[PropertyNames.IsGraphBuild] = "true";
                                        }

                                        result = graphResult.ResultsByNode.Single(
                                            nodeResultKvp =>
                                            nodeResultKvp.Key.ProjectInstance.FullPath.Equals(entryPoint.ProjectFile) &&
                                            nodeResultKvp.Key.ProjectInstance.GlobalProperties.Count == entryPoint.GlobalProperties.Count &&
                                            nodeResultKvp.Key.ProjectInstance.GlobalProperties.All(propertyKvp => entryPoint.GlobalProperties.TryGetValue(propertyKvp.Key, out string entryValue) &&
                                                                                                                                        entryValue.Equals(propertyKvp.Value)))
                                            .Value;
                                    }
                                    success = graphResult.OverallResult == BuildResultCode.Success;
                                }
                                else
                                {
                                    result = ExecuteBuild(buildManager, buildRequest);
                                    success = result.OverallResult == BuildResultCode.Success;
                                }
                            }
                        }
                        finally
                        {
                            buildManager.EndBuild();
                        }
                    }
                    catch (Exception ex)
                    {
                        exception = ex;
                        success = false;
                    }

                    if (exception != null)
                    {
                        success = false;

                        // InvalidProjectFileExceptions and its aggregates have already been logged.
                        if (exception is not InvalidProjectFileException
                            && !(exception is AggregateException aggregateException && aggregateException.InnerExceptions.All(innerException => innerException is InvalidProjectFileException))
                            && exception is not CircularDependencyException)
                        {
                            if (exception is LoggerException or InternalLoggerException or ProjectCacheException)
                            {
                                // We will rethrow these so the outer exception handler can catch them, but we don't
                                // want to log the outer exception stack here.
                                throw exception;
                            }

                            if (exception is BuildAbortedException)
                            {
                                // this is not a bug and should not dump stack. It will already have been logged
                                // appropriately, there is no need to take any further action with it.
                            }
                            else
                            {
                                // After throwing again below the stack will be reset. Make certain we log everything we
                                // can now
                                Console.WriteLine(AssemblyResources.GetString("FatalError"));
#if DEBUG
                                Console.WriteLine("This is an unhandled exception in MSBuild -- PLEASE OPEN A BUG AGAINST THE MSBUILD TEAM.");
#endif
                                Console.WriteLine(exception.ToString());
                                Console.WriteLine();

                                throw exception;
                            }
                        }
                    }
                }
            }
            // handle project file errors
            catch (InvalidProjectFileException ex)
            {
                // just eat the exception because it has already been logged
                Assumed.True(ex.HasBeenLogged, "Should have been logged");
                success = false;
            }
            finally
            {
                projectCollection?.Dispose();
                FileUtilities.ClearCacheDirectory();

                // Build manager shall be reused for all build sessions.
                // If, for one reason or another, this behavior needs to change in future
                // please be aware that current code creates and keep running  InProcNode even
                // when its owning default build manager is disposed resulting in leek of memory and threads.
                if (!s_isServerNode)
                {
                    BuildManager.DefaultBuildManager.Dispose();
                }
            }

            return success;
        }

        private static bool PrintTargets(string projectFile, string toolsVersion, Dictionary<string, string> globalProperties, TextWriter targetsWriter, ProjectCollection projectCollection)
        {
            try
            {
                Project project = projectCollection.LoadProject(projectFile, globalProperties, toolsVersion);

                foreach (string target in project.Targets.Keys)
                {
                    targetsWriter.WriteLine(target);
                }

                projectCollection.UnloadProject(project);
                return true;
            }
            catch (Exception ex)
            {
                var message = ResourceUtilities.FormatResourceStringStripCodeAndKeyword("TargetsCouldNotBePrinted", ex);
                Console.Error.WriteLine(message);
                return false;
            }
        }

        private static List<BuildManager.DeferredBuildMessage> GetMessagesToLogInBuildLoggers(string commandLineString)
        {
            List<BuildManager.DeferredBuildMessage> messages = new(s_globalMessagesToLogInBuildLoggers)
            {
                new BuildManager.DeferredBuildMessage(
                    ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                        "Process",
                        EnvironmentUtilities.ProcessPath ?? string.Empty),
                    MessageImportance.Low),
                new BuildManager.DeferredBuildMessage(
                    ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                        "MSBExePath",
                        BuildEnvironmentHelper.Instance.CurrentMSBuildExePath),
                    MessageImportance.Low),
                new BuildManager.DeferredBuildMessage(
                    ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                        "CommandLine",
                        commandLineString),
                    MessageImportance.Low),
                new BuildManager.DeferredBuildMessage(
                    ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                        "CurrentDirectory",
                        Environment.CurrentDirectory),
                    MessageImportance.Low),
                new BuildManager.DeferredBuildMessage(
                    ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                        "MSBVersion",
                        ProjectCollection.DisplayVersion),
                    MessageImportance.Low),
            };

            // Record how this build relates to MSBuild Server (spawned/reused/not-used) as a dedicated,
            // structured event, visible in binary logs and at -v:diag.
            if (TryCreateServerLifecycleEvent() is { } serverLifecycleEvent)
            {
                messages.Add(new BuildManager.DeferredBuildMessage(serverLifecycleEvent));
            }

            NativeMethodsShared.LongPathsStatus longPaths = NativeMethodsShared.IsLongPathsEnabled();
            if (longPaths != NativeMethodsShared.LongPathsStatus.NotApplicable)
            {
                messages.Add(
                    new BuildManager.DeferredBuildMessage(
                        ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                            "LongPaths",
                            ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                                $"LongPaths_{longPaths}")),
                        MessageImportance.Low));
            }

            NativeMethodsShared.SAC_State SAC_State = NativeMethodsShared.GetSACState();
            if (SAC_State != NativeMethodsShared.SAC_State.NotApplicable && SAC_State != NativeMethodsShared.SAC_State.Missing)
            {
                messages.Add(
                    new BuildManager.DeferredBuildMessage(
                        ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                            "SAC",
                            ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                                $"SAC_{SAC_State}")),
                        MessageImportance.Low));
            }

            if (Traits.Instance.DebugEngine)
            {
                messages.Add(
                    new BuildManager.DeferredBuildMessage(
                        ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                        "MSBuildDebugPath",
                        DebugUtils.DebugPath),
                        MessageImportance.High));
            }

            return messages;
        }

        /// <summary>
        /// Builds the <see cref="MSBuildServerLifecycleEventArgs"/> describing how this build relates to MSBuild
        /// Server, or <see langword="null"/> when the server was neither used nor requested (an ordinary build,
        /// which logs nothing). In a server process the event is always a spawn/reuse status; any "not used"
        /// reason the server may have recorded from its own <c>-nodeMode</c> startup command line does not apply
        /// to the builds it serves and is ignored.
        /// </summary>
        private static MSBuildServerLifecycleEventArgs TryCreateServerLifecycleEvent()
        {
            if (s_isServerNode)
            {
                // s_serverBuildCounter is 1 for the first build a freshly spawned node serves and greater when a
                // resident node is reused. A spawned node that tears down after this build (a /mt build with node
                // reuse off) reports a distinct short-lived status.
                bool spawned = s_serverBuildCounter == 1;
                bool shortLived = spawned && OutOfProcServerNode.CurrentBuildShutsDownServerNode;
                string statusResource = (spawned, shortLived) switch
                {
                    (true, true) => "MSBuildServerNodeSpawnedShortLived",
                    (true, false) => "MSBuildServerNodeSpawned",
                    _ => "MSBuildServerNodeReused",
                };

                return CreateLifecycleEvent(
                    spawned ? MSBuildServerLifecycleKind.Spawned : MSBuildServerLifecycleKind.Reused,
                    processId: EnvironmentUtilities.CurrentProcessId,
                    reason: null,
                    reasonCode: null,
                    message: ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(statusResource, EnvironmentUtilities.CurrentProcessId),
                    shortLived: shortLived);
            }

            if (s_serverNotUsed is { } serverNotUsed)
            {
                // Clear it so a later in-process build in this process does not report a stale reason.
                s_serverNotUsed = null;

                return CreateLifecycleEvent(
                    MSBuildServerLifecycleKind.NotUsed,
                    processId: 0,
                    reason: serverNotUsed.Message,
                    reasonCode: serverNotUsed.Code,
                    message: ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("MSBuildServerNotUsedForBuild", serverNotUsed.Message));
            }

            return null;

            static MSBuildServerLifecycleEventArgs CreateLifecycleEvent(
                MSBuildServerLifecycleKind kind, int processId, string reason, string reasonCode, string message, bool shortLived = false) =>
                new(kind, processId, reason, reasonCode, message, MessageImportance.Low, shortLived)
                {
                    // A deferred message has no project/target context; use the Invalid context so loggers that
                    // require a non-null context accept the event.
                    BuildEventContext = BuildEventContext.Invalid,
                };
        }

        private static BuildResult ExecuteBuild(BuildManager buildManager, BuildRequestData request)
        {
            BuildSubmission submission;
            lock (s_buildLock)
            {
                submission = buildManager.PendBuildRequest(request);
                s_hasBuildStarted = true;

                // Even if Ctrl-C was already hit, we still pend the build request and then cancel.
                // That's so the build does not appear to have completed successfully.
                if (s_buildCancellationSource.IsCancellationRequested)
                {
                    buildManager.CancelAllSubmissions();
                }
            }

            return submission.Execute();
        }

        private static GraphBuildResult ExecuteGraphBuild(BuildManager buildManager, GraphBuildRequestData request)
        {
            GraphBuildSubmission submission;
            lock (s_buildLock)
            {
                submission = buildManager.PendBuildRequest(request);
                s_hasBuildStarted = true;

                // Even if Ctrl-C was already hit, we still pend the build request and then cancel.
                // That's so the build does not appear to have completed successfully.
                if (s_buildCancellationSource.IsCancellationRequested)
                {
                    buildManager.CancelAllSubmissions();
                }
            }

            return submission.Execute();
        }

        private static BuildResult ExecuteRestore(string projectFile, string toolsVersion, BuildManager buildManager, Dictionary<string, string> globalProperties, bool saveProjectResult = false)
        {
            // Make a copy of the global properties
            Dictionary<string, string> restoreGlobalProperties = new Dictionary<string, string>(globalProperties);

            // Add/set a property with a random value to ensure that restore happens under a different evaluation context
            // If the evaluation context is not different, then projects won't be re-evaluated after restore
            // The initializer syntax can't be used just in case a user set this property to a value
            restoreGlobalProperties[MSBuildConstants.MSBuildRestoreSessionId] = Guid.NewGuid().ToString("D");

            // Add a property to indicate that a Restore is executing
            restoreGlobalProperties[MSBuildConstants.MSBuildIsRestoring] = bool.TrueString;

            // NOTE: Do NOT add ExcludeRestorePackageImports=true here to try to match the global properties that NuGet's
            // restore targets pass when they re-invoke the build. It is tempting because it would let the initial restore
            // evaluation be reused instead of re-evaluated, but it breaks restore for projects that have a nonexistent
            // <ProjectReference>. When the top-level restore evaluation shares the same global property set as NuGet's inner
            // _GenerateRestoreProjectPathWalk invocation, that walk runs in the same project instance and its unfiltered
            // _RestoreProjectPathItems (which contains the raw ProjectReference paths, including missing ones) leaks into
            // _GenerateRestoreGraph's _GenerateRestoreGraphProjectEntry MSBuild call, which does not set SkipNonexistentProjects
            // and therefore fails with MSB3202 instead of skipping the missing project. See dotnet/msbuild#14274 (reverted)
            // and dotnet/sdk#55245.

            // Create a new request with a Restore target only and specify:
            //  - BuildRequestDataFlags.ClearCachesAfterBuild to ensure the projects will be reloaded from disk for subsequent builds
            //  - BuildRequestDataFlags.SkipNonexistentTargets to ignore missing targets since Restore does not require that all targets exist
            //  - BuildRequestDataFlags.IgnoreMissingEmptyAndInvalidImports to ignore imports that don't exist, are empty, or are invalid because restore might
            //     make available an import that doesn't exist yet and the <Import /> might be missing a condition.
            //  - BuildRequestDataFlags.FailOnUnresolvedSdk to still fail in the case when an MSBuild project SDK can't be resolved since this is fatal and should
            //     fail the build.
            BuildRequestDataFlags flags = BuildRequestDataFlags.ClearCachesAfterBuild | BuildRequestDataFlags.SkipNonexistentTargets | BuildRequestDataFlags.IgnoreMissingEmptyAndInvalidImports | BuildRequestDataFlags.FailOnUnresolvedSdk;
            if (saveProjectResult)
            {
                flags |= BuildRequestDataFlags.ProvideProjectStateAfterBuild;
            }

            BuildRequestData restoreRequest = new BuildRequestData(
                projectFile,
                restoreGlobalProperties,
                toolsVersion,
                targetsToBuild: [MSBuildConstants.RestoreTargetName],
                hostServices: null,
                flags: flags);

            return ExecuteBuild(buildManager, restoreRequest);
        }


        /// <summary>
        /// Verifies that the code is running on a supported operating system.
        /// </summary>
        private static void VerifyThrowSupportedOS()
        {
            if (NativeMethodsShared.IsWindows &&
                (Environment.OSVersion.Platform != PlatformID.Win32NT ||
                 Environment.OSVersion.Version.Major < 6 ||
                 (Environment.OSVersion.Version.Major == 6 && Environment.OSVersion.Version.Minor < 1))) // Windows 7 is minimum
            {
                // If we're running on any of the unsupported OS's, fail immediately.  This way,
                // we don't run into some obscure error down the line, totally confusing the user.
                InitializationException.Throw("UnsupportedOS", null, null, false);
            }
        }

        /// <summary>
        /// MSBuild.exe need to fallback to English if it cannot print Japanese (or other language) characters
        /// </summary>
        internal static void SetConsoleUI()
        {
            Thread thisThread = Thread.CurrentThread;

            // Eliminate the complex script cultures from the language selection.
            var desiredCulture = EncodingUtilities.GetExternalOverriddenUILanguageIfSupportableWithEncoding() ?? CultureInfo.CurrentUICulture.GetConsoleFallbackUICulture();
            thisThread.CurrentUICulture = desiredCulture;

            // For full framework, both the above and below must be set. This is not true in core, but it is a no op in core.
            // https://learn.microsoft.com/dotnet/api/system.globalization.cultureinfo.defaultthreadcurrentculture#remarks
            CultureInfo.CurrentUICulture = desiredCulture;
            CultureInfo.DefaultThreadCurrentUICulture = desiredCulture;

            if (!Traits.Instance.ConsoleUseDefaultEncoding)
            {
#if RUNTIME_TYPE_NETCORE
                if (EncodingUtilities.CurrentPlatformIsWindowsAndOfficiallySupportsUTF8Encoding())
#else
                if (EncodingUtilities.CurrentPlatformIsWindowsAndOfficiallySupportsUTF8Encoding()
                    && !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("en", StringComparison.InvariantCultureIgnoreCase))
#endif
                {
                    EncodingUtilities.TrySetConsoleUtf8Encoding();
                }
            }

#if NETFRAMEWORK
            if (ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15))
            {
                EncodingUtilities.TryNormalizeUtf8ConsoleInputEncoding();
            }
#endif

            // Determine if the language can be displayed in the current console codepage, otherwise set to US English
            int codepage;

            try
            {
                codepage = Console.OutputEncoding.CodePage;
            }
            catch (NotSupportedException)
            {
                // Failed to get code page: some customers have hit this and we don't know why
                thisThread.CurrentUICulture = new CultureInfo("en-US");
                return;
            }

            if (
                    codepage != 65001 // 65001 is Unicode
                    &&
                    codepage != thisThread.CurrentUICulture.TextInfo.OEMCodePage
                    &&
                    codepage != thisThread.CurrentUICulture.TextInfo.ANSICodePage
                    && !Equals(CultureInfo.InvariantCulture, thisThread.CurrentUICulture))
            {
                thisThread.CurrentUICulture = new CultureInfo("en-US");
                return;
            }
#if RUNTIME_TYPE_NETCORE
            // https://github.com/dotnet/roslyn/issues/10785#issuecomment-238940601
            // by default, .NET Core doesn't have all code pages needed for Console apps.
            // see the .NET Core Notes in https://msdn.microsoft.com/en-us/library/system.diagnostics.process(v=vs.110).aspx
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
        }

        /// <summary>
        /// Indicates that this process is working as a server.
        /// </summary>
        private static bool s_isServerNode;

        /// <summary>
        /// Number of builds this MSBuild Server node has executed (only meaningful when
        /// <see cref="s_isServerNode"/> is true). Incremented once per build command the server serves.
        /// A value of 1 means the node was just spawned for this build; greater than 1 means an
        /// already-running node is being reused. Used to log a server lifecycle message into the build log.
        /// </summary>
        private static int s_serverBuildCounter;

        /// <summary>
        /// When MSBuild Server was requested for this invocation but the build is instead running in-process
        /// (e.g. the server was busy, unreachable, or precluded by command-line switches), this holds the
        /// localized human-readable reason together with a stable, non-localized reason code. It is surfaced as
        /// a low-importance <see cref="Microsoft.Build.Framework.MSBuildServerLifecycleEventArgs"/> in the build
        /// log so a binary log records why the server was not used. Null when the server was not requested or was
        /// used; reset after it is consumed so it cannot leak into a subsequent in-process build.
        /// </summary>
        internal static ServerNotUsedReason? s_serverNotUsed;

        /// <summary>
        /// Pairs the localized, human-readable reason MSBuild Server was requested but not used with a stable,
        /// non-localized <see cref="Code"/> (one of the <c>ServerNotUsedReasonCode*</c> constants) so tooling can
        /// branch on the cause without parsing localized text. Keeping the two together guarantees they never drift.
        /// </summary>
        /// <param name="Message">The localized, human-readable reason (a lower-case sentence fragment).</param>
        /// <param name="Code">The stable, non-localized reason code.</param>
        internal readonly record struct ServerNotUsedReason(string Message, string Code);

        /// <summary>Stable "reasonCode" values for <see cref="ServerNotUsedReason.Code"/>.</summary>
        internal const string ServerNotUsedReasonCodeIncompatibleInvocation = "incompatible-invocation";
        internal const string ServerNotUsedReasonCodeNodeReuseDisabled = "node-reuse-disabled";
        internal const string ServerNotUsedReasonCodeStdOutRedirected = "stdout-redirected";
        internal const string ServerNotUsedReasonCodeCommandLineParseError = "command-line-parse-error";
        internal const string ServerNotUsedReasonCodeServerBusy = "server-busy";
        internal const string ServerNotUsedReasonCodeServerCrashed = "server-crashed";
        internal const string ServerNotUsedReasonCodeServerStateUnknown = "server-state-unknown";
        internal const string ServerNotUsedReasonCodeServerUnreachable = "server-unreachable";

        /// <summary>
        /// Indicates that this process was launched as a worker node (via -nodeMode switch).
        /// Worker nodes are not standalone executions regardless of who spawned them.
        /// </summary>
        private static bool s_isNodeMode;

        /// <summary>
        /// Coordinates the processing of all detected switches. It gathers information necessary to invoke the build engine, and
        /// performs deeper error checking on the switches and their parameters.
        /// </summary>
        /// <returns>true, if build can be invoked</returns>
        private static bool ProcessCommandLineSwitches(
            CommandLineSwitches switchesFromAutoResponseFile,
            CommandLineSwitches switchesNotFromAutoResponseFile,
            bool sdkMultiThreadedDefault,
            ref string projectFile,
            ref string[] targets,
            ref string toolsVersion,
            ref Dictionary<string, string> globalProperties,
            ref ILogger[] loggers,
            ref LoggerVerbosity verbosity,
            ref LoggerVerbosity originalVerbosity,
            ref List<DistributedLoggerRecord> distributedLoggerRecords,
#if FEATURE_XML_SCHEMA_VALIDATION
            ref bool needToValidateProject,
            ref string schemaFile,
#endif
            ref int cpuCount,
            ref bool multiThreaded,
            ref bool precompute,
            ref bool enableNodeReuse,
            ref TextWriter preprocessWriter,
            ref TextWriter targetsWriter,
            ref bool detailedSummary,
            ref ISet<string> warningsAsErrors,
            ref ISet<string> warningsNotAsErrors,
            ref ISet<string> warningsAsMessages,
            ref bool enableRestore,
            ref bool interactive,
            ref ProfilerLogger profilerLogger,
            ref bool enableProfiler,
            ref Dictionary<string, string> restoreProperties,
            ref ProjectIsolationMode isolateProjects,
            ref GraphBuildOptions graphBuild,
            ref string[] inputResultsCaches,
            ref string outputResultsCache,
#if FEATURE_REPORTFILEACCESSES
            ref bool reportFileAccesses,
#endif
            ref bool lowPriority,
            ref bool question,
            ref bool isTaskInputLoggingRequired,
            ref bool isBuildCheckEnabled,
            ref string[] getProperty,
            ref string[] getItem,
            ref string[] getTargetResult,
            ref string getResultOutputFile,
            ref FilteredBinlogReplay filteredReplay,
            bool recursing,
            string commandLine,
            bool switchesAlreadyGathered = false)
        {
            bool invokeBuild = false;

            CommandLineSwitches commandLineSwitches = CombineSwitchesRespectingPriority(switchesFromAutoResponseFile, switchesNotFromAutoResponseFile, commandLine);

#if DEBUG
            if (commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.WaitForDebugger])
            {
                BuildManager.WaitForDebugger = true;

                if (!Debugger.IsAttached)
                {
                    Console.WriteLine($"Waiting for debugger to attach... ({EnvironmentUtilities.ProcessPath} PID {EnvironmentUtilities.CurrentProcessId})");
                    while (!Debugger.IsAttached)
                    {
                        Thread.Sleep(100);
                    }
                }
            }
#endif

            bool useTerminalLogger = ProcessTerminalLoggerConfiguration(commandLineSwitches, out string aggregatedTerminalLoggerParameters);

            // Process nologo switch early so it can be used in DisplayVersionMessageIfNeeded
            bool noLogo = false;
            if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.NoLogo))
            {
                noLogo = ProcessBooleanSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.NoLogo], defaultValue: true, resourceName: "InvalidNoLogoValue");
            }

            // This is temporary until we can remove the need for the environment variable.
            // DO NOT use this environment variable for any new features as it will be removed without further notice.
            Environment.SetEnvironmentVariable("_MSBUILDTLENABLED", useTerminalLogger ? "1" : "0");

            DisplayVersionMessageIfNeeded(recursing, useTerminalLogger, noLogo, commandLineSwitches);

            // Idle priority would prevent the build from proceeding as the user does normal actions.
            // This switch is processed early to capture both the command line case (main node should
            // also be low priority) and the Visual Studio case in which the main node starts and stays
            // at normal priority (not through XMake.cs) but worker nodes still need to honor this switch.
            if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.LowPriority))
            {
                lowPriority = ProcessBooleanSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.LowPriority], defaultValue: true, resourceName: "InvalidLowPriorityValue");
            }
            try
            {
                if (lowPriority)
                {
                    using Process currentProcess = Process.GetCurrentProcess();
                    if (currentProcess.PriorityClass != ProcessPriorityClass.Idle)
                    {
                        s_originalProcessPriority ??= currentProcess.PriorityClass;
                        currentProcess.PriorityClass = ProcessPriorityClass.BelowNormal;
                    }
                }
            }
            // We avoid increasing priority because that causes failures on mac/linux, but there is no good way to
            // verify that a particular priority is lower than "BelowNormal." If the error appears, ignore it and
            // leave priority where it was.
            catch (Win32Exception) { }

#if FEATURE_REPORTFILEACCESSES
            if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.ReportFileAccesses))
            {
                reportFileAccesses = ProcessBooleanSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.ReportFileAccesses], defaultValue: true, resourceName: "");
            }
#endif

            // if help switch is set (regardless of switch errors), show the help message and ignore the other switches
            if (commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.Help])
            {
                ShowHelpMessage();
            }
            else if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.NodeMode))
            {
                s_isNodeMode = true;

                // Worker nodes are not standalone executions. Override the flag that
                // Main() set before we knew this was a worker node process, so that
                // BuildManager crash/hang telemetry also reports correctly.
                KnownTelemetry.PartialBuildTelemetry?.IsStandaloneExecution = false;

                StartLocalNode(commandLineSwitches, lowPriority);
            }
            else
            {
                // if help switch is not set, and errors were found, abort (don't process the remaining switches)
                commandLineSwitches.ThrowErrors();

                // if version switch is set, just show the version and quit (ignore the other switches)
                if (commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.Version])
                {
                    ShowVersion();
                }
                // if feature availability switch is set, just show the feature availability and quit (ignore the other switches)
                else if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.FeatureAvailability))
                {
                    ShowFeatureAvailability(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.FeatureAvailability]);
                }
                else
                {
                    // When the switches were already fully gathered (including any project Directory.Build.rsp) by the
                    // MSBuild Server eligibility check in Main, skip re-gathering so response files are not read twice.
                    bool foundProjectAutoResponseFile = !switchesAlreadyGathered && commandLineParser.CheckAndGatherProjectAutoResponseFile(switchesFromAutoResponseFile, commandLineSwitches, recursing, commandLine);

                    if (foundProjectAutoResponseFile)
                    {
                        // we presumably read in more switches, so start our switch processing all over again,
                        // so that we consume switches in the following sequence of increasing priority:
                        // (1) switches from the msbuild.rsp next to msbuild.exe, including recursively included response files
                        // (2) switches from this msbuild.rsp next to the project or solution <<--------- these we have just now merged with (1)
                        // (3) switches from the command line, including recursively included response file switches inserted at the point they are declared with their "@" symbol
                        return ProcessCommandLineSwitches(
                                                           switchesFromAutoResponseFile,
                                                           switchesNotFromAutoResponseFile,
                                                           sdkMultiThreadedDefault,
                                                           ref projectFile,
                                                           ref targets,
                                                           ref toolsVersion,
                                                           ref globalProperties,
                                                           ref loggers,
                                                           ref verbosity,
                                                           ref originalVerbosity,
                                                           ref distributedLoggerRecords,
#if FEATURE_XML_SCHEMA_VALIDATION
                                                           ref needToValidateProject,
                                                           ref schemaFile,
#endif
                                                           ref cpuCount,
                                                           ref multiThreaded,
                                                           ref precompute,
                                                           ref enableNodeReuse,
                                                           ref preprocessWriter,
                                                           ref targetsWriter,
                                                           ref detailedSummary,
                                                           ref warningsAsErrors,
                                                           ref warningsNotAsErrors,
                                                           ref warningsAsMessages,
                                                           ref enableRestore,
                                                           ref interactive,
                                                           ref profilerLogger,
                                                           ref enableProfiler,
                                                           ref restoreProperties,
                                                           ref isolateProjects,
                                                           ref graphBuild,
                                                           ref inputResultsCaches,
                                                           ref outputResultsCache,
#if FEATURE_REPORTFILEACCESSES
                                                           ref reportFileAccesses,
#endif
                                                           ref lowPriority,
                                                           ref question,
                                                           ref isTaskInputLoggingRequired,
                                                           ref isBuildCheckEnabled,
                                                           ref getProperty,
                                                           ref getItem,
                                                           ref getTargetResult,
                                                           ref getResultOutputFile,
                                                           ref filteredReplay,
                                                           recursing: true,
                                                           commandLine);
                    }

                    projectFile = ResolveProjectPathAgainstLogicalCurrentDirectory(
                        ProcessProjectSwitch(
                            commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Project],
                            commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.IgnoreProjectExtensions],
                            Directory.GetFiles));

                    if (FilteredBinlogReplay.IsRequested(projectFile, commandLineSwitches))
                    {
                        filteredReplay = FilteredBinlogReplay.Create(projectFile, commandLineSwitches);
                        string terminalLoggerArgument = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.TerminalLogger].LastOrDefault();
                        CommandLineSwitchException.VerifyThrow(
                            !string.Equals(terminalLoggerArgument, "true", StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(terminalLoggerArgument, "on", StringComparison.OrdinalIgnoreCase),
                            "ReplayFilterUnsupportedSwitch",
                            "-terminalLogger");
                        useTerminalLogger = false;
                    }

                    // figure out which targets we are building
                    targets = ProcessTargetSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Target]);

                    // If we are looking for the value of a specific property or item post-evaluation or a target post-build, figure that out now
                    getProperty = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.GetProperty] ?? [];
                    getItem = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.GetItem] ?? [];
                    getTargetResult = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.GetTargetResult] ?? [];
                    getResultOutputFile = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.GetResultOutputFile].FirstOrDefault() ?? string.Empty;

                    bool minimizeStdOutOutput = getProperty.Length + getItem.Length + getTargetResult.Length > 0 && getResultOutputFile.Length == 0;
                    if (minimizeStdOutOutput)
                    {
                        commandLineSwitches.SetParameterizedSwitch(CommandLineSwitches.ParameterizedSwitch.Verbosity, "q", "q", true, true, true);
                    }

                    targets = targets.Union(getTargetResult, MSBuildNameIgnoreCaseComparer.Default).ToArray();

                    // figure out which ToolsVersion has been set on the command line
                    toolsVersion = ProcessToolsVersionSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.ToolsVersion]);

                    // figure out which properties have been set on the command line
                    globalProperties = ProcessPropertySwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Property]);

                    // figure out which restore-only properties have been set on the command line
                    restoreProperties = ProcessPropertySwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.RestoreProperty]);

                    // figure out if there was a max cpu count provided
                    cpuCount = ProcessMaxCPUCountSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.MaxCPUCount]);

                    // figure out if we should use in-proc nodes for parallel build, effectively running the build multi-threaded
                    multiThreaded = IsMultiThreadedEnabled(commandLineSwitches, sdkMultiThreadedDefault);

                    precompute = IsPrecomputeEnabled(commandLineSwitches);

                    // figure out if we should reuse nodes
                    enableNodeReuse = ProcessNodeReuseSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.NodeReuse]);

                    // determine what if any writer to preprocess to
                    preprocessWriter = null;
                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Preprocess))
                    {
                        preprocessWriter = ProcessPreprocessSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Preprocess]);
                    }

                    // determine what if any writer to print targets to
                    targetsWriter = null;
                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Targets))
                    {
                        targetsWriter = ProcessTargetsSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Targets]);
                    }

                    warningsAsErrors = ProcessWarnAsErrorSwitch(commandLineSwitches);

                    warningsNotAsErrors = ProcessWarnNotAsErrorSwitch(commandLineSwitches);

                    warningsAsMessages = ProcessWarnAsMessageSwitch(commandLineSwitches);

                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Restore))
                    {
                        enableRestore = ProcessBooleanSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Restore], defaultValue: true, resourceName: "InvalidRestoreValue");
                    }

                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Interactive))
                    {
                        interactive = ProcessBooleanSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Interactive], defaultValue: true, resourceName: "InvalidInteractiveValue");
                    }

                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.IsolateProjects))
                    {
                        isolateProjects = ProcessIsolateProjectsSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.IsolateProjects]);
                    }

                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.GraphBuild))
                    {
                        graphBuild = ProcessGraphBuildSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.GraphBuild]);
                    }

#if FEATURE_REPORTFILEACCESSES
                    VerifyBuildModeCompatibility(multiThreaded, reportFileAccesses);
#endif

                    question = commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Question);

                    isBuildCheckEnabled = IsBuildCheckEnabled(commandLineSwitches);

                    inputResultsCaches = ProcessInputResultsCaches(commandLineSwitches);

                    outputResultsCache = ProcessOutputResultsCache(commandLineSwitches);

                    loggers = ProcessLoggingSwitches(
                        commandLineSwitches,
                        useTerminalLogger,
                        aggregatedTerminalLoggerParameters,
                        minimizeStdOutOutput,
                        out distributedLoggerRecords,
                        out verbosity,
                        out originalVerbosity,
                        cpuCount,
                        out profilerLogger,
                        out enableProfiler,
                        ref detailedSummary,
                        filteredReplay is not null);

                    var isLoggerThatRequiresTaskInputsConfigured = loggers.Any(l => l is TerminalLogger || l is BinaryLogger);
                    isTaskInputLoggingRequired = isTaskInputLoggingRequired || isLoggerThatRequiresTaskInputsConfigured || isBuildCheckEnabled;


                    // We're finished with defining individual loggers' verbosity at this point, so we don't need to worry about messing them up.
                    if (Traits.Instance.DebugEngine)
                    {
                        verbosity = LoggerVerbosity.Diagnostic;
                    }

                    // we don't want to write the MSBuild command line to the display because TL by intent is a
                    // highly-controlled visual experience and we don't want to clutter it with the command line switches.
                    if (originalVerbosity == LoggerVerbosity.Diagnostic && !useTerminalLogger)
                    {
                        string equivalentCommandLine = commandLineSwitches.GetEquivalentCommandLineExceptProjectFile();
                        Console.WriteLine($"{Path.Combine(s_exePath, s_exeName)} {equivalentCommandLine} {projectFile}");
                    }

#if FEATURE_XML_SCHEMA_VALIDATION
                    // figure out if the project needs to be validated against a schema
                    needToValidateProject = commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Validate);
                    schemaFile = ProcessValidateSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Validate]);
#endif
                    invokeBuild = true;

                    if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.WarningsNotAsErrors) &&
                        !WarningsAsErrorsSwitchIsEmpty(commandLineSwitches)!)
                    {
                        commandLineSwitches.SetSwitchError("NotWarnAsErrorWithoutWarnAsError",
                        commandLineSwitches.GetParameterizedSwitchCommandLineArg(CommandLineSwitches.ParameterizedSwitch.WarningsNotAsErrors),
                        commandLine);
                        commandLineSwitches.ThrowErrors();
                    }
                }
            }

            Assumed.True(!invokeBuild || !string.IsNullOrEmpty(projectFile), "We should have a project file if we're going to build.");

            return invokeBuild;
        }

        private static bool IsBuildCheckEnabled(CommandLineSwitches commandLineSwitches)
        {
            // Opt-in behavior to be determined by: https://github.com/dotnet/msbuild/issues/9723
            bool isBuildCheckEnabled = commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Check);
            return isBuildCheckEnabled;
        }

        internal static bool IsMultiThreadedEnabled(CommandLineSwitches commandLineSwitches)
            => IsMultiThreadedEnabled(commandLineSwitches, sdkMultiThreadedDefault: false);

        private static bool IsMultiThreadedEnabled(CommandLineSwitches commandLineSwitches, bool sdkMultiThreadedDefault)
        {
            // MSBUILDFORCEMULTITHREADED is authoritative: it wins over an explicit -mt:false.
            if (Traits.Instance.ForceMultiThreaded)
            {
                return true;
            }

            if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.MultiThreaded))
            {
                return ProcessBooleanSwitch(
                    commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.MultiThreaded],
                    defaultValue: true,
                    resourceName: "InvalidMultiThreadedValue");
            }

            return sdkMultiThreadedDefault || Traits.Instance.EnableMultiThreaded;
        }

        internal static bool IsPrecomputeEnabled(CommandLineSwitches commandLineSwitches)
        {
            if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Precompute))
            {
                return ProcessBooleanSwitch(
                    commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Precompute],
                    defaultValue: true,
                    resourceName: "InvalidPrecomputeValue");
            }

            return false;
        }

#if FEATURE_REPORTFILEACCESSES
        internal static void VerifyBuildModeCompatibility(bool multiThreaded, bool reportFileAccesses)
        {
            if (multiThreaded && reportFileAccesses)
            {
                CommandLineSwitchException.Throw(
                    "ReportFileAccessesIncompatibleWithMultiThreaded",
                    "-reportFileAccesses");
            }
        }
#endif

        private static bool ProcessTerminalLoggerConfiguration(CommandLineSwitches commandLineSwitches, out string aggregatedParameters)
        {
            aggregatedParameters = AggregateParameters(commandLineSwitches);
            string defaultValue = FindDefaultValue(aggregatedParameters);

            string terminalLoggerArg = null;
            if (!TryFromCommandLine(commandLineSwitches) && !TryFromEnvironmentVariables())
            {
                ApplyDefault();
            }

            terminalLoggerArg = NormalizeIntoBooleanValues();

            bool useTerminalLogger = false;
            if (!TrueOrFalse())
            {
                ItMustBeAuto();
            }

            return KnownTelemetry.LoggingConfigurationTelemetry.TerminalLogger = useTerminalLogger;

            static bool CheckIfTerminalIsSupportedAndTryEnableAnsiColorCodes()
            {
                // TerminalLogger is not used in automated environments (CI, GitHub Actions, GitHub Copilot, etc.)
                if (BuildEnvironmentState.IsAutomatedEnvironment())
                {
                    s_globalMessagesToLogInBuildLoggers.Add(
                        new BuildManager.DeferredBuildMessage(ResourceUtilities.GetResourceString("TerminalLoggerNotUsedAutomated"), MessageImportance.Low));
                    return false;
                }

                (var acceptAnsiColorCodes, var outputIsScreen, s_originalConsoleMode) = NativeMethodsShared.QueryIsScreenAndTryEnableAnsiColorCodes();

                if (!outputIsScreen)
                {
                    s_globalMessagesToLogInBuildLoggers.Add(
                        new BuildManager.DeferredBuildMessage(ResourceUtilities.GetResourceString("TerminalLoggerNotUsedRedirected"), MessageImportance.Low));
                    return false;
                }

                // TerminalLogger is not used if the terminal does not support ANSI/VT100 escape sequences.
                if (!acceptAnsiColorCodes)
                {
                    s_globalMessagesToLogInBuildLoggers.Add(
                        new BuildManager.DeferredBuildMessage(ResourceUtilities.GetResourceString("TerminalLoggerNotUsedNotSupported"), MessageImportance.Low));
                    return false;
                }

                if (Traits.Instance.EscapeHatches.EnsureStdOutForChildNodesIsPrimaryStdout)
                {
                    s_globalMessagesToLogInBuildLoggers.Add(
                        new BuildManager.DeferredBuildMessage(ResourceUtilities.GetResourceString("TerminalLoggerNotUsedDisabled"), MessageImportance.Low));
                    return false;
                }

                return true;
            }

            string FindDefaultValue(string s)
            {
                // Find default configuration so it is part of telemetry even when default is not used.
                // Default can be stored in /tlp:default=true|false|on|off|auto
                string terminalLoggerDefault = null;
                foreach (string parameter in s.Split(MSBuildConstants.SemicolonChar))
                {
                    if (string.IsNullOrWhiteSpace(parameter))
                    {
                        continue;
                    }

                    string[] parameterAndValue = parameter.Split(MSBuildConstants.EqualsChar);
                    if (parameterAndValue[0].Equals("default", StringComparison.InvariantCultureIgnoreCase) && parameterAndValue.Length > 1)
                    {
                        terminalLoggerDefault = parameterAndValue[1];
                    }
                }

                if (terminalLoggerDefault == null)
                {
                    terminalLoggerDefault = bool.FalseString;
                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerDefault = bool.FalseString;
                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerDefaultSource = "msbuild";
                }
                else
                {
                    // Lets check DOTNET CLI env var
                    string dotnetCliEnvVar = Environment.GetEnvironmentVariable("DOTNET_CLI_CONFIGURE_MSBUILD_TERMINAL_LOGGER");
                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerDefault = terminalLoggerDefault;
                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerDefaultSource = string.IsNullOrWhiteSpace(dotnetCliEnvVar) ? "sdk" : "DOTNET_CLI_CONFIGURE_MSBUILD_TERMINAL_LOGGER";
                }

                return terminalLoggerDefault;
            }

            bool TryFromCommandLine(CommandLineSwitches commandLineSwitches1)
            {
                if (!commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.TerminalLogger))
                {
                    return false;
                }

                // There's a switch set, but there might be more than one
                string[] switches = commandLineSwitches1[CommandLineSwitches.ParameterizedSwitch.TerminalLogger];

                terminalLoggerArg = switches[switches.Length - 1];

                // if the switch was set but not to an explicit value, the value is "auto"
                if (string.IsNullOrEmpty(terminalLoggerArg))
                {
                    terminalLoggerArg = "auto";
                }

                KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerUserIntent = terminalLoggerArg ?? string.Empty;
                KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerUserIntentSource = "arg";

                return true;
            }

            bool TryFromEnvironmentVariables()
            {
                // Keep MSBUILDLIVELOGGER supporitng existing use. But MSBUILDTERMINALLOGGER takes precedence.
                string liveLoggerArg = Environment.GetEnvironmentVariable("MSBUILDLIVELOGGER");
                terminalLoggerArg = Environment.GetEnvironmentVariable("MSBUILDTERMINALLOGGER");
                if (!string.IsNullOrEmpty(terminalLoggerArg))
                {
                    s_globalMessagesToLogInBuildLoggers.Add(
                        new BuildManager.DeferredBuildMessage($"The environment variable MSBUILDTERMINALLOGGER was set to {terminalLoggerArg}.", MessageImportance.Low));

                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerUserIntent = terminalLoggerArg;
                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerUserIntentSource = "MSBUILDTERMINALLOGGER";
                }
                else if (!string.IsNullOrEmpty(liveLoggerArg))
                {
                    terminalLoggerArg = liveLoggerArg;
                    s_globalMessagesToLogInBuildLoggers.Add(
                        new BuildManager.DeferredBuildMessage($"The environment variable MSBUILDLIVELOGGER was set to {liveLoggerArg}.", MessageImportance.Low));

                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerUserIntent = terminalLoggerArg;
                    KnownTelemetry.LoggingConfigurationTelemetry.TerminalLoggerUserIntentSource = "MSBUILDLIVELOGGER";
                }
                else
                {
                    return false;
                }

                return true;
            }

            string NormalizeIntoBooleanValues()
            {
                // We now have a string`. It can be "true" or "false" which means just that:
                if (terminalLoggerArg.Equals("on", StringComparison.InvariantCultureIgnoreCase))
                {
                    terminalLoggerArg = bool.TrueString;
                }
                else if (terminalLoggerArg.Equals("off", StringComparison.InvariantCultureIgnoreCase))
                {
                    terminalLoggerArg = bool.FalseString;
                }

                return terminalLoggerArg;
            }

            void ApplyDefault()
            {
                terminalLoggerArg = defaultValue;
            }

            string AggregateParameters(CommandLineSwitches switches)
            {
                string[] terminalLoggerParameters = switches[CommandLineSwitches.ParameterizedSwitch.TerminalLoggerParameters];
                return terminalLoggerParameters?.Length > 0 ? MSBuildApp.AggregateParameters(string.Empty, terminalLoggerParameters) : string.Empty;
            }

            bool TrueOrFalse()
            {
                if (bool.TryParse(terminalLoggerArg, out bool result))
                {
                    useTerminalLogger = result;

                    // Try Enable Ansi Color Codes when terminal logger is enabled/enforced.
                    if (result)
                    {
                        // This needs to be called so Ansi Color Codes are enabled for the terminal logger.
                        (_, _, s_originalConsoleMode) = NativeMethodsShared.QueryIsScreenAndTryEnableAnsiColorCodes();
                    }

                    return true;
                }

                return false;
            }

            void ItMustBeAuto()
            {
                // or it can be "auto", meaning "enable if we can"
                if (!terminalLoggerArg.Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    CommandLineSwitchException.Throw("InvalidTerminalLoggerValue", terminalLoggerArg);
                }

                useTerminalLogger = CheckIfTerminalIsSupportedAndTryEnableAnsiColorCodes();
            }
        }

        internal static CommandLineSwitches CombineSwitchesRespectingPriority(CommandLineSwitches switchesFromAutoResponseFile, CommandLineSwitches switchesNotFromAutoResponseFile, string commandLine)
        {
            // combine the auto-response file switches with the command line switches in a left-to-right manner, where the
            // auto-response file switches are on the left (default options), and the command line switches are on the
            // right (overriding options) so that we consume switches in the following sequence of increasing priority:
            // (1) switches from the msbuild.rsp file/s, including recursively included response files
            // (2) switches from the command line, including recursively included response file switches inserted at the point they are declared with their "@" symbol
            CommandLineSwitches commandLineSwitches = new CommandLineSwitches();
            commandLineSwitches.Append(switchesFromAutoResponseFile, commandLine); // lowest precedence
            commandLineSwitches.Append(switchesNotFromAutoResponseFile, commandLine);
            return commandLineSwitches;
        }

        private static bool WarningsAsErrorsSwitchIsEmpty(CommandLineSwitches commandLineSwitches)
        {
            string val = commandLineSwitches.GetParameterizedSwitchCommandLineArg(CommandLineSwitches.ParameterizedSwitch.WarningsAsErrors);
            if (val is null)
            {
                return false;
            }

            int indexOfColon = val.IndexOf(':');
            return indexOfColon < 0 || indexOfColon == val.Length - 1;
        }

        internal static ProjectIsolationMode ProcessIsolateProjectsSwitch(string[] parameters)
        {

            // Before /isolate had parameters, it was treated as a boolean switch.
            // Preserve that in case anyone is using /isolate:{false|true}
            if (parameters.Length == 1 && bool.TryParse(parameters[0], out bool boolValue))
            {
                return boolValue ? ProjectIsolationMode.True : ProjectIsolationMode.False;
            }

            ProjectIsolationMode isolateProjects = ProjectIsolationMode.True;
            foreach (string parameter in parameters)
            {
                if (string.IsNullOrWhiteSpace(parameter))
                {
                    continue;
                }

                string trimmedParameter = parameter.Trim();
                if (trimmedParameter.Equals(nameof(ProjectIsolationMode.MessageUponIsolationViolation), StringComparison.OrdinalIgnoreCase)
                    || trimmedParameter.Equals("Message", StringComparison.OrdinalIgnoreCase))
                {
                    isolateProjects = ProjectIsolationMode.MessageUponIsolationViolation;
                }
                else
                {
                    CommandLineSwitchException.Throw("InvalidIsolateProjectsValue", parameter);
                }
            }

            return isolateProjects;
        }

        internal static GraphBuildOptions ProcessGraphBuildSwitch(string[] parameters)
        {
            var options = new GraphBuildOptions();

            // Before /graph had parameters, it was treated as a boolean switch.
            // Preserve that in case anyone is using /graph:{false|true}
            if (parameters.Length == 1 && bool.TryParse(parameters[0], out var boolValue))
            {
                return boolValue ? options : null;
            }

            foreach (var parameter in parameters)
            {
                if (string.IsNullOrWhiteSpace(parameter))
                {
                    continue;
                }

                if (parameter.Trim().Equals("NoBuild", StringComparison.OrdinalIgnoreCase))
                {
                    options = options with { Build = false };
                }
                else
                {
                    CommandLineSwitchException.Throw("InvalidGraphBuildValue", parameter);
                }
            }

            return options;
        }

        private static string ProcessOutputResultsCache(CommandLineSwitches commandLineSwitches)
        {
            return commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.OutputResultsCache)
                ? commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.OutputResultsCache].FirstOrDefault(p => p != null) ?? string.Empty
                : null;
        }

        private static string[] ProcessInputResultsCaches(CommandLineSwitches commandLineSwitches)
        {
            return commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.InputResultsCaches)
                ? commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.InputResultsCaches].Where(p => p != null).ToArray()
                : null;
        }

        /// <summary>
        /// Processes the parent packet version switch, which indicates the packet version supported by the parent node.
        /// This is used for backward-compatible packet version negotiation between parent and child nodes.
        /// If not specified, returns 1 indicating the parent doesn't support version negotiation (old parent).
        /// </summary>
        /// <param name="parameters">The command line parameters for the switch.</param>
        /// <returns>The packet version supported by the parent, or 1 if not specified or invalid.</returns>
        internal static byte ProcessParentPacketVersionSwitch(string[] parameters)
        {
            byte parentPacketVersion = 1;

            if (parameters.Length > 0)
            {
                try
                {
                    parentPacketVersion = byte.Parse(parameters[parameters.Length - 1], CultureInfo.InvariantCulture);
                }
                catch (FormatException ex)
                {
                    CommunicationsUtilities.Trace($"Invalid node packet version value '{parameters[parameters.Length - 1]}': {ex.Message}");
                }
                catch (OverflowException ex)
                {
                    // Value too large for byte - log and continue with default
                    CommunicationsUtilities.Trace($"Node packet version value '{parameters[parameters.Length - 1]}' out of range: {ex.Message}");
                }
            }

            return parentPacketVersion;
        }

        /// <summary>
        /// Processes the server instance id switch, which a client passes to the transient server it
        /// launches for its own exclusive use. Both sides fold it into the pipe and mutex names, so a
        /// transient server is unreachable by anyone else.
        /// </summary>
        /// <param name="parameters">The command line parameters for the switch.</param>
        /// <returns>The instance id, or null for the resident server.</returns>
        internal static string ProcessServerInstanceIdSwitch(string[] parameters)
            => parameters.Length > 0 && !string.IsNullOrEmpty(parameters[parameters.Length - 1])
                ? parameters[parameters.Length - 1]
                : null;

        /// <summary>
        /// Processes the node reuse switch, the user can set node reuse to true, false or not set the switch. If the switch is
        /// not set the system will check to see if the process is being run as an administrator. This check in localnode provider
        /// will determine the node reuse setting for that case.
        /// </summary>
        internal static bool ProcessNodeReuseSwitch(string[] parameters)
        {
            bool enableNodeReuse = true;

            if (Environment.GetEnvironmentVariable("MSBUILDDISABLENODEREUSE") == "1") // For example to disable node reuse in a gated checkin, without using the flag
            {
                enableNodeReuse = false;
            }

            if (parameters.Length > 0)
            {
                try
                {
                    // There does not seem to be a localizable function for this
                    enableNodeReuse = bool.Parse(parameters[parameters.Length - 1]);
                }
                catch (FormatException ex)
                {
                    CommandLineSwitchException.Throw("InvalidNodeReuseValue", parameters[parameters.Length - 1], ex.Message);
                }
                catch (ArgumentNullException ex)
                {
                    CommandLineSwitchException.Throw("InvalidNodeReuseValue", parameters[parameters.Length - 1], ex.Message);
                }
            }

            return enableNodeReuse;
        }

        /// <summary>
        /// Figure out what TextWriter we should preprocess the project file to.
        /// If no parameter is provided to the switch, the default is to output to the console.
        /// </summary>
        internal static TextWriter ProcessPreprocessSwitch(string[] parameters)
        {
            TextWriter writer = Console.Out;

            if (parameters.Length > 0)
            {
                try
                {
                    writer = FileUtilities.OpenWrite(parameters[parameters.Length - 1], append: false);
                }
                catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
                {
                    CommandLineSwitchException.Throw("InvalidPreprocessPath", parameters[parameters.Length - 1], ex.Message);
                }
            }

            return writer;
        }

        internal static TextWriter ProcessTargetsSwitch(string[] parameters)
        {
            TextWriter writer = Console.Out;

            if (parameters.Length > 0)
            {
                try
                {
                    writer = FileUtilities.OpenWrite(parameters[parameters.Length - 1], append: false);
                }
                catch (Exception ex) when (ExceptionHandling.IsIoRelatedException(ex))
                {
                    CommandLineSwitchException.Throw("TargetsCouldNotBePrinted", parameters[parameters.Length - 1], ex.Message);
                }
            }

            return writer;
        }

        private static ISet<string> ProcessWarningRelatedSwitch(CommandLineSwitches commandLineSwitches, CommandLineSwitches.ParameterizedSwitch warningSwitch)
        {
            if (!commandLineSwitches.IsParameterizedSwitchSet(warningSwitch))
            {
                return null;
            }

            string[] parameters = commandLineSwitches[warningSwitch];

            ISet<string> warningSwitches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string code in parameters
                .SelectMany(parameter => parameter?.Split(s_commaSemicolon, StringSplitOptions.RemoveEmptyEntries) ?? [null]))
            {
                if (code == null)
                {
                    // An empty /warnaserror is added as "null".  In this case, the list is cleared
                    // so that all warnings are treated errors
                    warningSwitches.Clear();
                }
                else if (!string.IsNullOrWhiteSpace(code))
                {
                    warningSwitches.Add(code.Trim());
                }
            }

            return warningSwitches;
        }

        internal static ISet<string> ProcessWarnAsErrorSwitch(CommandLineSwitches commandLineSwitches)
        {
            return ProcessWarningRelatedSwitch(commandLineSwitches, CommandLineSwitches.ParameterizedSwitch.WarningsAsErrors);
        }

        internal static ISet<string> ProcessWarnAsMessageSwitch(CommandLineSwitches commandLineSwitches)
        {
            return ProcessWarningRelatedSwitch(commandLineSwitches, CommandLineSwitches.ParameterizedSwitch.WarningsAsMessages);
        }

        internal static ISet<string> ProcessWarnNotAsErrorSwitch(CommandLineSwitches commandLineSwitches)
        {
            return ProcessWarningRelatedSwitch(commandLineSwitches, CommandLineSwitches.ParameterizedSwitch.WarningsNotAsErrors);
        }

        internal static bool ProcessBooleanSwitch(string[] parameters, bool defaultValue, string resourceName)
        {
            bool value = defaultValue;

            if (parameters.Length > 0)
            {
                try
                {
                    value = bool.Parse(parameters[parameters.Length - 1]);
                }
                catch (FormatException ex)
                {
                    CommandLineSwitchException.Throw(resourceName, parameters[parameters.Length - 1], ex.Message);
                }
                catch (ArgumentNullException ex)
                {
                    CommandLineSwitchException.Throw(resourceName, parameters[parameters.Length - 1], ex.Message);
                }
            }

            return value;
        }

        /// <summary>
        /// Processes the profiler evaluation switch
        /// </summary>
        /// <remarks>
        /// If the switch is provided, it adds a <see cref="ProfilerLogger"/> to the collection of loggers
        /// and also returns the created logger. Otherwise, the collection of loggers is not affected and null
        /// is returned
        /// </remarks>
        internal static ProfilerLogger ProcessProfileEvaluationSwitch(string[] parameters, List<ILogger> loggers, out bool enableProfiler)
        {
            if (parameters == null || parameters.Length == 0)
            {
                enableProfiler = false;
                return null;
            }

            enableProfiler = true;
            var profilerFile = parameters[parameters.Length - 1];

            // /prof was specified, but don't attach a logger to write a file
            if (profilerFile == "no-file")
            {
                return null;
            }

            // Check if the file name is valid
            try
            {
                new FileInfo(profilerFile);
            }
            catch (ArgumentException ex)
            {
                CommandLineSwitchException.Throw("InvalidProfilerValue", parameters[parameters.Length - 1],
                    ex.Message);
            }
            catch (PathTooLongException ex)
            {
                CommandLineSwitchException.Throw("InvalidProfilerValue", parameters[parameters.Length - 1],
                    ex.Message);
            }
            catch (NotSupportedException ex)
            {
                CommandLineSwitchException.Throw("InvalidProfilerValue", parameters[parameters.Length - 1],
                    ex.Message);
            }

            var logger = new ProfilerLogger(profilerFile);
            loggers.Add(logger);

            return logger;
        }

        /// <summary>
        /// Parses a node mode value from a string, supporting both integer values and enum names (case-insensitive).
        /// </summary>
        /// <param name="value">The value to parse (can be an integer or enum name)</param>
        /// <returns>The parsed NodeMode value</returns>
        internal static NodeMode ParseNodeMode(string value)
        {
            if (!NodeModeHelper.TryParse(value, out NodeMode? nodeMode))
            {
                CommandLineSwitchException.Throw("InvalidNodeNumberValue", value);
            }

            return nodeMode.Value;
        }

        /// <summary>
        /// Uses the input from thinNodeMode switch to start a local node server
        /// </summary>
        /// <param name="commandLineSwitches"></param>
        private static void StartLocalNode(CommandLineSwitches commandLineSwitches, bool lowpriority)
        {
            string[] input = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.NodeMode];
            NodeMode nodeMode = NodeMode.OutOfProcNode; // Default value

            if (input.Length > 0)
            {
                nodeMode = ParseNodeMode(input[0]);
            }

            bool restart = true;
            while (restart)
            {
                Exception nodeException = null;
                NodeEngineShutdownReason shutdownReason = NodeEngineShutdownReason.Error;

                switch (nodeMode)
                {
                    case NodeMode.OutOfProcNode:
                        bool nodeReuse = ProcessNodeReuseSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.NodeReuse]);
                        OutOfProcNode node = new OutOfProcNode();
                        shutdownReason = node.Run(nodeReuse, lowpriority, out nodeException);

                        FileUtilities.ClearCacheDirectory();
                        break;

                    case NodeMode.OutOfProcTaskHostNode:
                        // We now have an option to run a long-lived sidecar TaskHost so we have to handle the NodeReuse switch.
                        bool taskHostNodeReuse = ProcessNodeReuseSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.NodeReuse]);
                        byte parentPacketVersion = ProcessParentPacketVersionSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.ParentPacketVersion]);
                        OutOfProcTaskHostNode taskHostNode = new();
                        shutdownReason = taskHostNode.Run(out nodeException, taskHostNodeReuse, parentPacketVersion);
                        break;

                    case NodeMode.OutOfProcRarNode:
                        // The RAR service persists between builds, and will continue to process requests until terminated.
                        OutOfProcRarNode rarNode = new();
                        RarNodeShutdownReason rarShutdownReason = rarNode.Run(out nodeException, s_buildCancellationSource.Token);

                        shutdownReason = rarShutdownReason switch
                        {
                            RarNodeShutdownReason.Complete => NodeEngineShutdownReason.BuildComplete,
                            RarNodeShutdownReason.Error => NodeEngineShutdownReason.Error,
                            RarNodeShutdownReason.AlreadyRunning => NodeEngineShutdownReason.Error,
                            RarNodeShutdownReason.ConnectionTimedOut => NodeEngineShutdownReason.ConnectionFailed,
                            _ => throw new ArgumentOutOfRangeException(nameof(rarShutdownReason), $"Unexpected value: {rarShutdownReason}"),
                        };
                        break;

                    case NodeMode.OutOfProcServerNode:
                        // Since build function has to reuse code from *this* class and OutOfProcServerNode is in different assembly
                        // we have to pass down xmake build invocation to avoid circular dependency
                        OutOfProcServerNode.BuildCallback buildFunction = (commandLine) =>
                        {
                            // Count builds this node serves; TryCreateServerLifecycleEvent uses the count to tell
                            // a freshly spawned node from a reused one. No synchronization needed: the server
                            // serializes builds behind its busy mutex, which also publishes the value.
                            s_serverBuildCounter++;

                            int exitCode;
                            ExitType exitType;

                            if (!s_initialized)
                            {
                                exitType = ExitType.InitializationError;
                            }
                            else
                            {
                                exitType = Execute(commandLine);
                            }

                            exitCode = exitType == ExitType.Success ? 0 : 1;

                            return (exitCode, exitType.ToString());
                        };

                        OutOfProcServerNode serverNode = new(buildFunction, ProcessServerInstanceIdSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.ServerInstanceId]));

                        s_isServerNode = true;
                        shutdownReason = serverNode.Run(out nodeException);

                        FileUtilities.ClearCacheDirectory();
                        break;

                    default:
                        CommandLineSwitchException.Throw("InvalidNodeNumberValue", nodeMode.ToString());
                        break;
                }

                if (shutdownReason == NodeEngineShutdownReason.Error)
                {
                    Debug.WriteLine("An error has happened, throwing an exception");
                    throw nodeException;
                }

                if (shutdownReason != NodeEngineShutdownReason.BuildCompleteReuse)
                {
                    restart = false;
                }
            }
        }

        /// <summary>
        /// Process the /m: switch giving the CPU count
        /// </summary>
        /// <remarks>
        /// Internal for unit testing only
        /// </remarks>
        internal static int ProcessMaxCPUCountSwitch(string[] parameters)
        {
            int cpuCount = 1;

            if (parameters.Length > 0)
            {
                try
                {
                    cpuCount = int.Parse(parameters[parameters.Length - 1], CultureInfo.InvariantCulture);
                }
                catch (FormatException ex)
                {
                    CommandLineSwitchException.Throw("InvalidMaxCPUCountValue", parameters[parameters.Length - 1], ex.Message);
                }
                catch (OverflowException ex)
                {
                    CommandLineSwitchException.Throw("InvalidMaxCPUCountValue", parameters[parameters.Length - 1], ex.Message);
                }

                CommandLineSwitchException.VerifyThrow(cpuCount > 0 && cpuCount <= 1024, "InvalidMaxCPUCountValueOutsideRange", parameters[parameters.Length - 1]);
            }

            return cpuCount;
        }

        /// <summary>
        /// Figures out what project to build.
        /// Throws if it cannot figure it out.
        /// </summary>
        /// <param name="parameters"></param>
        /// <returns>The project filename/path.</returns>
        /// Internal for testing purposes
        internal static string ProcessProjectSwitch(
                                 string[] parameters,
                                 string[] projectsExtensionsToIgnore,
                                 DirectoryGetFiles getFiles)
        {
            Assumed.LessThanOrEqual(parameters.Length, 1, "Expect exactly one project at a time.");
            string projectFile = null;

            string projectDirectory = null;

            if (parameters.Length == 1)
            {
                projectFile = FileUtilities.FixFilePath(parameters[0]);

                if (FileSystems.Default.DirectoryExists(projectFile))
                {
                    // If the project file is actually a directory then change the directory to be searched
                    // and null out the project file
                    projectDirectory = projectFile;
                    projectFile = null;
                }
                else
                {
                    InitializationException.VerifyThrow(FileSystems.Default.FileExists(projectFile), "ProjectNotFoundError", projectFile);
                }
            }

            // We need to look in a directory for a project file...
            if (projectFile == null)
            {
                ValidateExtensions(projectsExtensionsToIgnore);
                HashSet<string> extensionsToIgnore = new HashSet<string>(projectsExtensionsToIgnore ?? [], StringComparer.OrdinalIgnoreCase);
                // Get all files in the current directory that have a proj-like extension
                string[] potentialProjectFiles = getFiles(projectDirectory ?? ".", "*.*proj");
                List<string> actualProjectFiles = new List<string>();
                if (potentialProjectFiles != null)
                {
                    foreach (string s in potentialProjectFiles)
                    {
                        if (!extensionsToIgnore.Contains(Path.GetExtension(s)) && !s.EndsWith("~", StringComparison.CurrentCultureIgnoreCase))
                        {
                            actualProjectFiles.Add(s);
                        }
                    }
                }

                // Get all files in the current directory that have a sln-like extension
                string[] potentialSolutionFiles = getFiles(projectDirectory ?? ".", "*.sln?");
                List<string> actualSolutionFiles = new List<string>();
                List<string> solutionFilterFiles = new List<string>();
                if (potentialSolutionFiles != null)
                {
                    foreach (string s in potentialSolutionFiles)
                    {
                        if (!extensionsToIgnore.Contains(Path.GetExtension(s)))
                        {
                            if (FileUtilities.IsSolutionFilterFilename(s))
                            {
                                solutionFilterFiles.Add(s);
                            }
                            else if (FileUtilities.IsSolutionFilename(s))
                            {
                                actualSolutionFiles.Add(s);
                            }
                        }
                    }
                }

                // If there is exactly 1 project file and exactly 1 solution file
                if (actualProjectFiles.Count == 1 && actualSolutionFiles.Count == 1)
                {
                    // Grab the name of both project and solution without extensions
                    string solutionName = Path.GetFileNameWithoutExtension(actualSolutionFiles[0]);
                    string projectName = Path.GetFileNameWithoutExtension(actualProjectFiles[0]);
                    // Compare the names and error if they are not identical
                    InitializationException.VerifyThrow(string.Equals(solutionName, projectName, StringComparison.OrdinalIgnoreCase), projectDirectory == null ? "AmbiguousProjectError" : "AmbiguousProjectDirectoryError", null, projectDirectory);
                    projectFile = actualSolutionFiles[0];
                }
                // If there is more than one solution file in the current directory we have no idea which one to use
                else if (actualSolutionFiles.Count > 1)
                {
                    InitializationException.VerifyThrow(false, projectDirectory == null ? "AmbiguousProjectError" : "AmbiguousProjectDirectoryError", null, projectDirectory, false);
                }
                // If there is more than one project file in the current directory we may be able to figure it out
                else if (actualProjectFiles.Count > 1)
                {
                    // We have more than one project, it is ambiguous at the moment
                    bool isAmbiguousProject = true;

                    // If there are exactly two projects and one of them is a .proj use that one and ignore the other
                    if (actualProjectFiles.Count == 2)
                    {
                        string firstPotentialProjectExtension = Path.GetExtension(actualProjectFiles[0]);
                        string secondPotentialProjectExtension = Path.GetExtension(actualProjectFiles[1]);

                        // If the two projects have the same extension we can't decide which one to pick
                        if (!string.Equals(firstPotentialProjectExtension, secondPotentialProjectExtension, StringComparison.OrdinalIgnoreCase))
                        {
                            // Check to see if the first project is the proj, if it is use it
                            if (string.Equals(firstPotentialProjectExtension, ".proj", StringComparison.OrdinalIgnoreCase))
                            {
                                projectFile = actualProjectFiles[0];
                                // We have made a decision
                                isAmbiguousProject = false;
                            }
                            // If the first project is not the proj check to see if the second one is the proj, if so use it
                            else if (string.Equals(secondPotentialProjectExtension, ".proj", StringComparison.OrdinalIgnoreCase))
                            {
                                projectFile = actualProjectFiles[1];
                                // We have made a decision
                                isAmbiguousProject = false;
                            }
                        }
                    }
                    InitializationException.VerifyThrow(!isAmbiguousProject, projectDirectory == null ? "AmbiguousProjectError" : "AmbiguousProjectDirectoryError", null, projectDirectory);
                }
                // if there are no project, solution filter, or solution files in the directory, we can't build
                else if (actualProjectFiles.Count == 0 &&
                         actualSolutionFiles.Count == 0 &&
                         solutionFilterFiles.Count == 0)
                {
                    InitializationException.Throw("MissingProjectError", null, null, false);
                }
                else
                {
                    // We are down to only one project, solution, or solution filter.
                    // If only 1 solution build the solution.  If only 1 project build the project. Otherwise, build the solution filter.
                    projectFile = actualSolutionFiles.Count == 1 ? actualSolutionFiles[0] : actualProjectFiles.Count == 1 ? actualProjectFiles[0] : solutionFilterFiles[0];
                    InitializationException.VerifyThrow(actualSolutionFiles.Count == 1 || actualProjectFiles.Count == 1 || solutionFilterFiles.Count == 1, projectDirectory == null ? "AmbiguousProjectError" : "AmbiguousProjectDirectoryError", null, projectDirectory);
                }
            }

            return projectFile;
        }

        /// <summary>
        /// On Unix, rebases a relative project path onto <c>$PWD</c> when <c>$PWD</c> physically resolves
        /// to the same directory as <see cref="Directory.GetCurrentDirectory"/>, keeping
        /// <c>$(MSBuildProjectFullPath)</c> stable across symlinked working directories.
        /// No-op on Windows, for absolute paths or paths containing <c>..</c>, when <c>PWD</c> is
        /// unset/relative/stale, or when change wave 18.10 is disabled.
        /// </summary>
        internal static string ResolveProjectPathAgainstLogicalCurrentDirectory(string projectFile)
        {
            if (!ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_10)
                || NativeMethodsShared.IsWindows
                || string.IsNullOrEmpty(projectFile)
                || Path.IsPathRooted(projectFile)
                // Bail on ".." segments: lexical normalization can escape the shared physical prefix,
                // so the logical and physical resolutions can end up pointing at different files.
                || FileUtilities.ContainsParentTraversalSegment(projectFile))
            {
                return projectFile;
            }

            string logicalCurrentDirectory = Environment.GetEnvironmentVariable("PWD");
            if (string.IsNullOrEmpty(logicalCurrentDirectory) || !Path.IsPathRooted(logicalCurrentDirectory))
            {
                return projectFile;
            }

            // Confirm $PWD physically resolves to the same directory as getcwd(); otherwise PWD is stale.
            string physicalPwd = NativeMethodsShared.RealPath(logicalCurrentDirectory);
            string physicalCwd = NativeMethodsShared.RealPath(Directory.GetCurrentDirectory());
            if (physicalPwd is null || physicalCwd is null
                || !string.Equals(physicalPwd, physicalCwd, StringComparison.Ordinal))
            {
                return projectFile;
            }

            string rebasedProjectFile = Path.GetFullPath(Path.Combine(logicalCurrentDirectory, projectFile));

            // This runs during command-line parsing before any build logger exists, so we cannot emit a
            // build message. Trace it via comm tracing (MSBUILDDEBUGCOMM) so the rebase is visible when
            // diagnosing path discrepancies, including MSBuild Server scenarios where the decision is
            // made client-side. The interpolated handler is a no-op unless comm tracing is enabled.
            CommunicationsUtilities.Trace($"ResolveProjectPathAgainstLogicalCurrentDirectory: rebased '{projectFile}' to '{rebasedProjectFile}' via $PWD='{logicalCurrentDirectory}'.");

            return rebasedProjectFile;
        }

        private static void ValidateExtensions(string[] projectExtensionsToIgnore)
        {
            if (projectExtensionsToIgnore?.Length > 0)
            {
                foreach (string extension in projectExtensionsToIgnore)
                {
                    // There has to be more than a . passed in as the extension.
                    InitializationException.VerifyThrow(extension?.Length >= 2, "InvalidExtensionToIgnore", extension);

                    // There is an invalid char in the extensionToIgnore.
                    InitializationException.VerifyThrow(extension.AsSpan().IndexOfAny(MSBuildConstants.InvalidPathChars) < 0, "InvalidExtensionToIgnore", extension, null, false);

                    // There were characters before the extension.
                    InitializationException.VerifyThrow(string.Equals(extension, Path.GetExtension(extension), StringComparison.OrdinalIgnoreCase), "InvalidExtensionToIgnore", extension, null, false);

                    // Make sure that no wild cards are in the string because for now we don't allow wild card extensions.
                    InitializationException.VerifyThrow(extension.IndexOfAny(MSBuildConstants.WildcardChars) == -1, "InvalidExtensionToIgnore", extension, null, false);
                }
            }
        }

        /// <summary>
        /// Figures out which targets are to be built.
        /// </summary>
        /// <param name="parameters"></param>
        /// <returns>List of target names.</returns>
        private static string[] ProcessTargetSwitch(string[] parameters)
        {
            foreach (string parameter in parameters)
            {
                int indexOfSpecialCharacter = parameter.AsSpan().IndexOfAny(XMakeElements.InvalidTargetNameCharacters);
                if (indexOfSpecialCharacter >= 0)
                {
                    CommandLineSwitchException.Throw("NameInvalid", nameof(XMakeElements.target), parameter, parameter[indexOfSpecialCharacter].ToString());
                }
            }
            return parameters;
        }

        /// <summary>
        /// The = sign is used to pair properties with their values on the command line.
        /// </summary>
        private static readonly char[] s_propertyValueSeparator = MSBuildConstants.EqualsChar;

        /// <summary>
        /// Determines which ToolsVersion was specified on the command line.  If more than
        /// one ToolsVersion was specified, we honor only the final ToolsVersion.
        /// </summary>
        /// <param name="parameters"></param>
        /// <returns></returns>
        private static string ProcessToolsVersionSwitch(string[] parameters)
        {
            if (parameters.Length > 0)
            {
                // We don't do any validation on the value of the ToolsVersion here, since we don't
                // know what a valid value looks like.  The engine will take care of this later.
                return parameters[parameters.Length - 1];
            }

            return null;
        }

        /// <summary>
        /// Figures out which properties were set on the command line.
        /// Internal for unit testing.
        /// </summary>
        /// <param name="parameters"></param>
        /// <returns>BuildProperty bag.</returns>
        internal static Dictionary<string, string> ProcessPropertySwitch(string[] parameters)
        {
            Dictionary<string, string> properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string parameter in parameters)
            {
                // split each <prop>=<value> string into 2 pieces, breaking on the first = that is found
                string[] parameterSections = parameter.Split(s_propertyValueSeparator, 2);

                Debug.Assert((parameterSections.Length >= 1) && (parameterSections.Length <= 2),
                    "String.Split() will return at least one string, and no more than two.");

                CommandLineSwitchException.VerifyThrow(parameterSections[0].Length > 0, "InvalidPropertyError", parameter);
                if (parameterSections.Length == 1)
                {
                    CommandLineSwitchException.Throw("MissingPropertyValueError", null, parameter);
                }

                // Validation of whether the property has a reserved name will occur when
                // we start to build: and it will be logged then, too.
                properties[parameterSections[0]] = parameterSections[1];
            }

            return properties;
        }

        /// <summary>
        /// Instantiates the loggers that are going to listen to events from this build.
        /// </summary>
        /// <returns>List of loggers.</returns>
        private static ILogger[] ProcessLoggingSwitches(
            CommandLineSwitches commandLineSwitches,
            bool terminalloggerOptIn,
            string aggregatedTerminalLoggerParameters,
            bool useSimpleErrorLogger,
            out List<DistributedLoggerRecord> distributedLoggerRecords,
            out LoggerVerbosity verbosity,
            out LoggerVerbosity originalVerbosity,
            int cpuCount,
            out ProfilerLogger profilerLogger,
            out bool enableProfiler,
            ref bool detailedSummary,
            bool filteredReplay)
        {
            string[] loggerSwitchParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Logger];
            string[] distributedLoggerSwitchParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.DistributedLogger];
            string[] verbositySwitchParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.Verbosity];
            bool noConsoleLogger = commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.NoConsoleLogger];
            bool distributedFileLogger = commandLineSwitches[CommandLineSwitches.ParameterlessSwitch.DistributedFileLogger];
            string[] fileLoggerParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.FileLoggerParameters]; // used by DistributedFileLogger
            string[] consoleLoggerParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.ConsoleLoggerParameters];
            string[] binaryLoggerParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.BinaryLogger];
            string[] profileEvaluationParameters = commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.ProfileEvaluation];

            // figure out which loggers are going to listen to build events
            string[][] groupedFileLoggerParameters = commandLineSwitches.GetFileLoggerParameters();

            // if verbosity level is not specified, use the default
            originalVerbosity = LoggerVerbosity.Normal;
            verbosity = originalVerbosity;

            if (commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.DetailedSummary))
            {
                detailedSummary = ProcessBooleanSwitch(commandLineSwitches[CommandLineSwitches.ParameterizedSwitch.DetailedSummary], defaultValue: true, resourceName: "InvalidDetailedSummaryValue");
            }

            if (verbositySwitchParameters.Length > 0)
            {
                // Read the last verbosity switch found
                originalVerbosity = ProcessVerbositySwitch(verbositySwitchParameters[verbositySwitchParameters.Length - 1]);
                verbosity = originalVerbosity;
            }

            var loggers = new List<ILogger>();

            var binlogVerbosity = verbosity;
            ProcessBinaryLogger(binaryLoggerParameters, loggers, ref binlogVerbosity, disableCopies: filteredReplay);

            // When returning the result of evaluation from the command line, do not use custom loggers.
            if (!useSimpleErrorLogger)
            {
                ProcessLoggerSwitch(loggerSwitchParameters, loggers, verbosity);
            }

            // Add any loggers which have been specified on the command line
            // Replay does not run a build for dotnet's injected logger to track.
            distributedLoggerRecords = ProcessDistributedLoggerSwitch(
                filteredReplay
                    ? distributedLoggerSwitchParameters.Where(parameter => !FilteredBinlogReplay.IsSdkLogger([parameter])).ToArray()
                    : distributedLoggerSwitchParameters,
                verbosity);

            // Otherwise choose default console logger: None, TerminalLogger, or the older ConsoleLogger
            if (useSimpleErrorLogger)
            {
                loggers.Add(new SimpleErrorLogger());
            }
            else if (terminalloggerOptIn)
            {
                ProcessTerminalLogger(noConsoleLogger, aggregatedTerminalLoggerParameters, distributedLoggerRecords, verbosity, cpuCount, loggers);
            }
            else
            {
                ProcessConsoleLoggerSwitch(noConsoleLogger, consoleLoggerParameters, distributedLoggerRecords, verbosity, cpuCount, loggers);
            }

            ProcessDistributedFileLogger(distributedFileLogger, fileLoggerParameters, distributedLoggerRecords);

            ProcessFileLoggers(groupedFileLoggerParameters, distributedLoggerRecords, cpuCount, loggers);

            // Show detailed summary but not for BinaryLogger.
            if (verbosity == LoggerVerbosity.Diagnostic)
            {
                detailedSummary = true;
            }

            verbosity = binlogVerbosity;

            profilerLogger = ProcessProfileEvaluationSwitch(profileEvaluationParameters, loggers, out enableProfiler);

            return loggers.ToArray();
        }

        /// <summary>
        /// Parameters for a particular logger may be passed in fragments that we have to aggregate: for example,
        ///   /flp:foo=bar;baz=biz /flp:boz=bez becomes "foo=bar;baz=biz;boz=bez"
        /// We are going to aggregate the LoggerParameters into one LoggerParameters string
        /// to do this we must first trim off the ; from the start and the end of the strings as
        /// this would interfere with the use of string.Join by possibly having ;; at the beginning or end of a
        /// logger parameter
        /// </summary>
        internal static string AggregateParameters(string anyPrefixingParameter, string[] parametersToAggregate)
        {
            for (int i = 0; i < parametersToAggregate.Length; i++)
            {
                parametersToAggregate[i] = parametersToAggregate[i].Trim(MSBuildConstants.SemicolonChar);
            }

            // Join the logger parameters into one string separated by semicolons
            string result = anyPrefixingParameter ?? string.Empty;

            // Ensure trailing ';' so parametersToAggregate are properly separated
            if (!string.IsNullOrEmpty(result) && result[result.Length - 1] != ';')
            {
                result += ';';
            }

            result += string.Join(";", parametersToAggregate);

            return result;
        }

        /// <summary>
        /// Add a file logger with the appropriate parameters to the loggers list for each
        /// non-empty set of file logger parameters provided.
        /// </summary>
        private static void ProcessFileLoggers(string[][] groupedFileLoggerParameters, List<DistributedLoggerRecord> distributedLoggerRecords, int cpuCount, List<ILogger> loggers)
        {
            for (int i = 0; i < groupedFileLoggerParameters.Length; i++)
            {
                // If we had no, say, "/fl5" then continue; we may have a "/fl6" and so on
                if (groupedFileLoggerParameters[i] == null)
                {
                    continue;
                }

                string fileParameters = "SHOWPROJECTFILE=TRUE;";
                // Use a default log file name of "msbuild.log", "msbuild1.log", "msbuild2.log", etc; put this first on the parameter
                // list so that any supplied log file parameter will override it
                if (i == 0)
                {
                    fileParameters += "logfile=msbuild.log;";
                }
                else
                {
                    fileParameters += $"logfile=msbuild{i}.log;";
                }

                if (groupedFileLoggerParameters[i].Length > 0)
                {
                    // Join the file logger parameters into one string separated by semicolons
                    fileParameters = AggregateParameters(fileParameters, groupedFileLoggerParameters[i]);
                }

                FileLogger fileLogger = new FileLogger();
                // Set to detailed by default, can be overridden by fileLoggerParameters
                LoggerVerbosity defaultFileLoggerVerbosity = LoggerVerbosity.Detailed;
                fileLogger.Verbosity = defaultFileLoggerVerbosity;

                // Check to see if there is a possibility we will be logging from an out-of-proc node.
                // If so (we're multi-proc or the in-proc node is disabled), we register a distributed logger.
                if (cpuCount == 1 && !Traits.Instance.InProcNodeDisabled)
                {
                    // We've decided to use the MP logger even in single proc mode.
                    // Switch it on here, rather than in the logger, so that other hosts that use
                    // the existing ConsoleLogger don't see the behavior change in single proc.
                    fileLogger.Parameters = $"ENABLEMPLOGGING;{fileParameters}";
                    loggers.Add(fileLogger);
                }
                else
                {
                    fileLogger.Parameters = fileParameters;

                    // For performance, register this logger using the forwarding logger mechanism, rather than as an old-style
                    // central logger.
                    DistributedLoggerRecord forwardingLoggerRecord = CreateForwardingLoggerRecord(fileLogger, fileParameters, defaultFileLoggerVerbosity);
                    distributedLoggerRecords.Add(forwardingLoggerRecord);
                }
            }
        }

        private static void ProcessBinaryLogger(string[] binaryLoggerParameters, List<ILogger> loggers, ref LoggerVerbosity verbosity, bool disableCopies)
        {
            if (binaryLoggerParameters == null || binaryLoggerParameters.Length == 0)
            {
                return;
            }

            // If we have a binary logger, force verbosity to diagnostic.
            // The only place where verbosity is used downstream is to determine whether to log task inputs.
            // Since we always want task inputs for a binary logger, set it to diagnostic.
            verbosity = LoggerVerbosity.Diagnostic;

            // Process the parameters to get distinct paths and configuration info
            var processedParams = BinaryLogger.ProcessParameters(binaryLoggerParameters);

            if (processedParams.DistinctParameterSets.Count == 0)
            {
                return;
            }

            // Log a message if duplicate paths were filtered out
            if (processedParams.DuplicateFilePaths.Count > 0)
            {
                Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("DuplicateBinaryLoggerPathsIgnored", string.Join(", ", processedParams.DuplicateFilePaths)));
            }

            if (!disableCopies && processedParams.AllConfigurationsIdentical && processedParams.AdditionalFilePaths.Count > 0)
            {
                // Optimized approach: single logger writing to one file, then copy to additional locations
                BinaryLogger logger = new() { Parameters = processedParams.DistinctParameterSets[0], AdditionalFilePaths = processedParams.AdditionalFilePaths };
                loggers.Add(logger);
            }
            else
            {
                // Create separate logger instances for each distinct configuration
                foreach (string paramSet in processedParams.DistinctParameterSets)
                {
                    BinaryLogger logger = new BinaryLogger { Parameters = paramSet };
                    loggers.Add(logger);
                }
            }
        }

        /// <summary>
        /// Process the noconsole switch and attach or not attach the correct console loggers
        /// </summary>
        internal static void ProcessConsoleLoggerSwitch(
            bool noConsoleLogger,
            string[] consoleLoggerParameters,
            List<DistributedLoggerRecord> distributedLoggerRecords,
            LoggerVerbosity verbosity,
            int cpuCount,
            List<ILogger> loggers)
        {
            // the console logger is always active, unless specifically disabled
            if (!noConsoleLogger)
            {
                // A central logger will be created for single proc and multiproc
                ConsoleLogger logger = new ConsoleLogger(verbosity);
                string consoleParameters = "SHOWPROJECTFILE=TRUE;";

                if ((consoleLoggerParameters?.Length > 0))
                {
                    consoleParameters = AggregateParameters(consoleParameters, consoleLoggerParameters);
                }

                // Always use ANSI escape codes when the build is initiated by server
                if (s_isServerNode)
                {
                    consoleParameters = $"PREFERCONSOLECOLOR;{consoleParameters}";
                }

                // Check to see if there is a possibility we will be logging from an out-of-proc node.
                // If so (we're multi-proc or the in-proc node is disabled), we register a distributed logger.
                if (cpuCount == 1 && !Traits.Instance.InProcNodeDisabled)
                {
                    // We've decided to use the MP logger even in single proc mode.
                    // Switch it on here, rather than in the logger, so that other hosts that use
                    // the existing ConsoleLogger don't see the behavior change in single proc.
                    logger.Parameters = $"ENABLEMPLOGGING;{consoleParameters}";
                    loggers.Add(logger);
                }
                else
                {
                    logger.Parameters = consoleParameters;

                    // For performance, register this logger using the forwarding logger mechanism, rather than as an old-style
                    // central logger.
                    DistributedLoggerRecord forwardingLoggerRecord = CreateForwardingLoggerRecord(logger, consoleParameters, verbosity);
                    distributedLoggerRecords.Add(forwardingLoggerRecord);
                }
            }
        }

        private static void ProcessTerminalLogger(bool noConsoleLogger,
            string aggregatedLoggerParameters,
            List<DistributedLoggerRecord> distributedLoggerRecords,
            LoggerVerbosity verbosity,
            int cpuCount,
            List<ILogger> loggers)
        {
            if (!noConsoleLogger)
            {
                // We can't use InternalsVisibleTo to access the internal TerminalLogger ctor from here, so we use reflection.
                // This can be fixed when we remove shared files across projects.
                var logger = (TerminalLogger)Activator.CreateInstance(typeof(TerminalLogger), BindingFlags.Instance | BindingFlags.NonPublic, null, [verbosity], null);
                logger.Parameters = aggregatedLoggerParameters;

                // Check to see if there is a possibility we will be logging from an out-of-proc node.
                // If so (we're multi-proc or the in-proc node is disabled), we register a distributed logger.
                if (cpuCount == 1 && !Traits.Instance.InProcNodeDisabled)
                {
                    loggers.Add(logger);
                }
                else
                {
                    /// If TerminalLogger runs as a distributed logger, MSBuild out-of-proc nodes might filter the events that will go to the main
                    /// node using an instance of <see cref="ConfigurableForwardingLogger"/> with the following parameters.
                    /// Important: Note that TerminalLogger is special-cased in <see cref="BackEnd.Logging.LoggingService.UpdateMinimumMessageImportance"/>
                    /// so changing this list may impact the minimum message importance logging optimization.
                    // For performance, register this logger using the forwarding logger mechanism.
                    distributedLoggerRecords.Add(CreateTerminalLoggerForwardingLoggerRecord(logger, aggregatedLoggerParameters, verbosity));
                }
            }
        }

        private static DistributedLoggerRecord CreateTerminalLoggerForwardingLoggerRecord(TerminalLogger centralLogger, string loggerParameters, LoggerVerbosity inputVerbosity)
        {
            string verbosityParameter = ExtractAnyLoggerParameter(loggerParameters, "verbosity", "v");
            string verbosityValue = ExtractAnyParameterValue(verbosityParameter);
            LoggerVerbosity effectiveVerbosity = inputVerbosity;
            if (!string.IsNullOrEmpty(verbosityValue))
            {
                effectiveVerbosity = ProcessVerbositySwitch(verbosityValue);
            }
            var tlForwardingType = typeof(ForwardingTerminalLogger);
            LoggerDescription forwardingLoggerDescription = new LoggerDescription(tlForwardingType.FullName, tlForwardingType.Assembly.FullName, null, loggerParameters, effectiveVerbosity);
            return new DistributedLoggerRecord(centralLogger, forwardingLoggerDescription);
        }

        /// <summary>
        /// Returns a DistributedLoggerRecord containing this logger and a ConfigurableForwardingLogger.
        /// Looks at the logger's parameters for any verbosity parameter in order to make sure it is setting up the ConfigurableForwardingLogger
        /// with the verbosity level that the logger will actually use.
        /// </summary>
        private static DistributedLoggerRecord CreateForwardingLoggerRecord(ILogger logger, string loggerParameters, LoggerVerbosity defaultVerbosity)
        {
            string verbosityParameter = ExtractAnyLoggerParameter(loggerParameters, "verbosity", "v");

            string verbosityValue = ExtractAnyParameterValue(verbosityParameter);

            LoggerVerbosity effectiveVerbosity = defaultVerbosity;
            if (!string.IsNullOrEmpty(verbosityValue))
            {
                effectiveVerbosity = ProcessVerbositySwitch(verbosityValue);
            }

            // Ensure that the forwarding logger is passed evaluation-finished
            // and project-started events unless the user has specified individual
            // events of interest.
            loggerParameters += ";FORWARDPROJECTCONTEXTEVENTS";

            // Gets the currently loaded assembly in which the specified class is defined
            Assembly engineAssembly = typeof(ProjectCollection).Assembly;
            string loggerClassName = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            string loggerAssemblyName = engineAssembly.GetName().FullName;
            LoggerDescription forwardingLoggerDescription = new LoggerDescription(loggerClassName, loggerAssemblyName, null, loggerParameters, effectiveVerbosity);
            DistributedLoggerRecord distributedLoggerRecord = new DistributedLoggerRecord(logger, forwardingLoggerDescription);

            return distributedLoggerRecord;
        }

        /// <summary>
        /// Process the file logger switches and attach the correct file loggers. Internal for testing
        /// </summary>
        internal static void ProcessDistributedFileLogger(
            bool distributedFileLogger,
            string[] fileLoggerParameters,
            List<DistributedLoggerRecord> distributedLoggerRecords)
        {
            if (distributedFileLogger)
            {
                string fileParameters = string.Empty;
                if ((fileLoggerParameters?.Length > 0))
                {
                    // Join the file logger parameters into one string separated by semicolons
                    fileParameters = AggregateParameters(null, fileLoggerParameters);
                }

                // Check to see if the logfile parameter has been set, if not set it to the current directory
                string logFileParameter = ExtractAnyLoggerParameter(fileParameters, "logfile");

                string logFileName = FileUtilities.FixFilePath(ExtractAnyParameterValue(logFileParameter));

                try
                {
                    // If the path is not an absolute path set the path to the current directory of the exe combined with the relative path
                    // If the string is empty then send it through as the distributed file logger WILL deal with EMPTY logfile paths
                    if (!string.IsNullOrEmpty(logFileName) && !Path.IsPathRooted(logFileName))
                    {
                        fileParameters = fileParameters.Replace(logFileParameter,
                            $"logFile={Path.Combine(Directory.GetCurrentDirectory(), logFileName)}");
                    }
                }
                catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
                {
                    throw new LoggerException(e.Message, e);
                }

                if (string.IsNullOrEmpty(logFileName))
                {
                    // If the string is not empty and it does not end in a ;, we need to add a ; to separate what is in the parameter from the logfile
                    // if the string is empty, no ; is needed because logfile is the only parameter which will be passed in
                    if (!string.IsNullOrEmpty(fileParameters) && !fileParameters.EndsWith(";", StringComparison.OrdinalIgnoreCase))
                    {
                        fileParameters += ";";
                    }

                    fileParameters += $"logFile={Path.Combine(Directory.GetCurrentDirectory(), msbuildLogFileName)}";
                }

                // Gets the currently loaded assembly in which the specified class is defined
                Assembly engineAssembly = typeof(ProjectCollection).Assembly;
                string loggerClassName = "Microsoft.Build.Logging.DistributedFileLogger";
                string loggerAssemblyName = engineAssembly.GetName().FullName;
                // Node the verbosity parameter is not used by the Distributed file logger so changing it here has no effect. It must be changed in the distributed file logger
                LoggerDescription forwardingLoggerDescription = new LoggerDescription(loggerClassName, loggerAssemblyName, null, fileParameters, LoggerVerbosity.Detailed);
                // Use the null as the central Logger, this will cause the engine to instantiate the NullCentralLogger, this logger will throw an exception if anything except for the buildstarted and buildFinished events are sent
                DistributedLoggerRecord distributedLoggerRecord = new DistributedLoggerRecord(null, forwardingLoggerDescription);
                distributedLoggerRecords.Add(distributedLoggerRecord);
            }
        }

        /// <summary>
        /// Given a string of aggregated parameters, such as "foo=bar;baz;biz=boz" and a list of parameter names,
        /// such as "biz", tries to find and return the LAST matching parameter, such as "biz=boz"
        /// </summary>
        internal static string ExtractAnyLoggerParameter(string parameters, params string[] parameterNames)
        {
            string[] nameValues = parameters.Split(MSBuildConstants.SemicolonChar);
            string result = null;

            foreach (string nameValue in nameValues)
            {
                foreach (string name in parameterNames)
                {
                    bool found = nameValue.StartsWith($"{name}=", StringComparison.OrdinalIgnoreCase) ||   // Parameters with value, such as "logfile=foo.txt"
                                 string.Equals(name, nameValue, StringComparison.OrdinalIgnoreCase);       // Parameters without value, such as "append"

                    if (found)
                    {
                        result = nameValue;
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Given a parameter, such as "foo=bar", tries to find and return
        /// the value part, ie "bar"; otherwise returns null.
        /// </summary>
        private static string ExtractAnyParameterValue(string parameter)
        {
            string value = null;

            if (!string.IsNullOrEmpty(parameter))
            {
                string[] nameValuePair = parameter.Split(MSBuildConstants.EqualsChar);

                value = (nameValuePair.Length > 1) ? nameValuePair[1] : null;
            }

            return value;
        }

        /// <summary>
        /// Figures out what verbosity level to assign to loggers.
        /// </summary>
        /// <remarks>
        /// Internal for unit testing only
        /// </remarks>
        /// <param name="value"></param>
        /// <returns>The logger verbosity level.</returns>
        internal static LoggerVerbosity ProcessVerbositySwitch(string value)
        {
            LoggerVerbosity verbosity = LoggerVerbosity.Normal;

            if (string.Equals(value, "q", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "quiet", StringComparison.OrdinalIgnoreCase))
            {
                verbosity = LoggerVerbosity.Quiet;
            }
            else if (string.Equals(value, "m", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(value, "minimal", StringComparison.OrdinalIgnoreCase))
            {
                verbosity = LoggerVerbosity.Minimal;
            }
            else if (string.Equals(value, "n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(value, "normal", StringComparison.OrdinalIgnoreCase))
            {
                verbosity = LoggerVerbosity.Normal;
            }
            else if (string.Equals(value, "d", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(value, "detailed", StringComparison.OrdinalIgnoreCase))
            {
                verbosity = LoggerVerbosity.Detailed;
            }
            else if (string.Equals(value, "diag", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(value, "diagnostic", StringComparison.OrdinalIgnoreCase))
            {
                verbosity = LoggerVerbosity.Diagnostic;
            }
            else
            {
                CommandLineSwitchException.Throw("InvalidVerbosityError", value);
            }

            return verbosity;
        }

        /// <summary>
        /// Figures out which additional loggers are going to listen to build events.
        /// </summary>
        /// <returns>List of loggers.</returns>
        private static void ProcessLoggerSwitch(string[] parameters, List<ILogger> loggers, LoggerVerbosity verbosity)
        {
            foreach (string parameter in parameters)
            {
                string unquotedParameter = QuotingUtilities.Unquote(parameter);

                LoggerDescription loggerDescription = ParseLoggingParameter(parameter, unquotedParameter, verbosity);

                if (CreateAndConfigureLogger(loggerDescription, verbosity, unquotedParameter, out ILogger logger))
                {
                    loggers.Add(logger);
                }
            }
        }

        /// <summary>
        /// Parses command line arguments describing the distributed loggers
        /// </summary>
        /// <returns>List of distributed logger records</returns>
        private static List<DistributedLoggerRecord> ProcessDistributedLoggerSwitch(string[] parameters, LoggerVerbosity verbosity)
        {
            List<DistributedLoggerRecord> distributedLoggers = new List<DistributedLoggerRecord>();

            foreach (string parameter in parameters)
            {
                // split each <central logger>|<node logger> string into two pieces, breaking on the first | that is found
                var loggerSpec = QuotingUtilities.SplitUnquoted(parameter, 2, true /* keep empty splits */, false /* keep quotes */, out _, '*');

                Assumed.InRange(loggerSpec.Count, 1, 2, "SplitUnquoted() must return at least one string, and no more than two.");

                string unquotedParameter = QuotingUtilities.Unquote(loggerSpec[0]);
                LoggerDescription centralLoggerDescription =
                    ParseLoggingParameter(loggerSpec[0], unquotedParameter, verbosity);

                if (!CreateAndConfigureLogger(centralLoggerDescription, verbosity, unquotedParameter, out ILogger centralLogger))
                {
                    continue;
                }

                // By default if no forwarding logger description is specified the same logger is used for both functions
                LoggerDescription forwardingLoggerDescription = centralLoggerDescription;

                if (loggerSpec.Count > 1)
                {
                    unquotedParameter = QuotingUtilities.Unquote(loggerSpec[1]);
                    forwardingLoggerDescription = ParseLoggingParameter(loggerSpec[1], unquotedParameter, verbosity);
                }

                DistributedLoggerRecord distributedLoggerRecord =
                    new DistributedLoggerRecord(centralLogger, forwardingLoggerDescription);

                distributedLoggers.Add(distributedLoggerRecord);
            }

            return distributedLoggers;
        }

        /// <summary>
        /// Parse a command line logger argument into a LoggerDescription structure
        /// </summary>
        /// <param name="parameter">the command line string</param>
        /// <param name="unquotedParameter">the command line string</param>
        /// <param name="verbosity">logging verbosity</param>
        /// <returns></returns>
        private static LoggerDescription ParseLoggingParameter(string parameter, string unquotedParameter, LoggerVerbosity verbosity)
        {
            string loggerClassName;
            string loggerParameters = null;
            bool isOptional = false;

            // split each <logger type>;<logger parameters> string into two pieces, breaking on the first ; that is found
            var loggerSpec = QuotingUtilities.SplitUnquoted(parameter, 2, true /* keep empty splits */, false /* keep quotes */, out _, ';');

            Assumed.InRange(loggerSpec.Count, 1, 2, "SplitUnquoted() must return at least one string, and no more than two.");

            // check that the logger is specified
            CommandLineSwitchException.VerifyThrow(loggerSpec[0].Length > 0,
                "InvalidLoggerError", unquotedParameter);

            // extract logger parameters if present
            if (loggerSpec.Count == 2)
            {
                loggerParameters = QuotingUtilities.Unquote(loggerSpec[1]);
            }

            // split each <logger class>,<logger assembly>[,<option1>][,option2] parameters string into pieces
            var loggerTypeSpec = QuotingUtilities.SplitUnquoted(loggerSpec[0], int.MaxValue, true /* keep empty splits */, false /* keep quotes */, out _, ',');

            Assumed.Positive(loggerTypeSpec.Count, "SplitUnquoted() must return at least one string");

            string loggerAssemblySpec;

            // if the logger class and assembly are both specified
            if (loggerTypeSpec.Count >= 2)
            {
                loggerClassName = QuotingUtilities.Unquote(loggerTypeSpec[0]);
                loggerAssemblySpec = QuotingUtilities.Unquote(loggerTypeSpec[1]);
            }
            else
            {
                loggerClassName = string.Empty;
                loggerAssemblySpec = QuotingUtilities.Unquote(loggerTypeSpec[0]);
            }

            // Loop through the remaining items as options
            for (int i = 2; i < loggerTypeSpec.Count; i++)
            {
                if (string.Equals(loggerTypeSpec[i] as string, nameof(isOptional), StringComparison.OrdinalIgnoreCase))
                {
                    isOptional = true;
                }
            }

            CommandLineSwitchException.VerifyThrow(loggerAssemblySpec.Length > 0,
                "InvalidLoggerError", unquotedParameter);

            string loggerAssemblyName = null;
            string loggerAssemblyFile = null;

            // DDB Bug msbuild.exe -Logger:FileLogger,Microsoft.Build.Engine fails due to moved engine file.
            // Only add strong naming if the assembly is a non-strong named 'Microsoft.Build.Engine' (i.e, no additional characteristics)
            // Concat full Strong Assembly to match v4.0
            if (string.Equals(loggerAssemblySpec, "Microsoft.Build.Engine", StringComparison.OrdinalIgnoreCase))
            {
                loggerAssemblySpec = "Microsoft.Build.Engine,Version=4.0.0.0,Culture=neutral,PublicKeyToken=b03f5f7f11d50a3a";
            }

            // figure out whether the assembly's identity (strong/weak name), or its filename/path is provided
            string testFile = FileUtilities.FixFilePath(loggerAssemblySpec);
            if (FileSystems.Default.FileExists(testFile))
            {
                loggerAssemblyFile = testFile;
            }
            else
            {
                loggerAssemblyName = loggerAssemblySpec;
            }

            return new LoggerDescription(loggerClassName, loggerAssemblyName, loggerAssemblyFile, loggerParameters, verbosity, isOptional);
        }

        /// <summary>
        /// Loads a logger from its assembly, instantiates it, and handles errors.
        /// </summary>
        /// <returns>Instantiated logger.</returns>
        private static bool CreateAndConfigureLogger(
            LoggerDescription loggerDescription,
            LoggerVerbosity verbosity,
            string unquotedParameter,
            out ILogger logger)
        {
            logger = null;
            try
            {
                logger = loggerDescription.CreateLogger();

                InitializationException.VerifyThrow(logger != null, "XMake.LoggerNotFoundError", unquotedParameter);
            }
            catch (IOException e) when (!loggerDescription.IsOptional)
            {
                InitializationException.Throw("XMake.LoggerCreationError", unquotedParameter, e, false, [loggerDescription.Name, (e == null) ? String.Empty : e.Message]);
            }
            catch (BadImageFormatException e) when (!loggerDescription.IsOptional)
            {
                InitializationException.Throw("XMake.LoggerCreationError", unquotedParameter, e, false, [loggerDescription.Name, (e == null) ? String.Empty : e.Message]);
            }
            catch (SecurityException e) when (!loggerDescription.IsOptional)
            {
                InitializationException.Throw("XMake.LoggerCreationError", unquotedParameter, e, false, [loggerDescription.Name, (e == null) ? String.Empty : e.Message]);
            }
            catch (ReflectionTypeLoadException e) when (!loggerDescription.IsOptional)
            {
                InitializationException.Throw("XMake.LoggerCreationError", unquotedParameter, e, false, [loggerDescription.Name, (e == null) ? String.Empty : e.Message]);
            }
            catch (MemberAccessException e) when (!loggerDescription.IsOptional)
            {
                InitializationException.Throw("XMake.LoggerCreationError", unquotedParameter, e, false, [loggerDescription.Name, (e == null) ? String.Empty : e.Message]);
            }
            catch (TargetInvocationException e) when (!loggerDescription.IsOptional)
            {
                InitializationException.Throw("LoggerFatalError", unquotedParameter, e.InnerException, true);
            }
            catch (Exception e) when (loggerDescription.IsOptional)
            {
                Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("OptionalLoggerCreationMessage", loggerDescription.Name, e.Message));
                return false;
            }

            // Configure the logger by setting the verbosity level and parameters
            try
            {
                // set its verbosity level
                logger.Verbosity = verbosity;

                // set the logger parameters (if any)
                if (loggerDescription.LoggerSwitchParameters != null)
                {
                    logger.Parameters = loggerDescription.LoggerSwitchParameters;
                }
            }
            catch (LoggerException)
            {
                // Logger failed politely during parameter/verbosity setting
                throw;
            }
            catch (Exception e)
            {
                InitializationException.Throw("LoggerFatalError", unquotedParameter, e, true);
            }

            return true;
        }

        private static void ReplayBinaryLog(
            string binaryLogFilePath,
            ILogger[] loggers,
            IEnumerable<DistributedLoggerRecord> distributedLoggerRecords,
            int cpuCount,
            bool isBuildCheckEnabled)
        {

            var replayEventSource = new BinaryLogReplayEventSource() { AllowForwardCompatibility = true };

            // Required when AllowForwardCompatibility is true — the reader requires a subscriber
            // for recoverable errors when skipping unknown events from newer-version binlogs.
            // For same-version binlogs the skip flags are not set, so this handler never fires.
            replayEventSource.RecoverableReadError += _ => { };

            var eventSource = isBuildCheckEnabled ?
                BuildCheckReplayModeConnector.GetMergedEventSource(BuildManager.DefaultBuildManager, replayEventSource) :
                replayEventSource;

            foreach (var distributedLoggerRecord in distributedLoggerRecords)
            {
                ILogger centralLogger = distributedLoggerRecord.CentralLogger;
                if (centralLogger is INodeLogger nodeLogger)
                {
                    nodeLogger.Initialize(eventSource, cpuCount);
                }
                else
                {
                    centralLogger?.Initialize(eventSource);
                }
            }

            foreach (var logger in loggers)
            {
                if (logger is INodeLogger nodeLogger)
                {
                    nodeLogger.Initialize(eventSource, cpuCount);
                }
                else
                {
                    logger.Initialize(eventSource);
                }
            }

            try
            {
                replayEventSource.Replay(binaryLogFilePath, s_buildCancellationSource.Token);

                if (replayEventSource.FormatVersionMismatchWarning is string warning)
                {
                    Console.WriteLine(warning);
                }
            }
            catch (Exception ex)
            {
                var message = ResourceUtilities.FormatResourceStringStripCodeAndKeyword("InvalidLogFileFormat", ex.Message);
                Console.WriteLine(message);
            }

            foreach (var logger in loggers)
            {
                logger.Shutdown();
            }

            foreach (var distributedLoggerRecord in distributedLoggerRecords)
            {
                distributedLoggerRecord.CentralLogger?.Shutdown();
            }
        }

#if FEATURE_XML_SCHEMA_VALIDATION
        /// <summary>
        /// Figures out if the project needs to be validated against a schema.
        /// </summary>
        /// <param name="parameters"></param>
        /// <returns>The schema to validate against, or null.</returns>
        private static string ProcessValidateSwitch(string[] parameters)
        {
            string schemaFile = null;

            foreach (string parameter in parameters)
            {
                InitializationException.VerifyThrow(schemaFile == null, "MultipleSchemasError", parameter);
                string fileName = FileUtilities.FixFilePath(parameter);
                InitializationException.VerifyThrow(FileSystems.Default.FileExists(fileName), "SchemaNotFoundError", fileName);

                schemaFile = Path.Combine(Directory.GetCurrentDirectory(), fileName);
            }

            return schemaFile;
        }
#endif

        /// <summary>
        /// Given an invalid ToolsVersion string and the collection of valid toolsets,
        /// throws an InitializationException with the appropriate message.
        /// </summary>
        private static void ThrowInvalidToolsVersionInitializationException(IEnumerable<Toolset> toolsets, string toolsVersion)
        {
            string toolsVersionList = string.Empty;
            foreach (Toolset toolset in toolsets)
            {
                toolsVersionList += $"\"{toolset.ToolsVersion}\", ";
            }

            // Remove trailing comma and space
            if (toolsVersionList.Length > 0)
            {
                toolsVersionList = toolsVersionList.Substring(0, toolsVersionList.Length - 2);
            }

            string message = ResourceUtilities.FormatResourceStringStripCodeAndKeyword(
                "UnrecognizedToolsVersion",
                toolsVersion,
                toolsVersionList);
            message = ResourceUtilities.FormatResourceStringStripCodeAndKeyword("InvalidToolsVersionError", message);

            InitializationException.Throw(message, toolsVersion);
        }

        /// <summary>
        /// Displays the application version message/logo.
        /// </summary>
        private static void DisplayVersionMessageIfNeeded(bool recursing, bool useTerminalLogger, bool noLogo, CommandLineSwitches commandLineSwitches)
        {
            if (recursing)
            {
                return;
            }

            // Show the versioning information if the user has not disabled it or msbuild is not running in a mode
            //  where it is not appropriate to show the versioning information (information querying mode that can be plugged into CLI scripts,
            //  terminal logger mode, where we want to display only the most relevant info, while output is not meant for investigation).
            // NOTE: response files are not reflected in this check. So enabling TL in response file will lead to version message still being shown.
            bool shouldShowLogo = !noLogo &&
                                  !commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.Preprocess) &&
                                  !commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.GetProperty) &&
                                  !commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.GetItem) &&
                                  !commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.GetTargetResult) &&
                                  !commandLineSwitches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.FeatureAvailability) &&
                                  !useTerminalLogger;

            if (shouldShowLogo)
            {
                Console.WriteLine(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("MSBuildVersionMessage", ProjectCollection.DisplayVersion, NativeMethods.FrameworkName));
            }
        }

        /// <summary>
        /// Displays the help message that explains switch usage and syntax.
        /// </summary>
        private static void ShowHelpMessage()
        {
            // NOTE: the help message is broken into pieces because localization
            // prefers it that way -- see VSW #482758 "Entire command line help
            // message is stored in a single resource"
            Console.WriteLine(AssemblyResources.GetString("HelpMessage_1_Syntax"));
            Console.WriteLine(AssemblyResources.GetString("HelpMessage_2_Description"));
            Console.WriteLine(AssemblyResources.GetString("HelpMessage_3_SwitchesHeader"));
            foreach (string parameterizedSwitchRsouceId in CommandLineSwitches.GetParameterizedSwitchResourceIds())
            {
                Console.WriteLine(AssemblyResources.GetString(parameterizedSwitchRsouceId));
            }
            foreach (string parameterlessSwitchRsouceId in CommandLineSwitches.GetParameterlessSwitchResourceIds())
            {
                Console.WriteLine(AssemblyResources.GetString(parameterlessSwitchRsouceId));
            }
            Console.WriteLine(AssemblyResources.GetString("HelpMessage_7_ResponseFile"));
            Console.WriteLine(AssemblyResources.GetString("HelpMessage_16_Examples"));
            Console.WriteLine(AssemblyResources.GetString("HelpMessage_37_DocsLink"));
        }

        /// <summary>
        /// Displays a message prompting the user to look up help.
        /// </summary>
        private static void ShowHelpPrompt()
        {
            Console.WriteLine(AssemblyResources.GetString("HelpPrompt"));
        }

        private static void PrintResponseFileNotices()
        {
            Console.WriteLine(
                AssemblyResources.GetString(
                    commandLineParser.IncludedResponseFiles.Count == 1
                        ? "PickedUpSwitchesFromResponseFile"
                        : "PickedUpSwitchesFromResponseFiles"));

            foreach (string responseFilePath in commandLineParser.IncludedResponseFiles)
            {
                Console.WriteLine($"  {responseFilePath}");
            }
        }

        /// <summary>
        /// Displays the build engine's version number.
        /// </summary>
        private static void ShowVersion()
        {
            Console.WriteLine(ProjectCollection.Version.ToString());
        }

        private static void ShowFeatureAvailability(string[] features)
        {
            if (features.Length == 1)
            {
                string featureName = features[0];
                FeatureStatus availability = Features.CheckFeatureAvailability(featureName);
                Console.WriteLine(availability);
            }
            else
            {
                var jsonNode = new JsonObject();
                foreach (string featureName in features)
                {
                    jsonNode[featureName] = Features.CheckFeatureAvailability(featureName).ToString();
                }

                var options = new JsonSerializerOptions() { AllowTrailingCommas = false, WriteIndented = true };
                Console.WriteLine(jsonNode.ToJsonString(options));
            }
        }
    }
}
