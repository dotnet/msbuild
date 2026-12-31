// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    /// <summary>
    /// Tests for NodeProviderOutOfProc.
    /// </summary>
    public class NodeProviderOutOfProc_Tests
    {
        private readonly ITestOutputHelper _output;

        public NodeProviderOutOfProc_Tests(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <summary>
        /// Simulates a worker node that cannot be reached, for example because a sandbox blocks the pipe.
        /// The build must fail with an error that tells why, instead of failing without any error.
        /// </summary>
        [Fact]
        public void CreateNodes_WhenConnectionFails_LogsErrorWithReason()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string projectFile = env.CreateFile("empty.proj", """
                <Project>
                    <Target Name="Build" />
                </Project>
                """).Path;

            ExitingNodeLauncher launcher = new();
            using BuildManager buildManager = new();
            IBuildComponentHost host = buildManager;
            host.RegisterFactory(BuildComponentType.NodeLauncher, _ => launcher);
            host.RegisterFactory(BuildComponentType.OutOfProcNodeProvider, _ => new QuickNodeProviderOutOfProc());
            MockLogger logger = new(_output);

            BuildResult result = buildManager.Build(
                new BuildParameters
                {
                    DisableInProcNode = true,
                    MaxNodeCount = 1,
                    EnableNodeReuse = false,
                    Loggers = [logger],
                },
                new BuildRequestData(projectFile, new Dictionary<string, string>(), null, ["Build"], null));

            result.OverallResult.ShouldBe(BuildResultCode.Failure);
            result.Exception.ShouldBeOfType<BuildAbortedException>();
            launcher.LaunchCount.ShouldBe(QuickNodeProviderOutOfProc.Retries);

            BuildErrorEventArgs error = logger.Errors.ShouldHaveSingleItem();
            error.Code.ShouldBe("MSB4218");
            error.Message.ShouldContain("-maxCpuCount:1");

            string reason = ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                "NodeConnectionFailedProcessExited",
                launcher.LastProcessId,
                NamedPipeUtil.GetPlatformSpecificPipeName(launcher.LastProcessId),
                new TimeoutException().Message.TrimEnd(),
                ExitingNodeLauncher.ExitCode);
            error.Message.ShouldContain(reason);
        }

        /// <summary>
        /// When only some of the requested nodes connect, the build stops too.
        /// The error must still tell why the other nodes did not connect.
        /// </summary>
        [Fact]
        public void CreateNodes_WhenSomeConnectionsFail_LogsErrorWithReason()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            LimitListenerConnectionWait(env);
            using PartlyWorkingNodeLauncher launcher = new(workingNodeId: 2);
            ConcurrentQueue<string> log = new();
            TestComponentHost host = new(
                new BuildParameters { MaxNodeCount = 2, EnableNodeReuse = false },
                new MockLoggingService(log.Enqueue),
                launcher);

            // The working node must finish the handshake within the timeout, so do not make it too short.
            QuickNodeProviderOutOfProc provider = new(retries: 1, timeout: 3000);
            provider.InitializeComponent(host);

            IList<NodeInfo> nodes = provider.CreateNodes(nextNodeId: 2, launcher, CreateNodeConfiguration, numberOfNodesToCreate: 2);

            nodes.ShouldHaveSingleItem().NodeId.ShouldBe(2);
            log.ShouldContain("CouldNotConnectToMSBuildExe");
            string failedPipeName = NamedPipeUtil.GetPlatformSpecificPipeName(launcher.FailedProcessId);
            log.ShouldContain(line => line != null && line.Contains(failedPipeName));
        }

        [Fact]
        public void CreateNodes_WhenAnotherNodeSucceedsAfterRetry_LogsFailureOfNodeThatExhaustedRetries()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            LimitListenerConnectionWait(env);
            using PartlyWorkingNodeLauncher launcher = new(workingNodeId: 3, failWorkingNodeFirstAttempt: true);
            ConcurrentQueue<string> log = new();
            TestComponentHost host = new(
                new BuildParameters { MaxNodeCount = 2, EnableNodeReuse = false },
                new MockLoggingService(log.Enqueue),
                launcher);
            QuickNodeProviderOutOfProc provider = new(retries: 2, timeout: 3000, maxParallelism: 1);
            provider.InitializeComponent(host);

            IList<NodeInfo> nodes = provider.CreateNodes(nextNodeId: 2, launcher, CreateNodeConfiguration, numberOfNodesToCreate: 2);

            nodes.ShouldHaveSingleItem().NodeId.ShouldBe(3);
            launcher.LaunchedNodeIds.ToArray().ShouldBe([2, 2, 3, 3]);
            string failedPipeName = NamedPipeUtil.GetPlatformSpecificPipeName(launcher.FailedProcessId);
            string transientPipeName = NamedPipeUtil.GetPlatformSpecificPipeName(launcher.TransientFailedProcessId);
            log.ShouldContain(line => line != null && line.Contains(failedPipeName));
            log.ShouldNotContain(line => line != null && line.Contains(transientPipeName));
        }

        /// <summary>
        /// A positive MSBUILDNODECREATIONTIMEOUT overrides the time to wait for a new node, other values are ignored.
        /// The provider is created before the variable is set because the variable must be read when a node is
        /// launched: the provider can outlive a build, e.g. in a reused node or the MSBuild server.
        /// </summary>
        [Theory]
        [InlineData("120000", 120000)]
        [InlineData("0", 30000)]
        [InlineData("-1", 30000)]
        [InlineData("invalid", 30000)]
        public void TimeoutForNewNodeCreation_UsesPositiveValueFromEnvironment(string value, int expectedTimeout)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
            env.SetEnvironmentVariable("MSBUILDNODECREATIONTIMEOUT", value);

            provider.TestTimeoutForNewNodeCreation.ShouldBe(expectedTimeout);
        }

        /// <summary>
        /// The test listener waits for a client up to the node connection timeout (15 minutes by default),
        /// and disposing the listener waits for that wait to end. Make the wait short, so that cleanup
        /// cannot hang when the handshake fails.
        /// </summary>
        private static void LimitListenerConnectionWait(TestEnvironment env)
            => env.SetEnvironmentVariable("MSBUILDNODECONNECTIONTIMEOUT", "10000");

        private static NodeConfiguration CreateNodeConfiguration(NodeInfo nodeInfo) => new(
            nodeInfo.NodeId,
            new BuildParameters(),
            [],
#if FEATURE_APPDOMAIN
            null,
#endif
            new LoggingNodeConfiguration());

        private sealed class QuickNodeProviderOutOfProc : NodeProviderOutOfProc
        {
            public const int Retries = 2;

            public QuickNodeProviderOutOfProc(int retries = Retries, int timeout = 100, int maxParallelism = -1)
            {
                NodeCreationRetries = retries;
                TimeoutForNewNodeCreation = timeout;
                NodeCreationParallelOptions = new ParallelOptions { MaxDegreeOfParallelism = maxParallelism };
            }
        }

        private sealed class TestComponentHost(BuildParameters buildParameters, ILoggingService loggingService, IBuildComponent nodeLauncher) : IBuildComponentHost
        {
            public string Name => nameof(TestComponentHost);

            public BuildParameters BuildParameters => buildParameters;

            public LegacyThreadingData LegacyThreadingData => null;

            public ILoggingService LoggingService => loggingService;

            public void RegisterFactory(BuildComponentType factoryType, BuildComponentFactoryDelegate factory) => throw new NotSupportedException();

            public IBuildComponent GetComponent(BuildComponentType type) => type == BuildComponentType.NodeLauncher
                ? nodeLauncher
                : throw new ArgumentException($"Unexpected component type {type}.", nameof(type));

            public TComponent GetComponent<TComponent>(BuildComponentType type)
                where TComponent : IBuildComponent
                => (TComponent)GetComponent(type);
        }

        /// <summary>
        /// For one node id, starts a process and listens on its node pipe in this process, so the connection works.
        /// For other node ids, starts a process that exits at once, so the connection fails.
        /// Also acts as a packet factory that ignores all packets.
        /// </summary>
        private sealed class PartlyWorkingNodeLauncher(int workingNodeId, bool failWorkingNodeFirstAttempt = false) : INodeLauncher, IBuildComponent, INodePacketFactory, IDisposable
        {
            private readonly ConcurrentQueue<Process> _processes = new();
            private ServerNodeEndpointOutOfProc _endpoint;
            private int _failedProcessId;
            private int _transientFailedProcessId;
            private int _workingNodeAttempts;

            public int FailedProcessId => Volatile.Read(ref _failedProcessId);

            public int TransientFailedProcessId => Volatile.Read(ref _transientFailedProcessId);

            public ConcurrentQueue<int> LaunchedNodeIds { get; } = new();

            public Process Start(NodeLaunchData launchData, int nodeId)
            {
                LaunchedNodeIds.Enqueue(nodeId);
                bool isWorkingNode = nodeId == workingNodeId;
                bool works = isWorkingNode && (!failWorkingNodeFirstAttempt || Interlocked.Increment(ref _workingNodeAttempts) > 1);
                ProcessStartInfo startInfo = (NativeMethodsShared.IsWindows, works) switch
                {
                    (true, true) => new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul"),
                    (true, false) => new ProcessStartInfo("cmd.exe", "/c exit 1"),
                    (false, true) => new ProcessStartInfo("/bin/sh", "-c \"sleep 60\""),
                    (false, false) => new ProcessStartInfo("/bin/sh", "-c \"exit 1\""),
                };
                startInfo.UseShellExecute = false;
                startInfo.CreateNoWindow = true;

                Process process = Process.Start(startInfo);

                if (works)
                {
                    _processes.Enqueue(process);
                    _endpoint = new ServerNodeEndpointOutOfProc(
                        NamedPipeUtil.GetPlatformSpecificPipeName(process.Id),
                        NodeProviderOutOfProc.GetHandshake(enableNodeReuse: false, enableLowPriority: false));
                    _endpoint.Listen(this);
                }
                else
                {
                    process.WaitForExit();
                    if (isWorkingNode)
                    {
                        Volatile.Write(ref _transientFailedProcessId, process.Id);
                    }
                    else
                    {
                        Volatile.Write(ref _failedProcessId, process.Id);
                    }
                }

                return process;
            }

            public void Dispose()
            {
                _endpoint?.Disconnect();
                while (_processes.TryDequeue(out Process process))
                {
                    if (!process.HasExited)
                    {
                        process.KillTree(timeoutMilliseconds: 5000);
                    }

                    process.Dispose();
                }
            }

            public void InitializeComponent(IBuildComponentHost host)
            {
            }

            public void ShutdownComponent()
            {
            }

            public void RegisterPacketHandler(NodePacketType packetType, NodePacketFactoryMethod factory, INodePacketHandler handler)
            {
            }

            public void UnregisterPacketHandler(NodePacketType packetType)
            {
            }

            public void DeserializeAndRoutePacket(int nodeId, NodePacketType packetType, ITranslator translator)
            {
            }

            public INodePacket DeserializePacket(NodePacketType packetType, ITranslator translator) => null;

            public void RoutePacket(int nodeId, INodePacket packet)
            {
            }
        }

        /// <summary>
        /// Starts a process that exits at once, so no node pipe is ever created.
        /// </summary>
        private sealed class ExitingNodeLauncher : INodeLauncher, IBuildComponent
        {
            public const int ExitCode = 42;

            public int LaunchCount { get; private set; }

            public int LastProcessId { get; private set; }

            public void InitializeComponent(IBuildComponentHost host)
            {
            }

            public void ShutdownComponent()
            {
            }

            public Process Start(NodeLaunchData launchData, int nodeId)
            {
                ProcessStartInfo startInfo = NativeMethodsShared.IsWindows
                    ? new ProcessStartInfo("cmd.exe", $"/c exit {ExitCode}")
                    : new ProcessStartInfo("/bin/sh", $"-c \"exit {ExitCode}\"");
                startInfo.UseShellExecute = false;
                startInfo.CreateNoWindow = true;

                Process process = Process.Start(startInfo);
                process.WaitForExit();
                LaunchCount++;
                LastProcessId = process.Id;
                return process;
            }
        }
        /// <summary>
        /// Test helper class to expose protected methods for testing.
        /// Uses configurable overrides for testing.
        /// </summary>
        private sealed class TestableNodeProviderOutOfProcBase : NodeProviderOutOfProcBase
        {
            private readonly int _systemWideNodeCount;
            private readonly int? _thresholdOverride;

            public TestableNodeProviderOutOfProcBase(int systemWideNodeCount, int? thresholdOverride = null)
            {
                _systemWideNodeCount = systemWideNodeCount;
                _thresholdOverride = thresholdOverride;
            }

            protected override int GetNodeReuseThreshold()
            {
                // If threshold is overridden, use it; otherwise use base implementation
                return _thresholdOverride ?? base.GetNodeReuseThreshold();
            }

            protected override int CountSystemWideActiveNodes()
            {
                return _systemWideNodeCount;
            }

            public bool[] TestDetermineNodesForReuse(int nodeCount, bool enableReuse)
            {
                return DetermineNodesForReuse(nodeCount, enableReuse);
            }

            public int TestGetNodeReuseThreshold()
            {
                return GetNodeReuseThreshold();
            }

            public int TestTimeoutForNewNodeCreation => TimeoutForNewNodeCreation;

            public IList<NodeContext> TestGetNodes(
                IBuildComponentHost componentHost,
                NodeLaunchData launchData,
                int nextNodeId,
                INodePacketFactory factory)
            {
                ComponentHost = componentHost;
                return GetNodes(launchData, nextNodeId, factory, _ => { }, _ => { }, 1, out _);
            }
        }

        private sealed class FakeNodeLauncher : INodeLauncher, IBuildComponent
        {
            private readonly Func<Process> _startProcess;

            public int LaunchCount { get; private set; }

            public FakeNodeLauncher(Func<Process> startProcess) => _startProcess = startProcess;

            public Process Start(NodeLaunchData launchData, int nodeId)
            {
                LaunchCount++;
                return _startProcess();
            }

            public void InitializeComponent(IBuildComponentHost host) { }

            public void ShutdownComponent() { }
        }

        private sealed class FakeComponentHost : IBuildComponentHost
        {
            private readonly INodeLauncher _nodeLauncher;

            public FakeComponentHost(INodeLauncher nodeLauncher) => _nodeLauncher = nodeLauncher;

            public string Name => nameof(FakeComponentHost);

            public BuildParameters BuildParameters { get; } = new();

            public LegacyThreadingData LegacyThreadingData { get; } = new();

            public ILoggingService LoggingService => null;

            public void RegisterFactory(BuildComponentType factoryType, BuildComponentFactoryDelegate factory) { }

            public IBuildComponent GetComponent(BuildComponentType type)
                => type == BuildComponentType.NodeLauncher ? (IBuildComponent)_nodeLauncher : null;

            public TComponent GetComponent<TComponent>(BuildComponentType type) where TComponent : IBuildComponent
                => (TComponent)GetComponent(type);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenReuseDisabled_AllNodesShouldTerminate()
        {
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 10, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: false);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == false);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenThresholdIsZero_AllNodesShouldTerminate()
        {
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 10, thresholdOverride: 0);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == false);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenUnderThreshold_AllNodesShouldBeReused()
        {
            // System has 3 nodes total, threshold is 4, so we're under the limit
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 3, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == true);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenAtThreshold_AllNodesShouldBeReused()
        {
            // System has 4 nodes total, threshold is 4, so we're at the limit
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 4, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 4, enableReuse: true);
            
            result.Length.ShouldBe(4);
            result.ShouldAllBe(shouldReuse => shouldReuse == true);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenOverThreshold_ExcessNodesShouldTerminate()
        {
            // System has 10 nodes total, threshold is 4
            // This instance has 3 nodes
            // We should keep 0 nodes from this instance (since 10 - 3 = 7, which is already > threshold)
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 10, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == false);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenSlightlyOverThreshold_SomeNodesShouldBeReused()
        {
            // System has 6 nodes total, threshold is 4
            // This instance has 3 nodes
            // Other instances have 6 - 3 = 3 nodes
            // We need to reduce by 2 nodes to reach threshold
            // So we should keep 1 node from this instance
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 6, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            // First node should be reused, others should terminate
            result[0].ShouldBeTrue();
            result[1].ShouldBeFalse();
            result[2].ShouldBeFalse();
        }

        [Fact]
        public void DetermineNodesForReuse_WithSingleNode_BehavesCorrectly()
        {
            // System has 5 nodes total, threshold is 4
            // This instance has 1 node
            // We're over threshold, but only by 1
            // We should terminate this node since others already meet threshold
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 5, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 1, enableReuse: true);
            
            result.Length.ShouldBe(1);
            result[0].ShouldBeFalse();
        }

        [Fact]
        public async Task StartNewNode_TerminatesOrphanedChildAndStopsRetrying_OnHandshakeMismatch()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            List<Process> launchedProcesses = [];
            List<NamedPipeServerStream> pipeServers = [];
            List<Task> serverTasks = [];

            try
            {
                FakeNodeLauncher launcher = new(() =>
                {
                    ProcessStartInfo psi = NativeMethodsShared.IsWindows
                        ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
                        : new ProcessStartInfo("/bin/sleep", "60");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;

                    Process proc = Process.Start(psi);
                    env.WithTransientProcess(proc.Id);
                    launchedProcesses.Add(proc);

                    string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(proc.Id);
                    NamedPipeServerStream pipeServer = new(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 1024,
                        outBufferSize: 1024);
                    pipeServers.Add(pipeServer);

                    // Simulate a child TaskHost rejecting handshake part 2 (salt mismatch)
                    // and then staying alive waiting for another connection.
                    serverTasks.Add(Task.Run(() =>
                    {
                        pipeServer.WaitForConnection();
                        byte[] handshakeBytes = new byte[4 * 7 + 8];
                        _ = pipeServer.Read(handshakeBytes, 0, handshakeBytes.Length);
                        pipeServer.WriteIntForHandshake(2);
                        pipeServer.Flush();
                    }));

                    // Return a separate Process handle so the test can still inspect HasExited after
                    // StartNewNode disposes its Process instance.
                    return Process.GetProcessById(proc.Id);
                });

                FakeComponentHost host = new(launcher);
                TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
                NodeLaunchData launchData = new(
                    MSBuildLocation: "fake.exe",
                    CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                    Handshake: new Handshake(HandshakeOptions.TaskHost));

                IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());

                nodes.Count.ShouldBe(0);
                launcher.LaunchCount.ShouldBe(1, "Deterministic handshake mismatch should not retry 10 times.");
                launchedProcesses.Count.ShouldBe(1);
                launchedProcesses[0].WaitForExit(5000).ShouldBeTrue("Orphaned child process should be terminated on handshake mismatch.");

                await Task.WhenAll(serverTasks);
            }
            finally
            {
                foreach (NamedPipeServerStream pipeServer in pipeServers)
                {
                    pipeServer.Dispose();
                }

                foreach (Process proc in launchedProcesses)
                {
                    proc.Dispose();
                }
            }
        }

        [Fact]
        public void StartNewNode_CancelsPipeConnectWhenChildExitsImmediately()
        {
            FakeNodeLauncher launcher = new(() =>
            {
                ProcessStartInfo psi = NativeMethodsShared.IsWindows
                    ? new ProcessStartInfo("cmd.exe", "/c exit 1")
                    : new ProcessStartInfo("/bin/sh", "-c \"exit 1\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                return Process.Start(psi);
            });

            FakeComponentHost host = new(launcher);
            TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
            NodeLaunchData launchData = new(
                MSBuildLocation: "fake.exe",
                CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                Handshake: new Handshake(HandshakeOptions.TaskHost));

            Stopwatch sw = Stopwatch.StartNew();
            IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());
            sw.Stop();

            nodes.Count.ShouldBe(0);
            // Without process-exit cancellation, 10 retries * 30s timeout = 5 minutes.
            sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        }

        [Fact]
        public async Task StartNewNode_DoesNotTerminateReusableChild_OnHandshakeMismatch()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            List<Process> launchedProcesses = [];
            List<NamedPipeServerStream> pipeServers = [];
            List<Task> serverTasks = [];

            try
            {
                FakeNodeLauncher launcher = new(() =>
                {
                    ProcessStartInfo psi = NativeMethodsShared.IsWindows
                        ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
                        : new ProcessStartInfo("/bin/sleep", "60");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;

                    Process proc = Process.Start(psi);
                    env.WithTransientProcess(proc.Id);
                    launchedProcesses.Add(proc);

                    string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(proc.Id);
                    NamedPipeServerStream pipeServer = new(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 1024,
                        outBufferSize: 1024);
                    pipeServers.Add(pipeServer);

                    serverTasks.Add(Task.Run(() =>
                    {
                        pipeServer.WaitForConnection();
                        byte[] handshakeBytes = new byte[4 * 7 + 8];
                        _ = pipeServer.Read(handshakeBytes, 0, handshakeBytes.Length);
                        pipeServer.WriteIntForHandshake(2);
                        pipeServer.Flush();
                    }));

                    return Process.GetProcessById(proc.Id);
                });

                FakeComponentHost host = new(launcher);
                TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
                NodeLaunchData launchData = new(
                    MSBuildLocation: "fake.exe",
                    CommandLineArgs: "/nologo /nodemode:2 /nodereuse:True",
                    Handshake: new Handshake(HandshakeOptions.TaskHost | HandshakeOptions.NodeReuse));

                IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());

                nodes.Count.ShouldBe(0);
                launcher.LaunchCount.ShouldBe(1, "Deterministic handshake mismatch should not retry 10 times.");
                launchedProcesses.Count.ShouldBe(1);
                launchedProcesses[0].HasExited.ShouldBeFalse("Reusable child process must not be killed because another parallel build may have claimed it.");

                await Task.WhenAll(serverTasks);
            }
            finally
            {
                foreach (NamedPipeServerStream pipeServer in pipeServers)
                {
                    pipeServer.Dispose();
                }

                foreach (Process proc in launchedProcesses)
                {
                    proc.Dispose();
                }
            }
        }

        [Fact]
        public void StartNewNode_CancelsPipeConnectWhenHandleFreeChildAlreadyExited()
        {
            FakeNodeLauncher launcher = new(() =>
            {
                ProcessStartInfo psi = NativeMethodsShared.IsWindows
                    ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
                    : new ProcessStartInfo("/bin/sleep", "60");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using Process proc = Process.Start(psi);
                // Obtain a handle-free wrapper (matching Windows NodeLauncher's Process.GetProcessById),
                // then terminate the child before returning so the wrapper sees an already-exited process.
                Process handleFreeWrapper = Process.GetProcessById(proc.Id);
                proc.Kill();
                proc.WaitForExit(5000);
                return handleFreeWrapper;
            });

            FakeComponentHost host = new(launcher);
            TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
            NodeLaunchData launchData = new(
                MSBuildLocation: "fake.exe",
                CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                Handshake: new Handshake(HandshakeOptions.TaskHost));

            Stopwatch sw = Stopwatch.StartNew();
            IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());
            sw.Stop();

            nodes.Count.ShouldBe(0);
            sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        }

        [Fact]
        public async Task StartNewNode_RetriesWhenPipeClosesWithEofBeforeHandshakeReply()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            List<Process> launchedProcesses = [];
            List<NamedPipeServerStream> pipeServers = [];
            List<Task> serverTasks = [];
            int attempt = 0;

            try
            {
                FakeNodeLauncher launcher = new(() =>
                {
                    int currentAttempt = Interlocked.Increment(ref attempt);
                    ProcessStartInfo psi = NativeMethodsShared.IsWindows
                        ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
                        : new ProcessStartInfo("/bin/sleep", "60");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;

                    Process proc = Process.Start(psi);
                    env.WithTransientProcess(proc.Id);
                    launchedProcesses.Add(proc);

                    string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(proc.Id);
                    NamedPipeServerStream pipeServer = new(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 1024,
                        outBufferSize: 1024);
                    pipeServers.Add(pipeServer);

                    serverTasks.Add(Task.Run(() =>
                    {
                        pipeServer.WaitForConnection();
                        if (currentAttempt == 1)
                        {
                            // First attempt: close immediately (0-byte EOF) as if the worker exited
                            // before replying. This must be treated as UnexpectedEndOfStream and retried.
                            pipeServer.Dispose();
                        }
                        else
                        {
                            // Second attempt: send an explicit handshake rejection so retries stop cleanly.
                            byte[] handshakeBytes = new byte[4 * 7 + 8];
                            _ = pipeServer.Read(handshakeBytes, 0, handshakeBytes.Length);
                            pipeServer.WriteIntForHandshake(2);
                            pipeServer.Flush();
                        }
                    }));

                    return Process.GetProcessById(proc.Id);
                });

                FakeComponentHost host = new(launcher);
                TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
                NodeLaunchData launchData = new(
                    MSBuildLocation: "fake.exe",
                    CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                    Handshake: new Handshake(HandshakeOptions.TaskHost));

                IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());

                nodes.Count.ShouldBe(0);
                launcher.LaunchCount.ShouldBe(2, "EOF before handshake reply must retry rather than stopping as VersionMismatch.");
                await Task.WhenAll(serverTasks);
            }
            finally
            {
                foreach (NamedPipeServerStream pipeServer in pipeServers)
                {
                    pipeServer.Dispose();
                }

                foreach (Process proc in launchedProcesses)
                {
                    proc.Dispose();
                }
            }
        }

        [Fact]
        public async Task StartNewNode_WhenWave18_15Disabled_RetriesAndDoesNotTerminateChild_OnHandshakeMismatch()
        {
            List<Process> launchedProcesses = [];
            List<NamedPipeServerStream> pipeServers = [];
            List<Task> serverTasks = [];

            try
            {
                using (TestEnvironment env = TestEnvironment.Create(_output))
                {
                    env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_15.ToString());
                    ChangeWaves.ResetStateForTests();

                    FakeNodeLauncher launcher = new(() =>
                    {
                        ProcessStartInfo psi = NativeMethodsShared.IsWindows
                            ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
                            : new ProcessStartInfo("/bin/sleep", "60");
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        psi.RedirectStandardOutput = true;
                        psi.RedirectStandardError = true;

                        Process proc = Process.Start(psi);
                        env.WithTransientProcess(proc.Id);
                        launchedProcesses.Add(proc);

                        string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(proc.Id);
                        NamedPipeServerStream pipeServer = new(
                            pipeName,
                            PipeDirection.InOut,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous,
                            inBufferSize: 1024,
                            outBufferSize: 1024);
                        pipeServers.Add(pipeServer);

                        serverTasks.Add(Task.Run(() =>
                        {
                            pipeServer.WaitForConnection();
                            byte[] handshakeBytes = new byte[4 * 7 + 8];
                            _ = pipeServer.Read(handshakeBytes, 0, handshakeBytes.Length);
                            pipeServer.WriteIntForHandshake(2);
                            pipeServer.Flush();
                        }));

                        return Process.GetProcessById(proc.Id);
                    });

                    FakeComponentHost host = new(launcher);
                    TestableNodeProviderOutOfProcBase provider = new(systemWideNodeCount: 0);
                    NodeLaunchData launchData = new(
                        MSBuildLocation: "fake.exe",
                        CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                        Handshake: new Handshake(HandshakeOptions.TaskHost));

                    IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());

                    nodes.Count.ShouldBe(0);
                    launcher.LaunchCount.ShouldBe(10, "When ChangeWave 18.15 is disabled, StartNewNode should keep retrying on handshake mismatch.");
                    launchedProcesses.Count.ShouldBe(10);
                    launchedProcesses.ShouldAllBe(p => !p.HasExited, "When ChangeWave 18.15 is disabled, orphaned child processes should not be terminated.");

                    await Task.WhenAll(serverTasks);
                }
            }
            finally
            {
                ChangeWaves.ResetStateForTests();

                foreach (NamedPipeServerStream pipeServer in pipeServers)
                {
                    pipeServer.Dispose();
                }

                foreach (Process proc in launchedProcesses)
                {
                    proc.Dispose();
                }
            }
        }
    }
}
