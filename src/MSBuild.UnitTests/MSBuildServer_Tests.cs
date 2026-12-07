// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.CommandLine;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Server;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
#if NETFRAMEWORK
using Microsoft.IO;
#else
using System.IO;
#endif
using Shouldly;
using Xunit;
using Path = System.IO.Path;

namespace Microsoft.Build.Engine.UnitTests
{
    public class SleepingTask : Microsoft.Build.Utilities.Task
    {
        public int SleepTime { get; set; }

        /// <summary>
        /// Sleep for SleepTime milliseconds.
        /// </summary>
        /// <returns>Success on success.</returns>
        public override bool Execute()
        {
            Thread.Sleep(SleepTime);
            return !Log.HasLoggedErrors;
        }
    }

    // Marked multithreadable so that under /mt the engine runs it in-process on a server thread
    // (rather than routing it to a sidecar TaskHost), letting it observe the server process's GC mode.
    // The task only reads its own PID and GCSettings, so it is genuinely thread-safe.
    [Microsoft.Build.Framework.MSBuildMultiThreadableTask]
    public class ProcessIdTask : Microsoft.Build.Utilities.Task
    {
        [Output]
        public int Pid { get; set; }

        [Output]
        public bool IsServerGC { get; set; }

        /// <summary>
        /// Log the id for this process and whether it is running with Server GC.
        /// </summary>
        /// <returns></returns>
        public override bool Execute()
        {
            Pid = Process.GetCurrentProcess().Id;
            IsServerGC = System.Runtime.GCSettings.IsServerGC;
            return true;
        }
    }

    public class SidecarProcessIdTask : Microsoft.Build.Utilities.Task
    {
        /// <summary>
        /// Optional. When set, the task reports the value this process sees for that environment
        /// variable, so a test can tell whether a reused process picked up the current build's
        /// environment. Callers that only need the process id leave it unset.
        /// </summary>
        public string? EnvironmentVariableName { get; set; }

        [Output]
        public int Pid { get; set; }

        [Output]
        public string? EnvironmentVariableValue { get; set; }

        public override bool Execute()
        {
            Pid = Process.GetCurrentProcess().Id;

            if (!string.IsNullOrEmpty(EnvironmentVariableName))
            {
                EnvironmentVariableValue = Environment.GetEnvironmentVariable(EnvironmentVariableName);
            }

            return true;
        }
    }

    public class MSBuildServer_Tests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly TestEnvironment _env;
        private static string printPidContents = @$"
<Project>
<UsingTask TaskName=""ProcessIdTask"" AssemblyFile=""{Assembly.GetExecutingAssembly().Location}"" />
    <Target Name='AccessPID'>
        <ProcessIdTask>
            <Output PropertyName=""PID"" TaskParameter=""Pid"" />
        </ProcessIdTask>
        <Message Text=""[Work around Github issue #9667 with --interactive]Server ID is $(PID)"" Importance=""High"" />
    </Target>
</Project>";
        private static string sleepingTaskContentsFormat = @$"
<Project>
<UsingTask TaskName=""SleepingTask"" AssemblyFile=""{Assembly.GetExecutingAssembly().Location}"" />
    <Target Name='Sleep'>
        <!-- create a marker file that represents the build is started. -->
        <WriteLinesToFile File=""{{0}}"" />
        <SleepingTask SleepTime=""100000"" />
    </Target>
</Project>";

        public MSBuildServer_Tests(ITestOutputHelper output)
        {
            _output = output;
            _env = TestEnvironment.Create(_output);
        }

        public void Dispose() => _env.Dispose();

        [Fact]
        public void ServersAreIsolatedByResolvedChangeWave()
        {
            _env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            _env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);
            var project = _env.CreateFile("strict-server.proj", $"""
                <Project>
                  <UsingTask TaskName="ProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                  <UsingTask TaskName="StrictModeProbeTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                  <Target Name="Build">
                    <ProcessIdTask>
                      <Output PropertyName="PID" TaskParameter="Pid" />
                    </ProcessIdTask>
                    <Message Text="Server ID is $(PID)" Importance="high" />
                    <StrictModeProbeTask Behavior="ChangeCurrentDirectory" />
                  </Target>
                </Project>
                """);
            Dictionary<int, bool> strictModeByServerPid = [];
            // Unset and 999.999 resolve identically, so the last request may reuse the first server.
            (string? DisabledWave, bool StrictModeEnabled)[] requests =
            [
                (null, true),
                ("18.12", false),
                ("999.999", true),
            ];
            foreach ((string? disabledWave, bool strictModeEnabled) in requests)
            {
                _env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabledWave);
                string output = RunnerUtilities.ExecMSBuild(
                    BuildEnvironmentHelper.Instance.CurrentMSBuildExePath,
                    $"\"{project.Path}\" -m:1 -mt -nr:true", out bool success, false, _output);
                int pid = ParseNumber(output, "Server ID is ");
                if (strictModeByServerPid.TryGetValue(pid, out bool previousStrictModeEnabled))
                {
                    strictModeEnabled.ShouldBe(previousStrictModeEnabled,
                        "Requests with different resolved change waves must not reuse the same server process.");
                }
                else
                {
                    _env.WithTransientProcess(pid);
                    strictModeByServerPid.Add(pid, strictModeEnabled);
                }

                pid.ShouldNotBe(ParseNumber(output, "Process ID is "));
                success.ShouldBe(!strictModeEnabled, output);
                output.Contains("MSB4286").ShouldBe(strictModeEnabled, output);
            }
        }

        [Fact]
        public void MSBuildServerTest()
        {
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success, false, _output);
            success.ShouldBeTrue();
            int pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");
            pidOfInitialProcess.ShouldNotBe(pidOfServerProcess, "We started a server node to execute the target rather than running it in-proc, so its pid should be different.");

            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);
            success.ShouldBeTrue();
            int newPidOfInitialProcess = ParseNumber(output, "Process ID is ");
            newPidOfInitialProcess.ShouldNotBe(pidOfServerProcess, "We started a server node to execute the target rather than running it in-proc, so its pid should be different.");
            newPidOfInitialProcess.ShouldNotBe(pidOfInitialProcess, "Process started by two MSBuild executions should be different.");
            pidOfServerProcess.ShouldBe(ParseNumber(output, "Server ID is "), "Node used by both the first and second build should be the same.");

            // Prep to kill the long-lived task we're about to start.
            TransientTestFile markerFile = _env.ExpectFile();
            string? dir = Path.GetDirectoryName(markerFile.Path);
            using var watcher = new System.IO.FileSystemWatcher(dir!);
            watcher.Created += (o, e) =>
            {
                _output.WriteLine($"The marker file {markerFile.Path} was created. The build task has been started. Ready to kill the server.");
                // Kill the server
                Process.GetProcessById(pidOfServerProcess).KillTree(1000);
                _output.WriteLine($"The old server was killed.");
            };
            watcher.Filter = Path.GetFileName(markerFile.Path);
            watcher.EnableRaisingEvents = true;

            // Start long-lived task execution
            TransientTestFile sleepProject = _env.CreateFile("napProject.proj", string.Format(sleepingTaskContentsFormat, markerFile.Path));
            RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, sleepProject.Path, out _);

            // Ensure that a new build can still succeed and that its server node is different.
            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);

            success.ShouldBeTrue();
            newPidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int newServerProcessId = ParseNumber(output, "Server ID is ");
            // Register process to clean up (be killed) after tests ends.
            _env.WithTransientProcess(newServerProcessId);
            newPidOfInitialProcess.ShouldNotBe(pidOfInitialProcess, "Process started by two MSBuild executions should be different.");
            newPidOfInitialProcess.ShouldNotBe(newServerProcessId, "We started a server node to execute the target rather than running it in-proc, so its pid should be different.");
            pidOfServerProcess.ShouldNotBe(newServerProcessId, "Node used by both the first and second build should not be the same.");
        }

        [Fact]
        public void ReusedServerLoadsInputResultsCacheAndDoesNotLeakOverride()
        {
            _env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            _env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);
            _env.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", "0");

            TransientTestFolder folder = _env.CreateFolder(createFolder: true);
            string cachePath = Path.Combine(folder.Path, "result.cache");
            string projectTemplate = $$"""
                <Project>
                  <UsingTask TaskName="ProcessIdTask" AssemblyFile="{{Assembly.GetExecutingAssembly().Location}}" />
                  <Target Name="Build">
                    <ProcessIdTask>
                      <Output PropertyName="PID" TaskParameter="Pid" />
                    </ProcessIdTask>
                    <Message Text="Server ID is $(PID)" Importance="high" />
                    <Message Text="Marker: {0}" Importance="high" />
                  </Target>
                </Project>
                """;

            TransientTestFile project = _env.CreateFile(folder, "repro.proj", string.Format(CultureInfo.InvariantCulture, projectTemplate, "V1"));

            MSBuildClient.ShutdownServer(CancellationToken.None);

            try
            {
                // Build 1: populate output results cache on the server.
                string output1 = RunnerUtilities.ExecMSBuild(
                    BuildEnvironmentHelper.Instance.CurrentMSBuildExePath,
                    $"\"{project.Path}\" -t:Build -orc:\"{cachePath}\" -nr:true",
                    out bool success1,
                    false,
                    _output);
                success1.ShouldBeTrue(output1);
                int serverPid = ParseNumber(output1, "Server ID is ");
                _env.WithTransientProcess(serverPid);
                ParseNumber(output1, "Process ID is ").ShouldNotBe(serverPid, "Build 1 should run on the MSBuild Server.");
                output1.ShouldContain("Marker: V1");

                // Modify project so re-executing the target produces a distinct marker.
                File.WriteAllText(project.Path, string.Format(CultureInfo.InvariantCulture, projectTemplate, "V2"));

                // Build 2: load input results cache on the SAME reused server (issue #15574).
                string output2 = RunnerUtilities.ExecMSBuild(
                    BuildEnvironmentHelper.Instance.CurrentMSBuildExePath,
                    $"\"{project.Path}\" -t:Build -irc:\"{cachePath}\" -nr:true -v:diag",
                    out bool success2,
                    false,
                    _output);
                success2.ShouldBeTrue(output2);
                output2.ShouldNotContain("Marker: V2", customMessage: "Build 2 should be satisfied from the input results cache.");
                output2.ShouldContain(GetServerStatusMessage("MSBuildServerNodeReused", serverPid));

                // Build 3: build without -irc on the SAME reused server; Build 2's override must not leak.
                string output3 = RunnerUtilities.ExecMSBuild(
                    BuildEnvironmentHelper.Instance.CurrentMSBuildExePath,
                    $"\"{project.Path}\" -t:Build -nr:true",
                    out bool success3,
                    false,
                    _output);
                success3.ShouldBeTrue(output3);
                ParseNumber(output3, "Server ID is ").ShouldBe(serverPid, "Build 3 should reuse the same server.");
                output3.ShouldContain("Marker: V2", customMessage: "Build 3 without -irc must rebuild the updated project instead of reading Build 2's override cache.");
            }
            finally
            {
                MSBuildClient.ShutdownServer(CancellationToken.None);
            }
        }

        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14540")]
        [Fact]
        public void ServerSpawnAndReuseAreLoggedToBuildLog()
        {
            // Ensure a clean slate so the first build below deterministically spawns a new server node.
            MSBuildClient.ShutdownServer(CancellationToken.None);

            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            // First (cold) build: the server node is spawned for this build. The lifecycle message is
            // logged at low importance, so it only appears at diagnostic verbosity (and in a binary log).
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -verbosity:diagnostic", out bool success, false, _output);
            success.ShouldBeTrue();
            int serverPid = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(serverPid);
            ParseNumber(output, "Process ID is ").ShouldNotBe(serverPid, "The build should have run on a separate server node.");

            string spawnedMessage = GetServerStatusMessage("MSBuildServerNodeSpawned", serverPid);
            string reusedMessage = GetServerStatusMessage("MSBuildServerNodeReused", serverPid);

            output.ShouldContain(spawnedMessage);
            output.ShouldNotContain(reusedMessage);

            // Second (warm) build: the running server node is reused.
            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -verbosity:diagnostic", out success, false, _output);
            success.ShouldBeTrue();
            ParseNumber(output, "Server ID is ").ShouldBe(serverPid, "The second build should reuse the same server node.");

            output.ShouldContain(reusedMessage);
            output.ShouldNotContain(spawnedMessage);
        }

        [Fact]
        public void DeferredLoggerMessagesDoNotAccumulateAcrossServerBuilds()
        {
            MSBuildClient.ShutdownServer(CancellationToken.None);

            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            _env.SetEnvironmentVariable("CI", "1");

            string arguments = $"{project.Path} -terminalLogger:auto -verbosity:diagnostic";
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, arguments, out bool success, false, _output);
            success.ShouldBeTrue();
            int serverPid = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(serverPid);

            string terminalLoggerMessage = ResourceUtilities.GetResourceString("TerminalLoggerNotUsedAutomated");
            int initialMessageCount = Regex.Matches(output, Regex.Escape(terminalLoggerMessage)).Count;
            initialMessageCount.ShouldBeGreaterThan(0);

            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, arguments, out success, false, _output);
            success.ShouldBeTrue();
            ParseNumber(output, "Server ID is ").ShouldBe(serverPid);
            Regex.Matches(output, Regex.Escape(terminalLoggerMessage)).Count.ShouldBe(initialMessageCount);
        }

        [ActiveIssue("https://github.com/dotnet/msbuild/issues/15093")]
        [WindowsOnlyFact]
        public void ProcessPriorityDoesNotLeakAcrossServerBuilds()
        {
            MSBuildClient.ShutdownServer(CancellationToken.None);
            ProcessPriorityClass originalPriority = Process.GetCurrentProcess().PriorityClass;

            string projectContents = printPidContents.Replace(
                "</Target>",
                "<Message Text=\"Server priority is '$([System.Diagnostics.Process]::GetCurrentProcess().PriorityClass)'\" Importance=\"High\" /></Target>");
            TransientTestFile project = _env.CreateFile("testProject.proj", projectContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            // System.Diagnostics.Process is not allowlisted for .NET Framework property functions.
            _env.SetEnvironmentVariable("MSBUILDENABLEALLPROPERTYFUNCTIONS", "1");

            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -low", out bool success, false, _output);
            success.ShouldBeTrue();
            int serverPid = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(serverPid);
            output.ShouldContain("Server priority is 'BelowNormal'");

            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);
            success.ShouldBeTrue();
            ParseNumber(output, "Server ID is ").ShouldBe(serverPid);
            output.ShouldContain($"Server priority is '{originalPriority}'");
        }

        [Fact]
        public void ServerNotUsedReasonIsLoggedToBuildLog()
        {
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            // MSBuild Server is requested via the environment variable, but /nodereuse:false makes the
            // command line incompatible with the server, so the build falls back to running in-process.
            // The specific reason (node reuse disabled) must be recorded in the build log.
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} /nodereuse:false -verbosity:diagnostic", out bool success, false, _output);
            success.ShouldBeTrue();
            ParseNumber(output, "Process ID is ").ShouldBe(ParseNumber(output, "Server ID is "), "The build should have run in-process, not on a server node.");

            string reason = GetServerStatusMessage("MSBuildServerReasonNodeReuseDisabled");
            string notUsedMessage = GetServerStatusMessage("MSBuildServerNotUsedForBuild", reason);

            output.ShouldContain(notUsedMessage);
        }

        [Fact]
        public void ServerShortLivedForMultithreadedWhenNodeReuseOff()
        {
            // Ensure a clean slate so the build below deterministically spawns a new (short-lived) server node.
            MSBuildClient.ShutdownServer(CancellationToken.None);

            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            // A multithreaded (/mt) build with node reuse off still uses the server (for Server GC), but as a
            // short-lived node that tears itself down after this build. The lifecycle message must say so.
            _env.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", "1");
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} /nodereuse:false -verbosity:diagnostic", out bool success, false, _output);
            success.ShouldBeTrue();
            int serverPid = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(serverPid);
            ParseNumber(output, "Process ID is ").ShouldNotBe(serverPid, "The build should have run on a separate (short-lived) server node.");

            output.ShouldContain(GetServerStatusMessage("MSBuildServerNodeSpawnedShortLived", serverPid));
            // The ordinary (resident) spawn message must not appear for a short-lived server.
            output.ShouldNotContain(GetServerStatusMessage("MSBuildServerNodeSpawned", serverPid));
        }

        [Fact]
        public void ServerLifecycleMessagesAreAbsentForPlainBuild()
        {
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);

            // MSBuild Server is not requested for this invocation, so none of the server lifecycle messages
            // should be logged even at diagnostic verbosity (and the build runs in-process).
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "");
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -verbosity:diagnostic", out bool success, false, _output);
            success.ShouldBeTrue();
            ParseNumber(output, "Process ID is ").ShouldBe(ParseNumber(output, "Server ID is "), "The build should have run in-process, not on a server node.");

            output.ShouldNotContain(GetServerStatusMessage("MSBuildServerNodeSpawned", ParseNumber(output, "Server ID is ")));
            output.ShouldNotContain(GetServerStatusMessage("MSBuildServerNodeReused", ParseNumber(output, "Server ID is ")));
            // The not-used template (with its substituted reason) must not appear because the server was never requested.
            output.ShouldNotContain(GetServerStatusMessage("MSBuildServerNotUsedForBuild", GetServerStatusMessage("MSBuildServerReasonNodeReuseDisabled")));
        }

        /// <summary>
        /// Regression test for dotnet/msbuild#13940. With the server enabled, TerminalLogger
        /// auto-detection runs in the server node. It must honor the client's transmitted console
        /// configuration rather than the node's own (redirected) stdout. Here the build output is
        /// captured/redirected, so '-tl:auto' must fall back to the console logger and emit no
        /// TerminalLogger ANSI escape sequences.
        /// </summary>
        [Fact]
        public void TerminalLoggerAutoIsNotSelectedWhenServerOutputIsRedirected()
        {
            TransientTestFile project = _env.CreateFile("tlAutoProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            string output = RunnerUtilities.ExecMSBuild(
                BuildEnvironmentHelper.Instance.CurrentMSBuildExePath,
                $"{project.Path} -tl:auto",
                out bool success,
                false,
                _output);

            success.ShouldBeTrue();

            int pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(pidOfServerProcess);
            pidOfInitialProcess.ShouldNotBe(pidOfServerProcess, "The build should have run on a separate server node.");

            // The output is redirected here, so TerminalLogger must not be auto-selected; its
            // characteristic ANSI cursor-hide sequence must not appear in the captured output.
            output.ShouldNotContain("\x1b[?25l");
        }

        [Fact]
        public void VerifyMixedLegacyBehavior()
        {
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success, false, _output);
            success.ShouldBeTrue();
            int pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");
            // Register process to clean up (be killed) after tests ends.
            _env.WithTransientProcess(pidOfServerProcess);
            pidOfInitialProcess.ShouldNotBe(pidOfServerProcess, "We started a server node to execute the target rather than running it in-proc, so its pid should be different.");

            Environment.SetEnvironmentVariable("MSBUILDUSESERVER", "");
            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);
            success.ShouldBeTrue();
            pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int pidOfNewserverProcess = ParseNumber(output, "Server ID is ");
            pidOfInitialProcess.ShouldBe(pidOfNewserverProcess, "We did not start a server node to execute the target, so its pid should be the same.");

            Environment.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);
            success.ShouldBeTrue();
            pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            pidOfNewserverProcess = ParseNumber(output, "Server ID is ");
            pidOfInitialProcess.ShouldNotBe(pidOfNewserverProcess, "We started a server node to execute the target rather than running it in-proc, so its pid should be different.");
            pidOfServerProcess.ShouldBe(pidOfNewserverProcess, "Server node should be the same as from earlier.");

            if (pidOfServerProcess != pidOfNewserverProcess)
            {
                // Register process to clean up (be killed) after tests ends.
                _env.WithTransientProcess(pidOfNewserverProcess);
            }
        }

        [Fact]
        public void BuildsWhileBuildIsRunningOnServer()
        {
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);

            TransientTestFile markerFile = _env.ExpectFile();
            TransientTestFile sleepProject = _env.CreateFile("napProject.proj", string.Format(sleepingTaskContentsFormat, markerFile.Path));

            int pidOfServerProcess;
            Task t;
            // Start a server node and find its PID.
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success, false, _output);
            pidOfServerProcess = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(pidOfServerProcess);

            string? dir = Path.GetDirectoryName(markerFile.Path);
            // mre must be declared before watcher so that it is disposed after watcher.
            // Reversing this order would allow late FileSystemWatcher callbacks to call
            // mre.Set() on a disposed ManualResetEvent, causing an ObjectDisposedException.
            using ManualResetEvent mre = new ManualResetEvent(false);
            using var watcher = new System.IO.FileSystemWatcher(dir!);
            watcher.Created += (o, e) =>
            {
                _output.WriteLine($"The marker file {markerFile.Path} was created. The build task has been started.");
                mre.Set();
            };
            watcher.Filter = Path.GetFileName(markerFile.Path);
            watcher.EnableRaisingEvents = true;
            t = Task.Run(() =>
            {
                RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, sleepProject.Path, out _, false, _output);
            });

            // The server will soon be in use; make sure we don't try to use it before that happens.
            _output.WriteLine("Waiting for the server to be in use.");
            mre.WaitOne();
            _output.WriteLine("It's OK to go ahead.");

            Environment.SetEnvironmentVariable("MSBUILDUSESERVER", "0");

            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);
            success.ShouldBeTrue();
            ParseNumber(output, "Server ID is ").ShouldBe(ParseNumber(output, "Process ID is "), "There should not be a server node for this build.");

            Environment.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out success, false, _output);
            success.ShouldBeTrue();
            pidOfServerProcess.ShouldNotBe(ParseNumber(output, "Server ID is "), "The server should be otherwise occupied.");
            pidOfServerProcess.ShouldNotBe(ParseNumber(output, "Process ID is "), "There should not be a server node for this build.");
            ParseNumber(output, "Server ID is ").ShouldBe(ParseNumber(output, "Process ID is "), "Process ID and Server ID should coincide.");

            // Clean up process and tasks
            // 1st kill registered processes
            _env.Dispose();
            // 2nd wait for sleep task which will ends as soon as the process is killed above.
            t.Wait();
        }

        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14195", TestPlatforms.Windows)]
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void CanShutdownServerProcess(bool byBuildManager)
        {
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);

            // Start a server node and find its PID.
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success, false, _output);
            success.ShouldBeTrue();
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(pidOfServerProcess);

            var serverProcess = Process.GetProcessById(pidOfServerProcess);

            serverProcess.HasExited.ShouldBeFalse();

            if (byBuildManager)
            {
                BuildManager.DefaultBuildManager.ShutdownAllNodes();
            }
            else
            {
                bool serverIsDown = MSBuildClient.ShutdownServer(CancellationToken.None);
                serverIsDown.ShouldBeTrue();
            }

            serverProcess.WaitForExit(10_000);

            serverProcess.HasExited.ShouldBeTrue();
        }

        [Fact]
        public void CanShutdownServerProcessWhenNotRunning()
        {
            bool serverIsDown = MSBuildClient.ShutdownServer(CancellationToken.None);
            serverIsDown.ShouldBeTrue();
        }

        [Fact]
        public void ServerShouldNotRunWhenNodeReuseEqualsFalse()
        {
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path + " /nodereuse:false", out bool success, false, _output);
            success.ShouldBeTrue();
            int pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");
            pidOfInitialProcess.ShouldBe(pidOfServerProcess, "We started a server node even when nodereuse is false.");
        }

        [Fact]
        public void ServerShouldStartWhenBuildIsInteractive()
        {
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path + " -interactive", out bool success, false, _output);
            int pidOfInitialProcess = ParseNumber(output, "Process ID is ");
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");

            success.ShouldBeTrue();

            var serverProcess = Process.GetProcessById(pidOfServerProcess);

            serverProcess.HasExited.ShouldBeFalse();

            pidOfInitialProcess.ShouldNotBe(pidOfServerProcess, "We failed to start a server node when interactive is true.");
            bool serverIsDown = MSBuildClient.ShutdownServer(CancellationToken.None);
            serverIsDown.ShouldBeTrue();
        }

        [Fact]
        public void ServerStartsWhenMtPresentEvenWithoutEnvVar()
        {
            // Regression test for the "-mt implies MSBuild Server" routing decision
            // (investigation #9379, ShouldUseMSBuildServer / IsMultiThreadedRequested).
            // When MSBUILDUSESERVER is unset and the user passes -mt, the client should engage
            // the server automatically. Verified by running two builds back-to-back and asserting
            // the server process PID is the SAME for both — server reuse is the unique signature
            // of MSBuild server engagement (a non-server build would always get a fresh worker PID).
            TransientTestFile project = _env.CreateFile("testProject.proj", printPidContents);
            // Explicitly clear MSBUILDUSESERVER so we test the -mt-implies-server path, and isolate this
            // test's server with a unique handshake salt so it can't reuse/shut down an unrelated server.
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", null);
            _env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));

            // Make sure we start with no server running.
            MSBuildClient.ShutdownServer(CancellationToken.None);

            string output1 = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path + " -mt", out bool success1, false, _output);
            success1.ShouldBeTrue();
            int serverPid1 = ParseNumber(output1, "Server ID is ");
            // Register cleanup before any assertion so the server does not leak if an assertion throws.
            _env.WithTransientProcess(serverPid1);

            string output2 = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path + " -mt", out bool success2, false, _output);
            success2.ShouldBeTrue();
            int serverPid2 = ParseNumber(output2, "Server ID is ");

            serverPid1.ShouldBe(serverPid2, "When -mt implies server, two consecutive builds should reuse the same server process. PIDs were " + serverPid1 + " and " + serverPid2 + ".");

            // Clean up the server we spun up.
            MSBuildClient.ShutdownServer(CancellationToken.None);
        }

        [Fact]
        public void ServerStartsWhenMtInResponseFileEvenWithoutEnvVar()
        {
            // Regression test for rainersigwald's review concern (#13758): -mt enabled via a response file
            // (here a project Directory.Build.rsp) - not on the command line - must still implicitly engage the
            // server. This is the expected dogfooding mechanism, so the authoritative, response-file-aware parse
            // drives the decision. Verified the same way as ServerStartsWhenMtPresentEvenWithoutEnvVar: two builds
            // back-to-back reuse the SAME server PID, the unique signature of server engagement.
            TransientTestFolder folder = _env.CreateFolder();
            TransientTestFile project = _env.CreateFile(folder, "testProject.proj", printPidContents);
            // -mt comes ONLY from the response file; it is NOT passed on the command line below.
            _env.CreateFile(folder, "Directory.Build.rsp", "-mt");

            // Explicitly clear MSBUILDUSESERVER so we test the implicit path, and isolate this test's server with
            // a unique handshake salt so it can't reuse/shut down an unrelated server.
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", null);
            _env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));

            // Make sure we start with no server running.
            MSBuildClient.ShutdownServer(CancellationToken.None);

            string output1 = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success1, false, _output);
            success1.ShouldBeTrue();
            int serverPid1 = ParseNumber(output1, "Server ID is ");
            // Register cleanup before any assertion so the server does not leak if an assertion throws.
            _env.WithTransientProcess(serverPid1);

            string output2 = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success2, false, _output);
            success2.ShouldBeTrue();
            int serverPid2 = ParseNumber(output2, "Server ID is ");

            serverPid1.ShouldBe(serverPid2, "When -mt from a response file implies server, two consecutive builds should reuse the same server process. PIDs were " + serverPid1 + " and " + serverPid2 + ".");

            // Clean up the server we spun up.
            MSBuildClient.ShutdownServer(CancellationToken.None);
        }

#if NET
        /// <summary>
        /// Disabling node reuse (e.g. <c>-nr:false</c>, as <c>dotnet restore</c> does) must NOT prevent a
        /// multithreaded (/mt) build from using the server. Instead of skipping the server, the no-reuse intent is
        /// honored by shutting the server down after the build. This test verifies both halves: the build runs in a
        /// separate server process, and that process does not survive the build (so a subsequent build gets a fresh server).
        /// </summary>
        [Fact]
        public void MultiThreadedServerIsUsedButShutDownWhenNodeReuseDisabled()
        {
            // Clear MSBUILDUSESERVER so we exercise the -mt-implies-server path, and isolate this test's server
            // with a unique handshake salt and a clean environment.
            PrepareIsolatedServerEnv(useServer: false);
            TransientTestFile project = _env.CreateFile("mtNoReuseProbe.proj", GetServerGCProbeProjectContents(useTaskHostFactory: false));

            // Make sure we start with no server running.
            MSBuildClient.ShutdownServer(CancellationToken.None);

            try
            {
                // -mt forces the server on even though node reuse is disabled.
                string output1 = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -mt -nr:false", out bool success1, false, _output);
                success1.ShouldBeTrue();
                int clientPid1 = ParseNumber(output1, "Process ID is ");
                int serverPid1 = ParseNumber(output1, "TaskRanInPID=");
                // Register cleanup before any assertion so the server does not leak if an assertion throws.
                _env.WithTransientProcess(serverPid1);

                // The build ran in a separate server process: proof the server was engaged despite -nr:false.
                serverPid1.ShouldNotBe(clientPid1, "Even with node reuse disabled, -mt must run the build in the server node, not the entry process.");

                // Because node reuse is disabled, the server must not persist past the build: its process should exit.
                WaitForProcessExit(serverPid1).ShouldBeTrue($"Server process {serverPid1} should have been shut down after the build when node reuse is disabled.");

                // A second build cannot reuse the (now gone) server, so it must launch a fresh server process.
                string output2 = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -mt -nr:false", out bool success2, false, _output);
                success2.ShouldBeTrue();
                int serverPid2 = ParseNumber(output2, "TaskRanInPID=");
                _env.WithTransientProcess(serverPid2);
                serverPid2.ShouldNotBe(serverPid1, "With node reuse disabled, each -mt build should get a fresh, non-persistent server process.");
            }
            finally
            {
                // Ensure any server we spun up is torn down even if an assertion above fails.
                MSBuildClient.ShutdownServer(CancellationToken.None);
            }
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> for the process with the given PID to exit. Returns true if
        /// the process exited (or was already gone), false if it was still running when the timeout elapsed.
        /// </summary>
        private static bool WaitForProcessExit(int pid, int timeoutMs = 10000)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                return process.WaitForExit(timeoutMs);
            }
            catch (ArgumentException)
            {
                // No process with that PID is running - it has already exited.
                return true;
            }
        }
#endif

        [Fact]
        public void PropertyMSBuildStartupDirectoryOnServer()
        {
            // This test seems to be flaky, lets enable better logging to investigate it next time
            // TODO: delete after investigated its flakiness
            _env.WithTransientDebugEngineForNewProcesses(true);

            string reportMSBuildStartupDirectoryProperty = @$"
<Project>
    <UsingTask TaskName=""ProcessIdTask"" AssemblyFile=""{Assembly.GetExecutingAssembly().Location}"" />
	<Target Name=""DisplayMessages"">
        <ProcessIdTask>
            <Output PropertyName=""PID"" TaskParameter=""Pid"" />
        </ProcessIdTask>
        <Message Text=""[Work around Github issue #9667 with --interactive]Server ID is $(PID)"" Importance=""High"" />
		<Message Text=""[Work around Github issue #9667 with --interactive]:MSBuildStartupDirectory:$(MSBuildStartupDirectory):"" Importance=""high"" />
	</Target>
</Project>";

            TransientTestFile project = _env.CreateFile("testProject.proj", reportMSBuildStartupDirectoryProperty);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");

            // Start on current working directory
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"/t:DisplayMessages {project.Path}", out bool success, false, _output);
            success.ShouldBeTrue();
            int pidOfServerProcess = ParseNumber(output, "Server ID is ");
            _env.WithTransientProcess(pidOfServerProcess);
            output.ShouldContain($@":MSBuildStartupDirectory:{Environment.CurrentDirectory}:");

            // Start on transient project directory
            _env.SetCurrentDirectory(Path.GetDirectoryName(project.Path));
            output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"/t:DisplayMessages {project.Path}", out success, false, _output);
            int pidOfNewServerProcess = ParseNumber(output, "Server ID is ");
            if (pidOfServerProcess != pidOfNewServerProcess)
            {
                // Register process to clean up (be killed) after tests ends.
                _env.WithTransientProcess(pidOfNewServerProcess);
            }
            pidOfNewServerProcess.ShouldBe(pidOfServerProcess);
            output.ShouldContain($@":MSBuildStartupDirectory:{Environment.CurrentDirectory}:");
        }

        [Fact]
        public void BuildCheckWarningsAppearAcrossReusedServerBuilds()
        {
            _env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "1");
            _env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);

            TransientTestFile project = _env.CreateFile(
                "BuildCheckServerReuse.proj",
                $"""
                <Project DefaultTargets="Build">
                    <UsingTask TaskName="ProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                    <ItemGroup>
                        <None Include="input.txt" CopyToOutputDirectory="Always" />
                    </ItemGroup>
                    <Target Name="Build">
                        <ProcessIdTask>
                            <Output PropertyName="PID" TaskParameter="Pid" />
                        </ProcessIdTask>
                        <Message Text="Server ID is $(PID)" Importance="High" />
                    </Target>
                </Project>
                """);

            // First build without -check warms up the server (mirrors dotnet restore before dotnet build -check).
            string build1Output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"\"{project.Path}\"", out bool build1Success, false, _output);
            build1Success.ShouldBeTrue(build1Output);
            int serverPid = ParseNumber(build1Output, "Server ID is ");
            _env.WithTransientProcess(serverPid);
            serverPid.ShouldNotBe(ParseNumber(build1Output, "Process ID is "), "The build should run on MSBuild Server.");
            build1Output.ShouldNotContain("BC0106");

            // Second and third builds with -check reuse the same server and must both report BC0106.
            for (int i = 0; i < 2; i++)
            {
                string checkOutput = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"\"{project.Path}\" -check", out bool checkSuccess, false, _output);
                checkSuccess.ShouldBeTrue(checkOutput);
                int reusedServerPid = ParseNumber(checkOutput, "Server ID is ");
                if (reusedServerPid != serverPid)
                {
                    _env.WithTransientProcess(reusedServerPid);
                }

                reusedServerPid.ShouldBe(serverPid, "Subsequent builds should reuse the same MSBuild Server process.");
                checkOutput.ShouldContain("warning BC0106");
            }
        }

#if NET
        [ActiveIssue("https://github.com/dotnet/msbuild/issues/15108", TestPlatforms.Windows)]
        [Fact]
        public void ServerOwnsReusableSidecarsUntilShutdown()
        {
            PrepareIsolatedServerEnv(useServer: false);

            // A sidecar only exists when node reuse is on: TaskHostTask gates it on
            // EnableNodeReuse. CI disables node reuse by default, which would silently turn this
            // into a test of short-lived TaskHosts that exit on their own and never exercise
            // ownership at all.
            _env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);

            const string environmentVariableName = "MSBUILD_SERVER_OWNED_SIDECAR_TEST";
            _env.SetEnvironmentVariable(environmentVariableName, "first-build");
            TransientTestFile project = _env.CreateFile(
                "serverOwnedSidecar.proj",
                $"""
                <Project>
                    <UsingTask TaskName="ProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                    <UsingTask TaskName="SidecarProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                    <Target Name="Probe">
                        <ProcessIdTask>
                            <Output PropertyName="SERVER_PID" TaskParameter="Pid" />
                        </ProcessIdTask>
                        <SidecarProcessIdTask EnvironmentVariableName="{environmentVariableName}">
                            <Output PropertyName="SIDECAR_PID" TaskParameter="Pid" />
                            <Output PropertyName="SIDECAR_ENVIRONMENT" TaskParameter="EnvironmentVariableValue" />
                        </SidecarProcessIdTask>
                        <Message Text="Server ID is $(SERVER_PID)" Importance="High" />
                        <Message Text="Sidecar ID is $(SIDECAR_PID)" Importance="High" />
                        <Message Text="Sidecar environment is $(SIDECAR_ENVIRONMENT)" Importance="High" />
                    </Target>
                </Project>
                """);

            ShutdownBootstrapServer();

            try
            {
                string firstOutput = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"{project.Path} -mt -nodeReuse:true",
                    out bool firstSuccess,
                    false,
                    _output);

                firstSuccess.ShouldBeTrue();
                int serverPid = ParseNumber(firstOutput, "Server ID is ");
                int firstSidecarPid = ParseNumber(firstOutput, "Sidecar ID is ");
                _env.WithTransientProcess(serverPid);
                _env.WithTransientProcess(firstSidecarPid);
                firstOutput.ShouldContain("Sidecar environment is first-build");

                _env.SetEnvironmentVariable(environmentVariableName, "second-build");
                string secondOutput = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"{project.Path} -mt -nodeReuse:true",
                    out bool secondSuccess,
                    false,
                    _output);

                secondSuccess.ShouldBeTrue();
                ParseNumber(secondOutput, "Server ID is ").ShouldBe(serverPid);
                int secondSidecarPid = ParseNumber(secondOutput, "Sidecar ID is ");
                _env.WithTransientProcess(secondSidecarPid);
                secondOutput.ShouldContain("Sidecar environment is second-build");

                ShutdownBootstrapServer();
                WaitForProcessExit(serverPid).ShouldBeTrue($"Server process {serverPid} should exit after build-server shutdown.");

                // The guarantee under test: no TaskHost the server used may survive it. Whether the
                // second build reused the first TaskHost or got a new one depends on how node reuse
                // is configured in the environment, so assert about every process the server used
                // rather than about their identity.
                WaitForProcessExit(firstSidecarPid).ShouldBeTrue($"TaskHost process {firstSidecarPid} used by the server should exit with it.");
                WaitForProcessExit(secondSidecarPid).ShouldBeTrue($"TaskHost process {secondSidecarPid} used by the server should exit with it.");
            }
            finally
            {
                ShutdownBootstrapServer();
            }
        }

        /// <summary>
        /// Runs <c>build-server shutdown</c> against the bootstrap installation. The in-process
        /// <see cref="MSBuildClient.ShutdownServer"/> cannot be used here: it derives its handshake
        /// from the currently running MSBuild, which is a different installation than the bootstrap
        /// that served these builds, so it would not find that server.
        /// </summary>
        private void ShutdownBootstrapServer()
            => RunnerUtilities.RunProcessAndGetOutput(
                RunnerUtilities.BootstrapDotnetHostPath,
                "build-server shutdown --msbuild",
                out _,
                outputHelper: _output,
                environmentVariables: RunnerUtilities.GetBootstrapMSBuildEnvironmentVariables());

        [Theory]
        [InlineData(null)]
        [InlineData("18.12")]
        public void SidecarWithoutServerHonorsOwnershipChangeWave(string? disabledWave)
        {
            PrepareIsolatedServerEnv(useServer: false);
            _env.SetEnvironmentVariable(Traits.UseMSBuildServerEnvVarName, "0");
            _env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabledWave);

            // A sidecar only exists when node reuse is on, and CI disables it by default. Without
            // this the build would use a short-lived TaskHost that exits on its own, so the test
            // would pass without ever exercising ownership.
            _env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);

            TransientTestFile project = _env.CreateFile(
                "unownedSidecar.proj",
                $"""
                <Project>
                    <UsingTask TaskName="SidecarProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                    <Target Name="Probe">
                        <SidecarProcessIdTask EnvironmentVariableName="PATH">
                            <Output PropertyName="SIDECAR_PID" TaskParameter="Pid" />
                        </SidecarProcessIdTask>
                        <Message Text="Sidecar ID is $(SIDECAR_PID)" Importance="High" />
                    </Target>
                </Project>
                """);

            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"{project.Path} -mt -nodeReuse:true",
                out bool success,
                false,
                _output);

            success.ShouldBeTrue();
            int sidecarPid = ParseNumber(output, "Sidecar ID is ");
            _env.WithTransientProcess(sidecarPid);

            // Ownership ends the sidecar when its launcher exits. Opting out preserves pooling.
            WaitForProcessExit(sidecarPid).ShouldBe(disabledWave is null);
        }

        /// <summary>
        /// A build that asks its server to shut down afterwards must not be able to reach the resident
        /// server and shut that down instead. Before transient servers had their own identity, both
        /// resolved to the same pipe and mutex names, so <c>-mt -nodeReuse:false</c> killed the
        /// resident server every time.
        /// </summary>
        [Fact]
        public void TransientBuildDoesNotShutDownResidentServer()
        {
            PrepareIsolatedServerEnv(useServer: false);
            TransientTestFile project = _env.CreateFile("transientVsResident.proj", GetServerGCProbeProjectContents(useTaskHostFactory: false));

            ShutdownBootstrapServer();

            try
            {
                string residentOutput = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"{project.Path} -mt -nodeReuse:true",
                    out bool residentSuccess,
                    false,
                    _output);
                residentSuccess.ShouldBeTrue();
                int residentClientPid = ParseNumber(residentOutput, "Process ID is ");
                int residentPid = ParseNumber(residentOutput, "TaskRanInPID=");
                _env.WithTransientProcess(residentPid);
                residentPid.ShouldNotBe(residentClientPid, "The resident build must run in a server, not in-process.");

                string transientOutput = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"{project.Path} -mt -nodeReuse:false",
                    out bool transientSuccess,
                    false,
                    _output);
                transientSuccess.ShouldBeTrue();
                int transientClientPid = ParseNumber(transientOutput, "Process ID is ");
                int transientPid = ParseNumber(transientOutput, "TaskRanInPID=");
                _env.WithTransientProcess(transientPid);

                transientPid.ShouldNotBe(transientClientPid, "The transient build must run in a server, not in-process.");
                transientPid.ShouldNotBe(residentPid, "A transient build must run in its own server rather than borrowing the resident one.");
                WaitForProcessExit(transientPid).ShouldBeTrue($"Transient server {transientPid} should tear itself down after its build.");

                IsProcessRunning(residentPid).ShouldBeTrue($"Resident server {residentPid} must survive a transient build.");
            }
            finally
            {
                ShutdownBootstrapServer();
            }
        }

        /// <summary>
        /// Each transient build gets a server of its own. A single shared transient identity would make
        /// these contend: the second build would find the first's server holding the running mutex and
        /// fall back in-process, silently losing the server that <c>-mt</c> asked for.
        /// </summary>
        [Fact]
        public void ConcurrentTransientBuildsEachGetTheirOwnServer()
        {
            PrepareIsolatedServerEnv(useServer: false);

            // Hold each build open so the two genuinely overlap. If they happen not to overlap the
            // assertions below still hold, so this can only ever under-detect, never flake.
            TransientTestFile project = _env.CreateFile(
                "concurrentTransient.proj",
                $@"
<Project>
<UsingTask TaskName=""ProcessIdTask"" AssemblyFile=""{Assembly.GetExecutingAssembly().Location}"" />
<UsingTask TaskName=""SleepingTask"" AssemblyFile=""{Assembly.GetExecutingAssembly().Location}"" />
    <Target Name='Probe'>
        <ProcessIdTask>
            <Output PropertyName=""PID"" TaskParameter=""Pid"" />
        </ProcessIdTask>
        <Message Text=""TaskRanInPID=$(PID)"" Importance=""High"" />
        <SleepingTask SleepTime=""4000"" />
    </Target>
</Project>");

            ShutdownBootstrapServer();

            try
            {
                string arguments = $"{project.Path} -mt -nodeReuse:false";
                Task<(bool Success, string Output)> first = Task.Run(() =>
                {
                    string output = RunnerUtilities.ExecBootstrapedMSBuild(arguments, out bool success, false, _output);
                    return (success, output);
                });
                Task<(bool Success, string Output)> second = Task.Run(() =>
                {
                    string output = RunnerUtilities.ExecBootstrapedMSBuild(arguments, out bool success, false, _output);
                    return (success, output);
                });

                Task.WaitAll(first, second);

                first.Result.Success.ShouldBeTrue();
                second.Result.Success.ShouldBeTrue();

                int firstServerPid = ParseNumber(first.Result.Output, "TaskRanInPID=");
                int secondServerPid = ParseNumber(second.Result.Output, "TaskRanInPID=");
                _env.WithTransientProcess(firstServerPid);
                _env.WithTransientProcess(secondServerPid);

                int firstClientPid = ParseNumber(first.Result.Output, "Process ID is ");
                int secondClientPid = ParseNumber(second.Result.Output, "Process ID is ");

                // Falling back in-process is how contention shows up, so check that first: it would
                // otherwise look like success with the two PIDs merely differing.
                firstServerPid.ShouldNotBe(firstClientPid, "The first build must run in a server, not in-process.");
                secondServerPid.ShouldNotBe(secondClientPid, "The second build must run in a server, not in-process.");
                firstServerPid.ShouldNotBe(secondServerPid, "Concurrent transient builds must not share a server.");
            }
            finally
            {
                ShutdownBootstrapServer();
            }
        }

        /// <summary>
        /// A transient build with node reuse disabled must not adopt the resident server's reusable
        /// TaskHost. It must instead launch a non-reusable TaskHost for its own build.
        /// </summary>
        /// <remarks>
        /// This deliberately does not assert that the resident TaskHost is still alive afterwards.
        /// Its lifetime is independent of the server identity behavior under test, and asserting its
        /// survival is sensitive to unrelated MSBuild activity elsewhere on the machine.
        /// </remarks>
        [Fact]
        public void TransientBuildDoesNotAdoptResidentSidecars()
        {
            PrepareIsolatedServerEnv(useServer: false);

            // A sidecar only exists when node reuse is on, and CI disables it by default; without this
            // the resident build would use a short-lived TaskHost and the test would prove nothing.
            _env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);

            TransientTestFile project = _env.CreateFile(
                "residentSidecarVsTransient.proj",
                $"""
                <Project>
                    <UsingTask TaskName="ProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                    <UsingTask TaskName="SidecarProcessIdTask" AssemblyFile="{Assembly.GetExecutingAssembly().Location}" />
                    <Target Name="Probe">
                        <ProcessIdTask>
                            <Output PropertyName="SERVER_PID" TaskParameter="Pid" />
                        </ProcessIdTask>
                        <SidecarProcessIdTask>
                            <Output PropertyName="SIDECAR_PID" TaskParameter="Pid" />
                        </SidecarProcessIdTask>
                        <Message Text="Server ID is $(SERVER_PID)" Importance="High" />
                        <Message Text="Sidecar ID is $(SIDECAR_PID)" Importance="High" />
                    </Target>
                </Project>
                """);

            ShutdownBootstrapServer();

            try
            {
                string residentOutput = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"{project.Path} -mt -nodeReuse:true",
                    out bool residentSuccess,
                    false,
                    _output);
                residentSuccess.ShouldBeTrue();
                int residentPid = ParseNumber(residentOutput, "Server ID is ");
                int residentSidecarPid = ParseNumber(residentOutput, "Sidecar ID is ");
                _env.WithTransientProcess(residentPid);
                _env.WithTransientProcess(residentSidecarPid);

                string transientOutput = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"{project.Path} -mt -nodeReuse:false",
                    out bool transientSuccess,
                    false,
                    _output);
                transientSuccess.ShouldBeTrue();
                int transientPid = ParseNumber(transientOutput, "Server ID is ");
                int transientSidecarPid = ParseNumber(transientOutput, "Sidecar ID is ");
                _env.WithTransientProcess(transientPid);
                _env.WithTransientProcess(transientSidecarPid);

                transientPid.ShouldNotBe(residentPid, "A transient build must run in its own server rather than borrowing the resident one.");
                transientSidecarPid.ShouldNotBe(residentSidecarPid, "A transient build must bring its own TaskHost rather than adopting one owned by the resident server.");
                IsProcessRunning(residentPid).ShouldBeTrue($"Resident server {residentPid} must survive a transient build.");
            }
            finally
            {
                ShutdownBootstrapServer();
            }
        }

        /// <summary>
        /// Whether a process with the given PID is still running. Unlike <see cref="WaitForProcessExit"/>
        /// this does not wait, so it asserts about the present rather than about a timeout elapsing.
        /// </summary>
        private static bool IsProcessRunning(int pid)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>
        /// Builds a project that reports, for the process that executes <see cref="ProcessIdTask"/>,
        /// its PID and whether it runs with Server GC. When <paramref name="useTaskHostFactory"/> is
        /// true the task is forced out-of-proc into a TaskHost, so its PID is the TaskHost's rather
        /// than the build node's.
        /// </summary>
        private static string GetServerGCProbeProjectContents(bool useTaskHostFactory)
        {
            string taskFactoryAttribute = useTaskHostFactory ? @" TaskFactory=""TaskHostFactory""" : string.Empty;
            return $@"
<Project>
<UsingTask TaskName=""ProcessIdTask"" AssemblyFile=""{Assembly.GetExecutingAssembly().Location}""{taskFactoryAttribute} />
    <Target Name='Probe'>
        <ProcessIdTask>
            <Output PropertyName=""PID"" TaskParameter=""Pid"" />
            <Output PropertyName=""SERVERGC"" TaskParameter=""IsServerGC"" />
        </ProcessIdTask>
        <Message Text=""[Work around GitHub issue #9667 with --interactive]TaskRanInPID=$(PID)"" Importance=""High"" />
        <Message Text=""TaskNodeServerGC=$(SERVERGC)"" Importance=""High"" />
    </Target>
</Project>";
        }

        /// <summary>
        /// Isolates a server-related test: a unique handshake salt guarantees a freshly launched server
        /// (so no leftover server from another test or local run is reused), and a clean GC environment
        /// ensures the server's Server GC comes from the launch injection rather than an ambient
        /// CI/user setting leaking into child nodes.
        /// </summary>
        private void PrepareIsolatedServerEnv(bool useServer = true)
        {
            // Child node launches (TaskHost, worker) need DOTNET_HOST_PATH to locate the runtime.
            RunnerUtilities.ApplyDotnetHostPathEnvironmentVariable(_env);
            _env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
            _env.SetEnvironmentVariable("DOTNET_gcServer", null);
            _env.SetEnvironmentVariable("COMPlus_gcServer", null);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", useServer ? "1" : null);
        }

        /// <summary>
        /// The MSBuild server (build orchestrator) process must be launched with Server GC when the
        /// build is multithreaded (/mt) - that is when the server itself does the project work.
        /// </summary>
        [Fact]
        public void MultiThreadedServerProcessUsesServerGC()
        {
            if (Environment.ProcessorCount < 2)
            {
                Assert.Skip("Server GC can report as Workstation GC on single-processor machines.");
            }

            PrepareIsolatedServerEnv();
            TransientTestFile project = _env.CreateFile("serverGcProbe.proj", GetServerGCProbeProjectContents(useTaskHostFactory: false));
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} -mt", out bool success, false, _output);

            success.ShouldBeTrue();
            int clientPid = ParseNumber(output, "Process ID is ");
            int serverPid = ParseNumber(output, "TaskRanInPID=");
            _env.WithTransientProcess(serverPid);
            serverPid.ShouldNotBe(clientPid, "The build should run in the server node, not the entry process.");
            output.ShouldContain("TaskNodeServerGC=True", customMessage: "A multithreaded MSBuild server process should run with Server GC.");
        }

        /// <summary>
        /// Without /mt the server only orchestrates (project work happens in separate worker nodes),
        /// so the server process must keep the default Workstation GC.
        /// </summary>
        [Fact]
        public void NonMultiThreadedServerProcessDoesNotUseServerGC()
        {
            PrepareIsolatedServerEnv();
            TransientTestFile project = _env.CreateFile("serverGcProbeNoMt.proj", GetServerGCProbeProjectContents(useTaskHostFactory: false));
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project.Path, out bool success, false, _output);

            success.ShouldBeTrue();
            int clientPid = ParseNumber(output, "Process ID is ");
            int serverPid = ParseNumber(output, "TaskRanInPID=");
            _env.WithTransientProcess(serverPid);
            serverPid.ShouldNotBe(clientPid, "The build should run in the server node, not the entry process.");
            output.ShouldContain("TaskNodeServerGC=False", customMessage: "A non-multithreaded MSBuild server process should keep the default Workstation GC.");
        }

        /// <summary>
        /// A TaskHost process must keep the default Workstation GC, even though a multithreaded server
        /// uses Server GC. Runs two /mt builds against the same (uniquely salted) server: one in-proc to
        /// capture the Server-GC server PID, then one that forces the task into a TaskHost.
        /// </summary>
        [Fact]
        public void TaskHostProcessDoesNotUseServerGC()
        {
            if (Environment.ProcessorCount < 2)
            {
                Assert.Skip("Server GC can report as Workstation GC on single-processor machines.");
            }

            PrepareIsolatedServerEnv();

            // First /mt build runs the task in-proc in the server node so we can capture the Server-GC server PID.
            TransientTestFile serverProbe = _env.CreateFile("serverProbe.proj", GetServerGCProbeProjectContents(useTaskHostFactory: false));
            string serverOutput = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{serverProbe.Path} -mt", out bool serverSuccess, false, _output);
            serverSuccess.ShouldBeTrue();
            int serverPid = ParseNumber(serverOutput, "TaskRanInPID=");
            _env.WithTransientProcess(serverPid);
            serverOutput.ShouldContain("TaskNodeServerGC=True", customMessage: "A multithreaded MSBuild server process should run with Server GC.");

            // Second /mt build (same server, reused via the shared handshake salt) forces the task out-of-proc.
            TransientTestFile taskHostProbe = _env.CreateFile("taskHostProbe.proj", GetServerGCProbeProjectContents(useTaskHostFactory: true));
            string taskHostOutput = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{taskHostProbe.Path} -mt", out bool taskHostSuccess, false, _output);
            taskHostSuccess.ShouldBeTrue();
            int clientPid = ParseNumber(taskHostOutput, "Process ID is ");
            int taskHostPid = ParseNumber(taskHostOutput, "TaskRanInPID=");
            _env.WithTransientProcess(taskHostPid);

            taskHostPid.ShouldNotBe(clientPid, "The task should run out-of-proc in a TaskHost, not the entry process.");
            taskHostPid.ShouldNotBe(serverPid, "The task should run in a TaskHost, not in the server node.");
            taskHostOutput.ShouldContain("TaskNodeServerGC=False", customMessage: "A TaskHost process must use Workstation GC even when the server uses Server GC.");
        }

        /// <summary>
        /// An out-of-proc worker node must keep the default Workstation GC.
        /// </summary>
        [Fact]
        public void WorkerNodeDoesNotUseServerGC()
        {
            PrepareIsolatedServerEnv(useServer: false);
            _env.SetEnvironmentVariable("MSBUILDNOINPROCNODE", "1");
            TransientTestFile project = _env.CreateFile("workerGcProbe.proj", GetServerGCProbeProjectContents(useTaskHostFactory: false));
            string output = RunnerUtilities.ExecMSBuild(BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, $"{project.Path} /m:1", out bool success, false, _output);

            success.ShouldBeTrue();
            int clientPid = ParseNumber(output, "Process ID is ");
            int workerPid = ParseNumber(output, "TaskRanInPID=");
            _env.WithTransientProcess(workerPid);
            workerPid.ShouldNotBe(clientPid, "The build should run in an out-of-proc worker node, not the entry process.");
            output.ShouldContain("TaskNodeServerGC=False", customMessage: "A worker node must use the default Workstation GC.");
        }
#endif

        private int ParseNumber(string searchString, string toFind)
        {
            Regex regex = new(@$"{toFind}(\d+)");
            Match match = regex.Match(searchString);
            return int.Parse(match.Groups[1].Value);
        }

        /// <summary>
        /// Resolves an MSBuild Server status message from the MSBuild executable's own resources so the
        /// assertions stay locale-independent (the child build process and this resource lookup share the
        /// same culture and resource set).
        /// </summary>
        private static string GetServerStatusMessage(string resourceName, params object[] args)
        {
            ResourceManager resourceManager = new("MSBuild.Strings", typeof(MSBuildApp).Assembly);
            string format = resourceManager.GetString(resourceName, CultureInfo.CurrentUICulture)
                ?? throw new InvalidOperationException($"Resource '{resourceName}' was not found in the MSBuild executable resources.");
            return args.Length == 0 ? format : string.Format(CultureInfo.CurrentCulture, format, args);
        }
    }
}
