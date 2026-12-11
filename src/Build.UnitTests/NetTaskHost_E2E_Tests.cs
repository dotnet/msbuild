// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.BackEnd;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests
{
    public class NetTaskHost_E2E_Tests
    {
        private static string AssemblyLocation { get; } = Path.Combine(Path.GetDirectoryName(typeof(NetTaskHost_E2E_Tests).Assembly.Location) ?? AppContext.BaseDirectory);

        private static string TestAssetsRootPath { get; } = Path.Combine(AssemblyLocation, "TestAssets");

        private readonly ITestOutputHelper _output;

        public NetTaskHost_E2E_Tests(ITestOutputHelper output)
        {
            _output = output;
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHostTest_AppHostFromResolvedSdk()
        {
            // This test verifies that without an explicit DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR override,
            // MSBuild resolves the .NET SDK from the standard location (DOTNET_ROOT) and uses the SDK's
            // MSBuild.exe app host to spawn the .NET TaskHost. Starting with .NET SDK 10.0.300, the SDK
            // ships an app host (MSBuild.exe) alongside MSBuild.dll, so the app host path is preferred
            // over the legacy `dotnet.exe MSBuild.dll` fallback.
            using TestEnvironment env = TestEnvironment.Create(_output);
            var dotnetPath = env.GetEnvironmentVariable("DOTNET_ROOT");

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTask", "TestNetTask.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();

            // The TaskHost should be the app host (MSBuild.exe), not `dotnet.exe MSBuild.dll`.
            testTaskOutput.ShouldContain("The task is executed in process: MSBuild", customMessage: testTaskOutput);

            // The resolved app host path lives under DOTNET_ROOT (e.g. {DOTNET_ROOT}\sdk\<version>\MSBuild.exe).
            testTaskOutput.ShouldContain($"Process path: {dotnetPath}", customMessage: testTaskOutput);

            var customTaskAssemblyLocation = Path.GetFullPath(Path.Combine(AssemblyLocation, "..", RunnerUtilities.LatestDotNetCoreForMSBuild, "ExampleTask.dll"));
            var resource = ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
               "TaskAssemblyLocationMismatch",

               // Microsoft.Build.dll represents TaskHostTask wrapper for the custom task here.
               Path.Combine(RunnerUtilities.BootstrapRootPath, "net472", "MSBuild", "Current", "Bin", "Microsoft.Build.dll"),
               customTaskAssemblyLocation);
            testTaskOutput.ShouldNotContain(resource);
        }

        [WindowsFullFrameworkOnlyFact] // Verifies that when MSBuild.exe app host is available in the SDK, it is used instead of dotnet.exe + MSBuild.dll.
        public void NetTaskHostTest_AppHostUsedWhenAvailable()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);

            // Set the .NET SDK's SDK resolver override to point to our bootstrap, which is guaranteed to have the apphost.
            var coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTask", "TestNetTask.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask, outputHelper: _output);

            successTestTask.ShouldBeTrue();

            // When app host is used, the process name should be "MSBuild" not "dotnet"
            testTaskOutput.ShouldContain("The task is executed in process: MSBuild");

            // The process path should point to MSBuild.exe, not dotnet.exe
            testTaskOutput.ShouldContain(Constants.MSBuildExecutableName, customMessage: "Expected MSBuild.exe app host to be used");
            testTaskOutput.ShouldNotContain("Process path: " + Path.Combine(env.GetEnvironmentVariable("DOTNET_ROOT") ?? "", "dotnet.exe"));
        }

        /// <summary>
        /// Regression test for the inbox TarDirectory/TarFiles/Untar registrations in Microsoft.Common.tasks.
        ///
        /// Those tasks depend on System.Formats.Tar, so they only exist in the .NETCoreApp tasks assembly. On
        /// .NET Framework MSBuild they are therefore registered against the SDK's .NETCoreApp tasks assembly via
        /// AssemblyFile="$(NetCoreSdkRoot)Microsoft.Build.Tasks.Core.dll" and dispatched into the .NET TaskHost
        /// with Runtime="NET".
        ///
        /// UsingTask registration is lazy -- TaskRegistry only stores the AssemblyLoadInfo and never validates it --
        /// so a malformed row (for example a file path placed in AssemblyName, which requires an assembly identity)
        /// stays invisible until the task is actually instantiated. Nothing else in the repo instantiates these
        /// tasks through their inbox registration, so this test is what closes that gap: it builds a project that
        /// simply calls the tasks, with the SDK resolver pointed at the freshly built bootstrap SDK layout so
        /// $(NetCoreSdkRoot) resolves to the tasks assembly produced by this build.
        /// </summary>
        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_InboxTarTasks_ResolveFromSdkAndRoundTrip()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);

            // Point the .NET SDK resolver at the freshly built bootstrap SDK layout so that $(NetCoreSdkRoot)
            // (defined as $(MSBuildThisFileDirectory) in Microsoft.NETCoreSdk.BundledVersions.props) resolves to
            // the tasks assembly built by this repo rather than to an ambient, previously shipped SDK.
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "InboxTarTasks", "InboxTarTasks.csproj");
            string workDir = env.CreateFolder().Path;

            // The bootstrap SDK contains the new task even when its layout is based on an older feature band.
            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{testProjectPath}\" -t:TarRoundTrip -restore -v:n -p:NETCoreSdkVersion=11.0.200 -p:WorkDir=\"{workDir}\" -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success,
                outputHelper: _output,
                timeoutMilliseconds: 120_000);

            success.ShouldBeTrue(customMessage: output);

            // A registration that cannot be resolved surfaces as MSB4062 (task could not be loaded from the assembly).
            output.ShouldNotContain("MSB4062", customMessage: output);

            // The tasks must have come from the SDK layout under test, proving the $(NetCoreSdkRoot) row was used.
            output.ShouldContain(Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion), customMessage: output);

            // Both tasks actually ran and produced a correct archive round trip.
            output.ShouldContain("TAR_ROUND_TRIP_OK", customMessage: output);
            File.Exists(Path.Combine(workDir, "extracted", "hello.txt")).ShouldBeTrue();
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_OlderSdkDoesNotShadowPackageTarFiles()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = env.CreateFile("test.proj", """
                <Project>
                  <PropertyGroup>
                    <NETCoreSdkVersion>11.0.100</NETCoreSdkVersion>
                    <NetCoreSdkRoot>$(MSBuildToolsPath)\</NetCoreSdkRoot>
                  </PropertyGroup>
                  <Import Project="$(MSBuildToolsPath)\Microsoft.Common.CurrentVersion.targets" />
                  <UsingTask TaskName="Package.TarFiles" TaskFactory="RoslynCodeTaskFactory" AssemblyFile="$(MSBuildToolsPath)\Microsoft.Build.Tasks.Core.dll">
                    <Task>
                      <Code Type="Class" Language="cs"><![CDATA[
                        namespace Package
                        {
                          public class TarFiles : Microsoft.Build.Utilities.Task
                          {
                            public override bool Execute()
                            {
                              Log.LogMessage(Microsoft.Build.Framework.MessageImportance.High, "PACKAGE_TARFILES_OK");
                              return true;
                            }
                          }
                        }
                      ]]></Code>
                    </Task>
                  </UsingTask>
                  <Target Name="Run"><TarFiles /></Target>
                </Project>
                """).Path;

            string output = RunnerUtilities.ExecBootstrapedMSBuild($"\"{project}\" -t:Run", out bool success, outputHelper: _output, timeoutMilliseconds: 120_000);
            success.ShouldBeTrue(customMessage: output);
            output.ShouldContain("PACKAGE_TARFILES_OK", customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_BindsParametersUnavailableInWorkerRuntime()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string project = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTask", "TestParameterBinding.proj");
            string projectDirectory = Path.GetDirectoryName(project)!;
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project}\" -t:TestParameterBinding -v:n -nodeReuse:false -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild} -p:NetCoreSdkRoot=\"{sdkDirectory}\"",
                out bool success,
                outputHelper: _output);

            success.ShouldBeTrue(customMessage: output);
            output.ShouldContain(
                $"PARAMETER_BINDING_OK Flag=True Text=hello;world Item=basic.item:input Mode=Deep Modes=Shallow,Deep File={Path.Combine(projectDirectory, "folder;name", "file.txt")} Files={Path.Combine(projectDirectory, "first.txt")},{Path.Combine(projectDirectory, "second;part.txt")} Directory={Path.Combine(projectDirectory, "directory with space")}",
                customMessage: output);
            output.ShouldContain(
                $"PARAMETER_OUTPUTS_OK Date=09/04/2026 Dates=09/04/2026|09/05/2026 File={Path.Combine(projectDirectory, "folder;name", "file.txt")} Files={Path.Combine(projectDirectory, "first.txt")}|{Path.Combine(projectDirectory, "second;part.txt")} Directory={Path.Combine(projectDirectory, "directory with space")} Typed=typed.item:scalar TypedItems=first.item:first|second.item:second Null=",
                customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_PreparesAssemblyNameRegistrationInSelectedHost()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            TransientTestFile source = env.CreateFile("assembly-name-source.txt", "assembly-name task preparation");
            string destinationDirectory = env.CreateFolder().Path;
            string destination = Path.Combine(destinationDirectory, "assembly-name-copy.txt");
            TransientTestFile project = env.CreateFile("assembly-name-task.proj", $"""
                <Project>
                  <UsingTask TaskName="Copy"
                             AssemblyName="Microsoft.Build.Tasks.Core"
                             TaskFactory="TaskHostFactory"
                             Runtime="NET" />
                  <Target Name="Build">
                    <Copy SourceFiles="{source.Path}" DestinationFiles="{destination}" />
                  </Target>
                </Project>
                """);
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project.Path}\" -t:Build -v:n -nodeReuse:false -p:NetCoreSdkRoot=\"{sdkDirectory}\" -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success,
                outputHelper: _output);

            success.ShouldBeTrue(customMessage: output);
            File.ReadAllText(destination).ShouldBe("assembly-name task preparation");
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_PreparesAliasedAssemblyFileRegistrationInSelectedHost()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string taskAssembly = Path.GetFullPath(Path.Combine(
                AssemblyLocation,
                "..",
                RunnerUtilities.LatestDotNetCoreForMSBuild,
                "ExampleTask.dll"));
            string project = env.CreateFile("aliased-task.proj", $"""
                <Project>
                  <PropertyGroup>
                    <DOTNET_HOST_PATH>{Path.Combine(coreDirectory, "dotnet.exe")}</DOTNET_HOST_PATH>
                    <NetCoreSdkRoot>{sdkDirectory}</NetCoreSdkRoot>
                  </PropertyGroup>
                  <UsingTask TaskName="ExampleTask" AssemblyFile="{taskAssembly}" Runtime="NET" />
                  <Target Name="Run"><ExampleTask /></Target>
                </Project>
                """).Path;

            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project}\" -t:Run -v:n -nodeReuse:false -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success,
                outputHelper: _output);

            success.ShouldBeTrue(customMessage: output);
            output.ShouldContain("PARAMETER_BINDING_OK", customMessage: output);
            output.ShouldContain(Path.Combine(sdkDirectory, Constants.MSBuildExecutableName), customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_PreparationFailureIncludesRuntimeContext()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string taskAssembly = Path.GetFullPath(Path.Combine(
                AssemblyLocation,
                "..",
                RunnerUtilities.LatestDotNetCoreForMSBuild,
                "ExampleTask.dll"));
            string project = env.CreateFile("task-preparation-failure.proj", $"""
                <Project>
                  <PropertyGroup>
                    <DOTNET_HOST_PATH>{Path.Combine(coreDirectory, "dotnet.exe")}</DOTNET_HOST_PATH>
                    <NetCoreSdkRoot>{sdkDirectory}</NetCoreSdkRoot>
                  </PropertyGroup>
                  <UsingTask TaskName="MissingTask" AssemblyFile="{taskAssembly}" Runtime="NET" />
                  <Target Name="Run"><MissingTask /></Target>
                </Project>
                """).Path;

            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project}\" -t:Run -v:n -nodeReuse:false -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success,
                outputHelper: _output);

            success.ShouldBeFalse(customMessage: output);
            output.ShouldContain("MSB4061", customMessage: output);
            output.ShouldContain(taskAssembly, customMessage: output);
            output.ShouldContain($"\"{XMakeAttributes.MSBuildRuntimeValues.net}\"", customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_InvocationRuntimeAndArchitectureUseHostOwnedTaskBinding()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string taskAssembly = Path.GetFullPath(Path.Combine(
                AssemblyLocation,
                "..",
                RunnerUtilities.LatestDotNetCoreForMSBuild,
                "ExampleTask.dll"));
            string project = env.CreateFile("invocation-selected-task-host.proj", $"""
                <Project>
                  <PropertyGroup>
                    <DOTNET_HOST_PATH>{Path.Combine(coreDirectory, "dotnet.exe")}</DOTNET_HOST_PATH>
                    <NetCoreSdkRoot>{sdkDirectory}</NetCoreSdkRoot>
                  </PropertyGroup>
                  <UsingTask TaskName="NetTask.ExampleTask" AssemblyFile="{taskAssembly}" />
                  <Target Name="Run">
                    <NetTask.ExampleTask MSBuildRuntime="NET" MSBuildArchitecture="x64" />
                  </Target>
                </Project>
                """).Path;

            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project}\" -t:Run -v:n -nodeReuse:false -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success,
                outputHelper: _output);

            success.ShouldBeTrue(customMessage: output);
            output.ShouldContain("PARAMETER_BINDING_OK", customMessage: output);
            output.ShouldContain(Path.Combine(sdkDirectory, Constants.MSBuildExecutableName), customMessage: output);
            output.ShouldNotContain(
                ResourceUtilities.FormatResourceStringStripCodeAndKeyword("AssemblyLoad_Warning", "ExampleTask"),
                customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_InferredRuntimeUsesHostOwnedTaskBinding()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string taskAssembly = Path.GetFullPath(Path.Combine(
                AssemblyLocation,
                "..",
                RunnerUtilities.LatestDotNetCoreForMSBuild,
                "ExampleTask.dll"));
            string project = env.CreateFile("metadata-selected-task-host.proj", $"""
                <Project>
                  <PropertyGroup>
                    <DOTNET_HOST_PATH>{Path.Combine(coreDirectory, "dotnet.exe")}</DOTNET_HOST_PATH>
                    <NetCoreSdkRoot>{sdkDirectory}</NetCoreSdkRoot>
                  </PropertyGroup>
                  <UsingTask TaskName="NetTask.ExampleTask" AssemblyFile="{taskAssembly}" />
                  <Target Name="Run">
                    <NetTask.ExampleTask MSBuildArchitecture="x64" />
                  </Target>
                </Project>
                """).Path;

            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project}\" -t:Run -v:n -nodeReuse:false -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success,
                outputHelper: _output);

            success.ShouldBeTrue(customMessage: output);
            output.ShouldContain("PARAMETER_BINDING_OK", customMessage: output);
            output.ShouldContain(Path.Combine(sdkDirectory, Constants.MSBuildExecutableName), customMessage: output);
            output.ShouldNotContain(
                ResourceUtilities.FormatResourceStringStripCodeAndKeyword("AssemblyLoad_Warning", "ExampleTask"),
                customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_PreparesAgainAfterHostExit()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");
            env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);
            env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string netTestDirectory = Path.Combine(AssemblyLocation, "..", RunnerUtilities.LatestDotNetCoreForMSBuild);
            string taskAssembly = Path.GetFullPath(Path.Combine(netTestDirectory, "ExampleTask.dll"));
            string exitTaskAssembly = Path.GetFullPath(Path.Combine(netTestDirectory, $"{typeof(ExitTaskHostTask).Assembly.GetName().Name}.dll"));
            TransientTestFile exitPid = env.CreateFile("exiting-host.pid", "");
            TransientTestFile project = env.CreateFile("replace-prepared-task-host.proj", $"""
                <Project>
                  <PropertyGroup>
                    <DOTNET_HOST_PATH>{Path.Combine(coreDirectory, "dotnet.exe")}</DOTNET_HOST_PATH>
                    <NetCoreSdkRoot>{sdkDirectory}</NetCoreSdkRoot>
                  </PropertyGroup>
                  <UsingTask TaskName="NetTask.ExampleTask" AssemblyFile="{taskAssembly}" Runtime="NET" />
                  <UsingTask TaskName="{nameof(ExitTaskHostTask)}" AssemblyFile="{exitTaskAssembly}" Runtime="NET" />
                  <Target Name="Run">
                    <NetTask.ExampleTask Text="BeforeExit" />
                    <ExitTaskHostTask ReportFile="{exitPid.Path}" ContinueOnError="ErrorAndContinue" />
                    <NetTask.ExampleTask Text="AfterExit" />
                  </Target>
                </Project>
                """);

            string log = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project.Path}\" -t:Run -v:n -m:1 -mt:false -nr:true -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                out bool success, outputHelper: _output, timeoutMilliseconds: 60_000);

            MatchCollection hosts = Regex.Matches(log, @"The task is executed in process: .+ with id ([0-9]+)");
            foreach (Match host in hosts)
            {
                if (int.TryParse(host.Groups[1].Value, out int pid))
                {
                    env.WithTransientProcess(pid);
                }
            }

            success.ShouldBeFalse("the deliberate TaskHost exit fails the build");
            log.ShouldContain("MSB4217");
            log.ShouldContain("PARAMETER_BINDING_OK Flag=False Text=BeforeExit");
            log.ShouldContain("PARAMETER_BINDING_OK Flag=False Text=AfterExit");
            hosts.Count.ShouldBe(2, log);
            File.ReadAllText(exitPid.Path).ShouldBe(hosts[0].Groups[1].Value, log);
            hosts[0].Groups[1].Value.ShouldNotBe(hosts[1].Groups[1].Value, log);
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_BindsTaskItemFileInfoParameter()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            // Load the Core test assembly, not the Framework assembly running this test.
            string taskAssembly = Path.GetFullPath(Path.Combine(
                AssemblyLocation,
                "..",
                RunnerUtilities.LatestDotNetCoreForMSBuild,
                Path.ChangeExtension(Path.GetFileName(typeof(TaskBuilderTestTask).Assembly.Location), ".dll")));
            File.Exists(taskAssembly).ShouldBeTrue(customMessage: taskAssembly);

            string relativePath = Path.Combine("folder;name", "file with space.txt");
            string projectContents = $"""
                <Project>
                  <UsingTask TaskName="{nameof(TaskBuilderTestTask)}" AssemblyFile="{taskAssembly}" TaskFactory="TaskHostFactory" Runtime="NET" />
                  <Target Name="TestTypedItemBinding">
                    <ItemGroup>
                      <Input Include="{EscapingUtilities.Escape(relativePath)}">
                        <Kind>input</Kind>
                      </Input>
                    </ItemGroup>
                    <TaskBuilderTestTask ExecuteReturnParam="true" TaskItemFileInfoParam="@(Input)">
                      <Output TaskParameter="TaskItemFileInfoOutput" ItemName="Result" />
                    </TaskBuilderTestTask>
                    <Message Text="TYPED_ITEM_OUTPUT_OK @(Result->'%(Identity)|%(FullPath)|%(Kind)')" Importance="High" />
                  </Target>
                </Project>
                """;
            TransientTestProjectWithFiles project = env.CreateTestProjectWithFiles(projectContents);
            string sdkDirectory = Path.Combine(coreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);
            string output = RunnerUtilities.ExecBootstrapedMSBuild(
                $"\"{project.ProjectFile}\" -t:TestTypedItemBinding -v:n -nodeReuse:false -p:NetCoreSdkRoot=\"{sdkDirectory}\"",
                out bool success,
                outputHelper: _output);

            success.ShouldBeTrue(customMessage: output);
            output.ShouldContain(
                $"TYPED_ITEM_OUTPUT_OK {relativePath}|{Path.Combine(project.TestRoot, relativePath)}|input",
                customMessage: output);
        }

        [WindowsFullFrameworkOnlyFact] // Verifies that when using the app host, DOTNET_ROOT is properly set for child processes to find the runtime.
        public void NetTaskHostTest_AppHostSetsDotnetRoot()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);

            // Clear DOTNET_ROOT to ensure app host sets it
            env.SetEnvironmentVariable("DOTNET_ROOT", null);
            env.SetEnvironmentVariable("DOTNET_ROOT_X64", null);
            env.SetEnvironmentVariable("DOTNET_ROOT_X86", null);
            env.SetEnvironmentVariable("DOTNET_ROOT_ARM64", null);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTask", "TestNetTask.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask);

            _output.WriteLine(testTaskOutput);

            // The build should succeed - this proves DOTNET_ROOT was properly set for the task host
            // to find the runtime, even though we cleared it from the parent environment
            successTestTask.ShouldBeTrue(customMessage: "Build should succeed with app host setting DOTNET_ROOT");
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_CorrectPathsEscapingTest()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            var dotnetPath = env.GetEnvironmentVariable("DOTNET_ROOT");
            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTask", "TestNetTask.csproj");
            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();
            testTaskOutput.ShouldContain($"Process path: {dotnetPath}", customMessage: testTaskOutput);

            // Explicitly validate escaping for paths with spaces
            var msBuildDllPathMatch = System.Text.RegularExpressions.Regex.Match(
                testTaskOutput,
                @"Arg\[0\]:\s*(.+)",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

            msBuildDllPathMatch.Success.ShouldBeTrue();
            string msBuildDllPath = msBuildDllPathMatch.Groups[1].Value.Trim();

            if (msBuildDllPath.Contains(" "))
            {
                // Extract all space-delimited parts of the path and verify none are in subsequent args
                var pathParts = msBuildDllPath.Split([' '], StringSplitOptions.RemoveEmptyEntries);
                if (pathParts.Length > 1)
                {
                    // Check that later path segments don't appear as separate command line arguments
                    var arg1Match = System.Text.RegularExpressions.Regex.Match(
                        testTaskOutput,
                        @"Arg\[1\]:\s*(.+)",
                        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

                    if (arg1Match.Success)
                    {
                        string arg1Value = arg1Match.Groups[1].Value.Trim();
                        // Arg[1] should be a flag (starts with /), not a path fragment
                        arg1Value.ShouldMatch(@"^[/-]", "Arg[1] should be a flag, not a continuation of the path");
                    }
                }
            }

            // Validate if path is in quotes in command line
            var cmdLineMatch = System.Text.RegularExpressions.Regex.Match(
                testTaskOutput,
                @"Command line:\s*(.+)",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

            if (cmdLineMatch.Success)
            {
                string cmdLine = cmdLineMatch.Groups[1].Value.Trim();
                string quotedArg0 = $"\"{msBuildDllPath}\"";
                cmdLine.ShouldContain(quotedArg0);
            }
        }

        [WindowsFullFrameworkOnlyFact]
        public void MSBuildTaskInNetHostTest()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestMSBuildTaskInNet", "TestMSBuildTaskInNet.csproj");
            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();
            testTaskOutput.ShouldContain($"Hello TEST");
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_CallbackIsRunningMultipleNodesTest()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDENABLETASKHOSTCALLBACKS", "1");

            // Point dotnet resolution to the bootstrap layout so the .NET Core TaskHost
            // uses the locally-built MSBuild.exe (with callback support) instead of the system SDK.
            var coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTaskCallback", "TestNetTaskCallback.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild} -t:TestTask", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();
            testTaskOutput.ShouldContain("CallbackResult: IsRunningMultipleNodes = False");
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_CallbackRequestCoresTest()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDENABLETASKHOSTCALLBACKS", "1");

           // Set the .NET SDK's SDK resolver override to point to our bootstrap, which is guaranteed to have the apphost.
            var coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTaskResourceCallback", "TestNetTaskResourceCallback.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild} -t:TestTask", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();
            testTaskOutput.ShouldContain("CallbackResult: RequestCores(2) =");
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_CallbackBuildProjectFileTest()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDENABLETASKHOSTCALLBACKS", "1");

            var coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTaskBuildCallback", "TestNetTaskBuildCallback.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild} -t:TestTask", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();
            testTaskOutput.ShouldContain("CallbackResult: BuildProjectFile = True");
            testTaskOutput.ShouldContain("ChildProject: GetOutputs target executed");
        }

        [WindowsFullFrameworkOnlyFact] // This test verifies app host behavior with implicit host parameters.
        public void NetTaskWithImplicitHostParamsTest_AppHostWithImplicitParams()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            var dotnetPath = env.GetEnvironmentVariable("DOTNET_ROOT");

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTaskWithImplicitParams", "TestNetTaskWithImplicitParams.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask);

            if (!successTestTask)
            {
                _output.WriteLine(testTaskOutput);
            }

            successTestTask.ShouldBeTrue();

            // Output from the task where only Runtime was specified.
            // The TaskHost should be the app host (MSBuild.exe) resolved from the standard SDK location
            // under DOTNET_ROOT (e.g. {DOTNET_ROOT}\sdk\<version>\MSBuild.exe). Starting with .NET SDK
            // 10.0.300 the SDK ships an app host, so it is preferred over `dotnet.exe MSBuild.dll`.
            testTaskOutput.ShouldContain("The task is executed in process: MSBuild", customMessage: testTaskOutput);
            testTaskOutput.ShouldContain($"Process path: {dotnetPath}", customMessage: testTaskOutput);
            testTaskOutput.ShouldContain("/nodereuse:True");

            // Output from the task where only TaskHost was specified
            testTaskOutput.ShouldContain($"Hello TEST FROM MESSAGE");

            // Output from the task where neither TaskHost nor Runtime were specified
            testTaskOutput.ShouldContain("Found item: Banana");
        }

        [WindowsFullFrameworkOnlyFact] // This test verifies app host behavior with implicit host parameters.
        public void NetTaskWithImplicitHostParamsTest_AppHost()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            var coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("PATH", $"{coreDirectory}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}");
            env.SetEnvironmentVariable("DOTNET_ROOT", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTaskWithImplicitParams", "TestNetTaskWithImplicitParams.csproj");
            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}", out bool successTestTask, outputHelper: _output);

            _output.WriteLine(testTaskOutput);

            successTestTask.ShouldBeTrue();

            testTaskOutput.ShouldContain("The task is executed in process: MSBuild");
            testTaskOutput.ShouldContain("/nodereuse:True");
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHost_TaskHostProcessReuse_SameProcessForNestedBuild()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDENABLETASKHOSTCALLBACKS", "1");

            var coreDirectory = Path.Combine(RunnerUtilities.BootstrapRootPath, "core");
            env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", coreDirectory);

            string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTaskHostReuse", "TestNetTaskHostReuse.csproj");

            string testTaskOutput = RunnerUtilities.ExecBootstrapedMSBuild($"{testProjectPath} -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild} -t:TestTaskHostReuse", out bool successTestTask);

            _output.WriteLine(testTaskOutput);

            successTestTask.ShouldBeTrue();

            // Both the parent task and child task should report TASKHOST_PID
            // Extract PIDs from output and verify they match (same process reused)
            var parentPidMatch = System.Text.RegularExpressions.Regex.Match(testTaskOutput, @"PARENT_TASKHOST_PID=(\d+)");
            var childPidMatch = System.Text.RegularExpressions.Regex.Match(testTaskOutput, @"CHILD_TASKHOST_PID=(\d+)");

            parentPidMatch.Success.ShouldBeTrue("Should find PARENT_TASKHOST_PID in output");
            childPidMatch.Success.ShouldBeTrue("Should find CHILD_TASKHOST_PID in output");

            string parentPid = parentPidMatch.Groups[1].Value;
            string childPid = childPidMatch.Groups[1].Value;

            parentPid.ShouldBe(childPid, $"Parent PID ({parentPid}) and child PID ({childPid}) should match -- same TaskHost process should be reused for nested build");
        }

#if NET
        /// <summary>
        /// Regression test: proves that launching the MSBuild task host through a symlinked
        /// SDK path causes MSB4216 due to handshake mismatch.
        ///
        /// On macOS, /tmp is a symlink to /private/tmp. When the SDK is under /tmp, the
        /// MSBuild property $(NetCoreSdkRoot) = $(MSBuildThisFileDirectory) preserves the
        /// unresolved /tmp form. But the child task host's AppContext.BaseDirectory resolves
        /// to /private/tmp. The parent and child compute different handshake hashes -> different
        /// pipe names -> MSB4216.
        ///
        /// This test recreates the scenario by symlinking the bootstrap SDK directory and
        /// running MSBuild through the symlink.
        /// </summary>
        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14393")]
        [UnixOnlyFact]
        public void NetTaskHost_SymlinkedSdkPath_ShouldNotCauseMSB4216()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);

            // Create a symlink pointing to the bootstrap SDK binary location.
            // This simulates the macOS /tmp -> /private/tmp scenario.
            string realSdkPath = RunnerUtilities.BootstrapMsBuildBinaryLocation;
            string symlinkPath = Path.Combine(Path.GetTempPath(), $"msbuild_symlink_test_{Guid.NewGuid():N}");

            try
            {
                Directory.CreateSymbolicLink(symlinkPath, realSdkPath);

                // Launch the MSBuild apphost through the symlink path.
                // This causes $(MSBuildThisFileDirectory) to use the symlink form,
                // while the child's AppContext.BaseDirectory resolves to the real path.
                string apphostPath = Path.Combine(symlinkPath, "sdk", RunnerUtilities.BootstrapSdkVersion, Constants.MSBuildExecutableName);

                if (!File.Exists(apphostPath))
                {
                    // If the apphost isn't present, we can't test the symlink scenario.
                    // Fail explicitly so this doesn't silently pass in broken environments.
                    Assert.Fail($"MSBuild apphost not found at: {apphostPath}. " +
                        "The bootstrap layout must include the MSBuild apphost for this test.");
                }

                string testProjectPath = Path.Combine(TestAssetsRootPath, "ExampleNetTask", "TestNetTask", "TestNetTask.csproj");

                // Launching the bootstrap apphost directly bypasses ExecBootstrapedMSBuild, so seed the environment
                // from the shared helper to pick up the bootstrap DOTNET_ROOT/HOST_PATH/INSTALL_DIR pinning (and the
                // central SDK-path clearing done in MSBuildTestPipelineStartup). This test additionally points the
                // child's dotnet host at the *real* (non-symlinked) SDK path to exercise the symlink handshake.
                Dictionary<string, string> symlinkEnvironment = RunnerUtilities.GetBootstrapMSBuildEnvironmentVariables();
                symlinkEnvironment[Constants.DotnetHostPathEnvVarName] = Path.Combine(realSdkPath, "dotnet");

                string testTaskOutput = RunnerUtilities.RunProcessAndGetOutput(
                    apphostPath,
                    $"\"{testProjectPath}\" -restore -v:n -p:LatestDotNetCoreForMSBuild={RunnerUtilities.LatestDotNetCoreForMSBuild}",
                    out bool successTestTask,
                    shellExecute: false,
                    outputHelper: _output,
                    environmentVariables: symlinkEnvironment);

                _output.WriteLine(testTaskOutput);

                // Without the fix, this fails with MSB4216 because the parent's handshake
                // uses the symlink path from $(NetCoreSdkRoot) while the child resolves
                // to the real path via AppContext.BaseDirectory.
                testTaskOutput.ShouldNotContain("MSB4216");

                successTestTask.ShouldBeTrue(
                    "TaskHostFactory task should execute successfully when MSBuild runs from a symlinked SDK path.");
            }
            finally
            {
                if (Directory.Exists(symlinkPath))
                {
                    Directory.Delete(symlinkPath);
                }
            }
        }
#endif
    }
}
