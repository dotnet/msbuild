// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

#nullable enable

namespace Microsoft.Build.UnitTests.BackEnd
{
    /// <summary>
    /// Tests for the lifetime of <see cref="NodeProviderOutOfProcTaskHost"/>.
    /// </summary>
    /// <remarks>
    /// A task host launched with node reuse stays connected to the process that launched it, so its
    /// connection outlives the build. A worker node builds a fresh component collection for every
    /// build it serves, so the object holding those connections has to be scoped to the process
    /// rather than the build; otherwise each build forgets the task hosts the previous one started,
    /// and those task hosts are left running -- unreachable by their launcher and unclaimable by
    /// anyone else, because a task host pipe accepts a single connection.
    /// </remarks>
    public class NodeProviderOutOfProcTaskHost_Tests
    {
        private readonly ITestOutputHelper _output;

        public NodeProviderOutOfProcTaskHost_Tests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void ProcessesToIgnoreKey_DistinguishesHandshakesForTheSameProcess()
        {
            const int processId = 1234;
            TaskHostHandshake x86 = new FrameworkTaskHostHandshake(new(NodeArchitecture.X86));
            TaskHostHandshake x64 = new FrameworkTaskHostHandshake(new(NodeArchitecture.X64));

            string x86Key = NodeProviderOutOfProcBase.GetProcessesToIgnoreKey(x86, processId);

            // A process rejected for an x64 request must remain a candidate for an x86 request.
            x86Key.ShouldNotBe(NodeProviderOutOfProcBase.GetProcessesToIgnoreKey(x64, processId));
            x86Key.ShouldBe(NodeProviderOutOfProcBase.GetProcessesToIgnoreKey(
                new FrameworkTaskHostHandshake(new(NodeArchitecture.X86)), processId));
            x86Key.ShouldNotBe(NodeProviderOutOfProcBase.GetProcessesToIgnoreKey(x86, processId + 1));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TaskHostLaunchRecipes_KeepHandshakeAndArgumentsTogether(bool nodeReuse)
        {
            TaskHostHandshakeOptions options = new(NodeReuse: nodeReuse, LowPriority: true);
            string dotnetRoot = Path.Combine(Path.GetTempPath(), "task-host-dotnet");
            string dotnetPath = Path.Combine(dotnetRoot, "dotnet");
            NetTaskHostRequest netRequest = new(options, new(DotnetHostPath: dotnetPath));
            FrameworkTaskHostRequest frameworkRequest = new(options);
            Clr2TaskHostRequest clr2Request = new(TaskHostHandshakeOptions.None);
            string dllPath = Path.Combine("sdk path", "MSBuild.dll");

            NodeLaunchData<TaskHostHandshake> appHost = NodeProviderOutOfProcTaskHost.CreateNetAppHostLaunchData(
                netRequest, "apphost", toolsDirectory: null);
            NodeLaunchData<TaskHostHandshake> dll = NodeProviderOutOfProcTaskHost.CreateNetDllLaunchData(
                netRequest, dllPath, toolsDirectory: null);
            NodeLaunchData<TaskHostHandshake> framework = NodeProviderOutOfProcTaskHost.CreateFrameworkLaunchData(
                frameworkRequest, "msbuild");
            NodeLaunchData<TaskHostHandshake> clr2 = NodeProviderOutOfProcTaskHost.CreateClr2LaunchData(
                clr2Request, "legacy-task-host", "legacy-directory");

            (appHost.Handshake is NetTaskHostHandshake).ShouldBeTrue();
            (dll.Handshake is NetTaskHostHandshake).ShouldBeTrue();
            (framework.Handshake is FrameworkTaskHostHandshake).ShouldBeTrue();
            (clr2.Handshake is Clr2TaskHostHandshake).ShouldBeTrue();

            NodeLaunchData<TaskHostHandshake>[] modernLaunches = [appHost, dll, framework];
            foreach (NodeLaunchData<TaskHostHandshake> launch in modernLaunches)
            {
                launch.ExpectedNodeMode.ShouldBe(NodeMode.OutOfProcTaskHostNode);
                NodeModeHelper.ExtractFromCommandLine(launch.CommandLineArgs).ShouldBe(launch.ExpectedNodeMode);
                launch.Handshake.HandshakeOptions.HasFlag(HandshakeOptions.NodeReuse).ShouldBe(nodeReuse);
                launch.Handshake.LowPriority.ShouldBeTrue();
                launch.CommandLineArgs.ShouldContain($"/nodereuse:{nodeReuse} /low:True");
            }

            string taskHostArguments = $"/nologo /nodemode:2 /nodereuse:{nodeReuse} /low:True /parentpacketversion:{NodePacketTypeExtensions.PacketVersion} ";
            appHost.CommandLineArgs.ShouldBe(taskHostArguments);
            framework.CommandLineArgs.ShouldBe(taskHostArguments);
            appHost.EnvironmentOverrides!["DOTNET_ROOT"].ShouldBe(dotnetRoot);
            dll.MSBuildLocation.ShouldBe(dotnetPath);
            dll.CommandLineArgs.ShouldBe($"\"{dllPath}\" {taskHostArguments}");
#if FEATURE_NET35_TASKHOST
            clr2.ExpectedNodeMode.ShouldBeNull();
            clr2.CommandLineArgs.ShouldBeEmpty();
#else
            clr2.ExpectedNodeMode.ShouldBe(NodeMode.OutOfProcTaskHostNode);
            clr2.CommandLineArgs.ShouldBe($"/nologo /nodemode:2 /nodereuse:False /low:False /parentpacketversion:{NodePacketTypeExtensions.PacketVersion} ");
#endif
            clr2.Handshake.HandshakeOptions.HasFlag(HandshakeOptions.NodeReuse).ShouldBeFalse();
        }

        [Fact]
        public void CreateProcessWideComponent_ReturnsTheSameInstanceEveryTime()
        {
            IBuildComponent first = NodeProviderOutOfProcTaskHost.CreateProcessWideComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
            IBuildComponent second = NodeProviderOutOfProcTaskHost.CreateProcessWideComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);

            first.ShouldNotBeNull();
            second.ShouldBeSameAs(first, "every build a worker node serves must resolve the same provider, or it forgets the task hosts the previous build left connected");
        }

        [Fact]
        public void CreateComponent_StillReturnsAFreshInstanceEachTime()
        {
            // BuildManager resolves the provider through the ordinary factory and is unaffected by
            // the process-wide one: its own lifetime already spans the builds it runs.
            IBuildComponent first = NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
            IBuildComponent second = NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);

            second.ShouldNotBeSameAs(first);
            first.ShouldNotBeSameAs(NodeProviderOutOfProcTaskHost.CreateProcessWideComponent(BuildComponentType.OutOfProcTaskHostNodeProvider));
        }

        [Fact]
        public void InitializeComponent_WhenAlreadyInitialized_KeepsConnectedNodesAndRefreshesTheHost()
        {
            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);

            MockHost firstBuildHost = new();
            provider.InitializeComponent(firstBuildHost);

            object connectedNodesAfterFirstBuild = provider.ConnectedNodes;
            connectedNodesAfterFirstBuild.ShouldNotBeNull();

            // The next build this worker node serves brings a new component host with it.
            MockHost secondBuildHost = new();
            provider.InitializeComponent(secondBuildHost);

            provider.ConnectedNodes.ShouldBeSameAs(
                connectedNodesAfterFirstBuild,
                "re-initializing drops the connections to task hosts that are still running, leaving them unreachable and unable to exit");

            provider.CurrentComponentHost.ShouldBeSameAs(secondBuildHost, "the provider must act on behalf of the build currently running");
        }

        [Fact]
        public void ConnectionPersistsAcrossBuilds_OnlyForATaskHostThisProcessCouldHaveRunItself()
        {
            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);

            NodeArchitecture sameArchitecture = CommunicationsUtilities
                .GetFrameworkTaskHostRequest(XMakeAttributes.GetCurrentMSBuildArchitecture())
                .Options.Architecture;

            provider.ConnectionPersists(new FrameworkTaskHostHandshake(new(sameArchitecture, NodeReuse: true))).ShouldBeTrue(
                "a task host that only exists to keep a task out of this process is owned by it");

            provider.ConnectionPersists(new FrameworkTaskHostHandshake(new(sameArchitecture))).ShouldBeFalse(
                "a task host not launched with node reuse exits at the end of the build");
        }

        [Fact]
        public void Clr2TaskHostsStayPooled()
        {
            // A task host this process cannot run the task without is useful to every other process
            // that needs the same runtime, so owning it would cost one idle task host per worker
            // node for a task that only ever runs in one of them at a time.
            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);

            provider.ConnectionPersists(new Clr2TaskHostHandshake(
                new(NodeReuse: true),
                BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot)).ShouldBeFalse();
        }

        [WindowsFullFrameworkOnlyFact]
        public void NetTaskHostsStayPooledOnFramework()
        {
            // .NET Framework MSBuild cannot run a Runtime="NET" task itself, so the task host it
            // launches for one is shared, not owned.
            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);

            provider.ConnectionPersists(new NetTaskHostHandshake(new(NodeReuse: true))).ShouldBeFalse();
        }

        [Fact]
        public void CrossArchitectureTaskHostsStayPooled()
        {
            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
            NodeArchitecture currentArchitecture = CommunicationsUtilities
                .GetFrameworkTaskHostRequest(XMakeAttributes.GetCurrentMSBuildArchitecture())
                .Options.Architecture;
            NodeArchitecture differentArchitecture = currentArchitecture == NodeArchitecture.X64
                ? NodeArchitecture.X86
                : NodeArchitecture.X64;

            provider.ConnectionPersists(new FrameworkTaskHostHandshake(new(differentArchitecture, NodeReuse: true))).ShouldBeFalse(
                "a task host of another architecture is useful to every process that needs that architecture");
        }

        [Theory]
        [InlineData("18.12", false)]
        [InlineData("999.999", true)]
        public void ConnectionPersistenceUsesWave18_12(string disabledWave, bool expectedPersistence)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabledWave);
            ChangeWaves.ResetStateForTests();

            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
            TaskHostHandshake handshake = CreateHandshake(CommunicationsUtilities.GetTaskHostRequest(TaskHostParameters.Empty, nodeReuse: true));

            ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_11).ShouldBeTrue();
            provider.ConnectionPersists(handshake).ShouldBe(expectedPersistence);
        }

        [Theory]
        [InlineData(4)]
        [InlineData(5)]
        public void LegacyTaskHostsAreNotTreatedAsPersistentConnections(byte version)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();
            NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
            TaskHostHandshake handshake = CreateHandshake(CommunicationsUtilities.GetTaskHostRequest(TaskHostParameters.Empty, nodeReuse: true));

            provider.ConnectionPersists(handshake, version).ShouldBeFalse();
        }

        private static TaskHostHandshake CreateHandshake(TaskHostRequest request) => request switch
        {
            NetTaskHostRequest net => net.CreateHandshake(),
            FrameworkTaskHostRequest framework => framework.CreateHandshake(),
            Clr2TaskHostRequest clr2 => clr2.CreateHandshake(BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot),
        };
    }
}
