// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Construction;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Eventing;

#if NETFRAMEWORK
using System.Security.Principal;
#endif

using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
#if FEATURE_NET35_TASKHOST
using Microsoft.Build.Utilities;
#endif
using Constants = Microsoft.Build.Framework.Constants;

#nullable disable

namespace Microsoft.Build.BackEnd
{
    /// <summary>
    /// Contains the shared pieces of code from NodeProviderOutOfProc
    /// and NodeProviderOutOfProcTaskHost.
    /// </summary>
    internal abstract partial class NodeProviderOutOfProcBase
    {
        /// <summary>
        /// The maximum number of bytes to write
        /// </summary>
        private const int MaxPacketWriteSize = 1048576;

        /// <summary>
        /// The number of times to retry creating an out-of-proc node.
        /// </summary>
        protected int NodeCreationRetries { get; init; } = 10;

        /// <summary>
        /// The default amount of time to wait for an out-of-proc node to spool up before we give up.
        /// </summary>
        private const int DefaultTimeoutForNewNodeCreation = 30000;

        private int? _timeoutForNewNodeCreation;

        /// <summary>
        /// The amount of time to wait for an out-of-proc node to spool up before we give up.
        /// Unless a derived class sets it, it comes from MSBUILDNODECREATIONTIMEOUT, read on every launch
        /// because this provider can outlive a build, e.g. in a reused node or the MSBuild server.
        /// </summary>
        protected int TimeoutForNewNodeCreation
        {
            get => _timeoutForNewNodeCreation ?? GetTimeoutForNewNodeCreationFromEnvironment();
            init => _timeoutForNewNodeCreation = value;
        }

        /// <summary>
        /// Controls parallel node creation.
        /// </summary>
        protected ParallelOptions NodeCreationParallelOptions { get; init; } = new();

        /// <summary>
        /// The amount of time to wait for an out-of-proc node to exit.
        /// </summary>
        private const int TimeoutForWaitForExit = 30000;

#if !FEATURE_PIPEOPTIONS_CURRENTUSERONLY
        private static readonly WindowsIdentity s_currentWindowsIdentity = WindowsIdentity.GetCurrent();
#endif
        /// <summary>
        /// The build component host.
        /// </summary>
        private IBuildComponentHost _componentHost;

        /// <summary>
        /// Keeps track of the processes we've already checked for nodes so we don't check them again.
        /// We decided to use ConcurrentDictionary of(string, byte) as common implementation of ConcurrentHashSet.
        /// </summary>
        private readonly ConcurrentDictionary<string, byte /*void*/> _processesToIgnore = new();

        /// <summary>
        /// Stops skipping the processes this provider failed to connect to, so the next build
        /// retries them instead of starting new nodes.
        /// </summary>
        private protected void ClearProcessesToIgnore() => _processesToIgnore.Clear();

        /// <summary>
        /// Delegate used to tell the node provider that a context has been created.
        /// </summary>
        /// <param name="context">The created node context.</param>
        internal delegate void NodeContextCreatedDelegate(NodeContext context);

        /// <summary>
        /// Delegate used to tell the node provider that a context has terminated.
        /// </summary>
        /// <param name="nodeId">The id of the node which terminated.</param>
        internal delegate void NodeContextTerminateDelegate(int nodeId);

        /// <summary>
        /// The build component host.
        /// </summary>
        protected IBuildComponentHost ComponentHost
        {
            get { return _componentHost; }
            set { _componentHost = value; }
        }

        /// <summary>
        /// Sends data to the specified node.
        /// </summary>
        /// <param name="context">The node to which data shall be sent.</param>
        /// <param name="packet">The packet to send.</param>
        protected void SendData(NodeContext context, INodePacket packet)
        {
            ArgumentNullException.ThrowIfNull(packet);
            context.SendData(packet);
        }

        /// <summary>
        /// Shuts down all of the connected managed nodes.
        /// </summary>
        /// <param name="contextsToShutDown">List of the contexts to be shut down</param>
        /// <param name="enableReuse">Flag indicating if nodes should prepare for reuse.</param>
        protected void ShutdownConnectedNodes(List<NodeContext> contextsToShutDown, bool enableReuse)
        {
            // Send the build completion message to the nodes, causing them to shutdown or reset.
            _processesToIgnore.Clear();

            // We wait for child nodes to exit to avoid them changing the terminal
            // after this process terminates.
            bool waitForExit = !enableReuse &&
                                !Console.IsInputRedirected &&
                                Traits.Instance.EscapeHatches.EnsureStdOutForChildNodesIsPrimaryStdout;

            // Determine which nodes should actually be reused based on system-wide node count
            bool[] shouldReuseNode = DetermineNodesForReuse(contextsToShutDown.Count, enableReuse);

            Task[] waitForExitTasks = waitForExit && contextsToShutDown.Count > 0 ? new Task[contextsToShutDown.Count] : null;
            int i = 0;
            int contextIndex = 0;
            var loggingService = _componentHost.LoggingService;
            foreach (NodeContext nodeContext in contextsToShutDown)
            {
                if (nodeContext is null)
                {
                    contextIndex++;
                    continue;
                }

                // Use the per-node reuse decision
                bool reuseThisNode = shouldReuseNode[contextIndex++];
                nodeContext.SendData(new NodeBuildComplete(reuseThisNode));

                if (!reuseThisNode || waitForExit)
                {
                    if (i < (waitForExitTasks?.Length ?? 0))
                    {
                        waitForExitTasks[i++] = nodeContext.WaitForExitAsync(loggingService);
                    }
                }
            }
            if (waitForExitTasks != null && i > 0)
            {
                if (i < waitForExitTasks.Length)
                {
                    Array.Resize(ref waitForExitTasks, i);
                }
                Task.WaitAll(waitForExitTasks);
            }
        }

        /// <summary>
        /// Shuts down all of the managed nodes permanently.
        /// </summary>
        /// <param name="nodeReuse">Whether to reuse the node</param>
        /// <param name="terminateNode">Delegate used to tell the node provider that a context has terminated</param>
        protected void ShutdownAllNodes(bool nodeReuse, NodeContextTerminateDelegate terminateNode)
        {
            List<Process> nodeProcesses = GetPossibleRunningNodes().nodeProcesses.ToList();

            // Find proper MSBuildTaskHost executable name
            string msbuildtaskhostExeName = NodeProviderOutOfProcTaskHost.TaskHostNameForClr2TaskHost;

            // Search for all instances of msbuildtaskhost process and add them to the process list
            nodeProcesses.AddRange(Process.GetProcessesByName(Path.GetFileNameWithoutExtension(msbuildtaskhostExeName)));

            // For all processes in the list, send signal to terminate if able to connect
            foreach (Process nodeProcess in nodeProcesses)
            {
                // A 2013 comment suggested some nodes take this long to respond, so a smaller timeout would miss nodes.
                int timeout = 30;

                Stream nodeStream = null;
                try
                {
                    // Attempt to connect to the process with the handshake without low priority.
#pragma warning disable CA2000 // The stream is transferred to NodeContext or disposed in the finally block.
                    nodeStream = TryConnectToProcess(nodeProcess.Id, timeout, NodeProviderOutOfProc.GetHandshake(nodeReuse, false), out HandshakeResult result);

                    if (nodeStream == null)
                    {
                        // If we couldn't connect attempt to connect to the process with the handshake including low priority.
                        nodeStream = TryConnectToProcess(nodeProcess.Id, timeout, NodeProviderOutOfProc.GetHandshake(nodeReuse, true), out result);
                    }
#pragma warning restore CA2000

                    if (nodeStream != null)
                    {
                        // If we're able to connect to such a process, send a packet requesting its termination
                        CommunicationsUtilities.Trace($"Shutting down node with pid = {nodeProcess.Id}");
                        RequestNodeShutdown(nodeProcess, nodeStream, terminateNode, result.NegotiatedPacketVersion);
                        nodeStream = null;
                    }
                }
                finally
                {
                    nodeStream?.Dispose();
                }
            }
        }

        /// <summary>
        /// Transfers the pipe to a context that keeps it open until the node acknowledges shutdown or disconnects.
        /// </summary>
        internal static NodeContext RequestNodeShutdown(Process nodeProcess, Stream nodeStream, NodeContextTerminateDelegate terminateNode, byte negotiatedVersion)
        {
            NodePacketFactory factory = new();
            factory.RegisterPacketHandler(NodePacketType.NodeShutdown, NodeShutdown.FactoryForDeserialization, new ShutdownPacketHandler());
            NodeContext context = new(0, nodeProcess, nodeStream, factory, terminateNode, negotiatedVersion);
            context.BeginAsyncPacketRead();
            context.SendData(new NodeBuildComplete(false /* no node reuse */));
            return context;
        }

        private sealed class ShutdownPacketHandler : INodePacketHandler
        {
            public void PacketReceived(int nodeId, INodePacket packet)
            {
                NodeShutdown shutdown = (NodeShutdown)packet;
                CommunicationsUtilities.Trace(nodeId, $"Shutdown response: {shutdown.Reason}. {shutdown.Exception}");
            }
        }

        /// <summary>
        /// Finds or creates child processes which can act as nodes using the provided launch data.
        /// </summary>
        /// <param name="nodeLaunchData">The launch configuration containing executable path, arguments, and environment overrides.</param>
        /// <param name="nextNodeId">The next node ID to use.</param>
        /// <param name="factory">The packet factory for communication.</param>
        /// <param name="createNode">Callback when a node is created.</param>
        /// <param name="terminateNode">Callback when a node terminates.</param>
        /// <param name="numberOfNodesToCreate">Number of nodes to create.</param>
        /// <param name="lastConnectionFailure">A description of the last failed attempt for a node that exhausted its retries, or null if every node connected.</param>
        protected IList<NodeContext> GetNodes(
            NodeLaunchData nodeLaunchData,
            int nextNodeId,
            INodePacketFactory factory,
            NodeContextCreatedDelegate createNode,
            NodeContextTerminateDelegate terminateNode,
            int numberOfNodesToCreate,
            out string lastConnectionFailure)
        {
            string commandLineArgs = nodeLaunchData.CommandLineArgs;
#if DEBUG
            if (Execution.BuildManager.WaitForDebugger)
            {
                commandLineArgs += " /wfd";
            }
#endif

            var msbuildLocation = nodeLaunchData.MSBuildLocation;
            if (String.IsNullOrEmpty(msbuildLocation))
            {
                msbuildLocation = _componentHost.BuildParameters.NodeExeLocation;
            }

            // Extract the expected NodeMode from the command line arguments
            NodeMode? expectedNodeMode = NodeModeHelper.ExtractFromCommandLine(commandLineArgs);

#if RUNTIME_TYPE_NETCORE
            // When MSBuild is hosted by dotnet.exe (e.g. `dotnet build`), NodeExeLocation may resolve
            // to the AppHost (MSBuild.exe on Windows, MSBuild on Unix) because BuildEnvironmentHelper
            // prefers the AppHost over MSBuild.dll. Launching worker nodes as MSBuild.exe AppHost
            // processes is measurably slower than using dotnet MSBuild.dll. Prefer MSBuild.dll so
            // worker nodes are launched via dotnet.exe, matching the parent process.
            // This only applies to regular out-of-proc worker nodes (nodemode:1), not task host nodes
            // (nodemode:2) which may need the AppHost for COM host object support.
            if (expectedNodeMode == NodeMode.OutOfProcNode)
            {
                msbuildLocation = RemapAppHostToManagedDllIfHostedByDotnet(msbuildLocation);
            }
#endif

            if (String.IsNullOrEmpty(msbuildLocation))
            {
                string msbuildExeName = Environment.GetEnvironmentVariable("MSBUILD_EXE_NAME");

                if (!String.IsNullOrEmpty(msbuildExeName))
                {
                    // we assume that MSBUILD_EXE_NAME is, in fact, just the name.
                    msbuildLocation = Path.Combine(msbuildExeName, ".exe");
                }
            }

            bool nodeReuseRequested = Handshake.IsHandshakeOptionEnabled(nodeLaunchData.Handshake.HandshakeOptions, HandshakeOptions.NodeReuse);

            // Get all process of possible running node processes for reuse and put them into ConcurrentQueue.
            // Processes from this queue will be concurrently consumed by TryReusePossibleRunningNodes while
            //    trying to connect to them and reuse them. When queue is empty, no process to reuse left
            //    new node process will be started.
            string expectedProcessName = null;
            ConcurrentQueue<Process> possibleRunningNodes = null;

            // Try to connect to idle nodes if node reuse is enabled. Scanning the machine for candidates is
            // best effort: if it fails we simply have nothing to reuse and fall back to launching new nodes.
            if (nodeReuseRequested)
            {
                try
                {
                    IList<Process> possibleRunningNodesList;
                    MSBuildEventSource.Log.NodeReuseScanStart();
                    (expectedProcessName, possibleRunningNodesList) = GetPossibleRunningNodes(msbuildLocation, expectedNodeMode);
                    MSBuildEventSource.Log.NodeReuseScanStop(possibleRunningNodesList.Count);
                    possibleRunningNodes = new ConcurrentQueue<Process>(possibleRunningNodesList);

                    if (possibleRunningNodesList.Count > 0)
                    {
                        CommunicationsUtilities.Trace($"Attempting to connect to {possibleRunningNodesList.Count} existing processes '{expectedProcessName}'...");
                    }
                }
                catch (Exception ex) when (!ExceptionHandling.IsCriticalException(ex))
                {
                    CommunicationsUtilities.Trace($"Failed to scan for reusable nodes, will launch new nodes instead: {ex}");
                    possibleRunningNodes = null;
                }
            }

            ConcurrentQueue<NodeContext> nodeContexts = new();
            ConcurrentQueue<Exception> exceptions = new();
            string lastFailure = null;
            int currentProcessId = EnvironmentUtilities.CurrentProcessId;
            Parallel.For(nextNodeId, nextNodeId + numberOfNodesToCreate, NodeCreationParallelOptions, (nodeId) =>
            {
                try
                {
                    MSBuildEventSource.Log.NodeConnectStart(nodeId);

                    if (nodeReuseRequested && TryReuseAnyFromPossibleRunningNodes(currentProcessId, nodeId))
                    {
                        return;
                    }

                    if (!StartNewNode(nodeId))
                    {
                        // We were unable to reuse or launch a node.
                        CommunicationsUtilities.Trace("FAILED TO CONNECT TO A CHILD NODE");
                    }
                }
                catch (Exception ex)
                {
                    // It will be rethrown as aggregate exception
                    exceptions.Enqueue(ex);
                }
            });
            if (!exceptions.IsEmpty)
            {
                InternalError.Throw(
                    $"Cannot acquire required number of nodes. MSBuildLocation: '{msbuildLocation}', CommandLineArgs: '{commandLineArgs}', NumberOfNodesToCreate: {numberOfNodesToCreate}, NextNodeId: {nextNodeId}.",
                    new AggregateException(exceptions.ToArray()));
            }

            lastConnectionFailure = lastFailure;
            return nodeContexts.ToList();

            bool TryReuseAnyFromPossibleRunningNodes(int currentProcessId, int nodeId)
            {
                while (possibleRunningNodes != null && possibleRunningNodes.TryDequeue(out var nodeToReuse))
                {
                    // Cached up front so that the failure path never has to touch the foreign process again:
                    // reading Process.Id can itself throw once that process is gone.
                    int nodeToReuseId = -1;
                    Stream nodeStream;
                    HandshakeResult result;

                    // Only inspecting and connecting to the candidate is guarded here. A candidate belongs to
                    // another build and may exit, be killed, hit its idle timeout, or refuse a handshake at any
                    // moment, so probing it is inherently racy. Skip such a candidate and keep looking rather than
                    // failing the build; the remaining candidates stay usable and StartNewNode is still available
                    // as the fallback. Everything after a successful connect is deliberately left unguarded: once
                    // CreateNodeContext has registered the node, treating a failure as "candidate unusable" would
                    // launch a replacement node for the same node id on top of the already registered context.
                    try
                    {
                        nodeToReuseId = nodeToReuse.Id;

                        // Use the name we searched for rather than nodeToReuse.ProcessName: the candidate list is a
                        // snapshot, and Process.ProcessName throws InvalidOperationException once the process exits.
                        CommunicationsUtilities.Trace($"Trying to connect to existing process {expectedProcessName} with id {nodeToReuseId} to establish node {nodeId}...");
                        if (nodeToReuseId == currentProcessId)
                        {
                            continue;
                        }

                        // Get the full context of this inspection so that we can always skip this process when we have the same taskhost context
                        string nodeLookupKey = GetProcessesToIgnoreKey(nodeLaunchData.Handshake, nodeToReuseId);
                        if (_processesToIgnore.ContainsKey(nodeLookupKey))
                        {
                            continue;
                        }

                        // We don't need to check this again
                        _processesToIgnore.TryAdd(nodeLookupKey, default);

                        // Attempt to connect to each process in turn.
                        MSBuildEventSource.Log.NodePipeConnectStart(nodeId, nodeToReuseId);
                        nodeStream = TryConnectToProcess(nodeToReuseId, 0 /* poll, don't wait for connections */, nodeLaunchData.Handshake, out result);
                        MSBuildEventSource.Log.NodePipeConnectStop(nodeId, nodeToReuseId, succeeded: nodeStream != null);
                    }
                    catch (Exception ex) when (!ExceptionHandling.IsCriticalException(ex))
                    {
                        CommunicationsUtilities.Trace($"Failed to probe existing process with id {nodeToReuseId} while establishing node {nodeId}, skipping it: {ex}");
                        continue;
                    }

                    if (nodeStream != null)
                    {
                        // Connection successful, use this node.
                        CommunicationsUtilities.Trace($"Successfully connected to existing node {nodeId} which is PID {nodeToReuseId}");
                        string msg = ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("NodeReused", nodeId, nodeToReuseId);
                        _componentHost.LoggingService.LogBuildEvent(new BuildMessageEventArgs(msg, null, null, MessageImportance.Low)
                        {
                            BuildEventContext = new BuildEventContext(nodeId, BuildEventContext.InvalidTargetId, BuildEventContext.InvalidProjectContextId, BuildEventContext.InvalidTaskId)
                        });

                        CreateNodeContext(nodeId, nodeToReuse, nodeStream, result.NegotiatedPacketVersion);
                        MSBuildEventSource.Log.NodeConnectStop(nodeId, nodeToReuseId, isReused: true);
                        return true;
                    }
                }

                return false;
            }

            // Create a new node process.
            bool StartNewNode(int nodeId)
            {
                CommunicationsUtilities.Trace("Could not connect to existing process, now creating a process...");

                // We try this in a loop because it is possible that there is another MSBuild multiproc
                // host process running somewhere which is also trying to create nodes right now. It might
                // find our newly created node and connect to it before we get a chance.
                int retries = NodeCreationRetries;
                string nodeFailure = null;
                while (retries-- > 0)
                {
#if FEATURE_NET35_TASKHOST
                    // We will also check to see if .NET 3.5 is installed in the case where we need to launch a CLR2 OOP TaskHost.
                    // Failure to detect this has been known to stall builds when Windows pops up a related dialog.
                    // It's also a waste of time when we attempt several times to launch multiple MSBuildTaskHost.exe (CLR2 TaskHost)
                    // nodes because we should never be able to connect in this case.
                    string taskHostNameForClr2TaskHost = Path.GetFileNameWithoutExtension(NodeProviderOutOfProcTaskHost.TaskHostNameForClr2TaskHost);
                    if (Path.GetFileNameWithoutExtension(msbuildLocation).Equals(taskHostNameForClr2TaskHost, StringComparison.OrdinalIgnoreCase))
                    {
                        if (FrameworkLocationHelper.GetPathToDotNetFrameworkV35(DotNetFrameworkArchitecture.Current) == null)
                        {
                            CommunicationsUtilities.Trace($"Failed to launch node from {msbuildLocation}. The required .NET Framework v3.5 is not installed or enabled. CommandLine: {commandLineArgs}");

                            string nodeFailedToLaunchError = ResourceUtilities.GetResourceString("TaskHostNodeFailedToLaunchErrorCodeNet35NotInstalled");
                            throw new NodeFailedToLaunchException(null, nodeFailedToLaunchError);
                        }
                    }
#endif
                    // Create the node process
                    INodeLauncher nodeLauncher = (INodeLauncher)_componentHost.GetComponent(BuildComponentType.NodeLauncher);
                    NodeLaunchData launchData = new(msbuildLocation, commandLineArgs, nodeLaunchData.Handshake, nodeLaunchData.EnvironmentOverrides);
                    MSBuildEventSource.Log.NodeLaunchStart(nodeId);
                    Process msbuildProcess = nodeLauncher.Start(launchData, nodeId);
                    MSBuildEventSource.Log.NodeLaunchStop(nodeId, msbuildProcess.Id);

                    _processesToIgnore.TryAdd(GetProcessesToIgnoreKey(nodeLaunchData.Handshake, msbuildProcess.Id), default);

                    // Note, when running under IMAGEFILEEXECUTIONOPTIONS registry key to debug, the process ID
                    // gotten back from CreateProcess is that of the debugger, which causes this to try to connect
                    // to the debugger process. Instead, use MSBUILDDEBUGONSTART=1

                    // Now try to connect to it.
                    bool isWave18_15Enabled = ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15);
                    MSBuildEventSource.Log.NodePipeConnectStart(nodeId, msbuildProcess.Id);
                    Stream nodeStream = TryConnectToProcess(
                        msbuildProcess.Id,
                        TimeoutForNewNodeCreation,
                        nodeLaunchData.Handshake,
                        out HandshakeResult result,
                        isWave18_15Enabled ? msbuildProcess : null);
                    MSBuildEventSource.Log.NodePipeConnectStop(nodeId, msbuildProcess.Id, succeeded: nodeStream != null);
                    if (nodeStream != null)
                    {
                        // Connection successful, use this node.
                        CommunicationsUtilities.Trace($"Successfully connected to created node {nodeId} which is PID {msbuildProcess.Id}");

                        CreateNodeContext(nodeId, msbuildProcess, nodeStream, result.NegotiatedPacketVersion);
                        MSBuildEventSource.Log.NodeConnectStop(nodeId, msbuildProcess.Id, isReused: false);
                        return true;
                    }

                    string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(msbuildProcess.Id);
                    string errorMessage = result.ErrorMessage?.TrimEnd();
                    bool isDeterministicHandshakeFailure = isWave18_15Enabled
                        && result.Status is HandshakeStatus.VersionMismatch
                            or HandshakeStatus.OldMSBuild
                            or HandshakeStatus.EndiannessMismatch;

                    try
                    {
                        if (msbuildProcess.HasExited)
                        {
                            int? exitCode = null;
                            try
                            {
                                exitCode = msbuildProcess.ExitCode;
                            }
                            catch (InvalidOperationException)
                            {
                                // This case is common on Windows where we called CreateProcess and the Process object
                                // can't get the exit code.
                            }

                            CommunicationsUtilities.Trace($"Could not connect to node with PID {msbuildProcess.Id}; it has exited with exit code {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}. This can indicate a crash at startup");
                            nodeFailure = exitCode is null
                                ? ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("NodeConnectionFailed", msbuildProcess.Id, pipeName, errorMessage)
                                : ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("NodeConnectionFailedProcessExited", msbuildProcess.Id, pipeName, errorMessage, exitCode.Value);
                        }
                        else if (isWave18_15Enabled && !nodeReuseRequested)
                        {
                            // We just launched this non-reusable process and failed to connect to it (so no other build
                            // can reuse this node). Terminate it so it does not linger for NodeConnectionTimeout and
                            // hold inherited stdout/stderr handles open.
                            CommunicationsUtilities.Trace($"Could not connect to node with PID {msbuildProcess.Id} (status: {result.Status}); terminating orphaned child process.");
                            try
                            {
                                msbuildProcess.Kill();
                            }
                            catch (Exception ex) when (!ExceptionHandling.IsCriticalException(ex))
                            {
                                CommunicationsUtilities.Trace($"Failed to terminate orphaned node with PID {msbuildProcess.Id}: {ex.Message}");
                            }

                            nodeFailure = ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("NodeConnectionFailed", msbuildProcess.Id, pipeName, errorMessage);
                        }
                        else
                        {
                            // With node reuse enabled (or Wave18_15 disabled), a still-running child may have been
                            // acquired by a compatible parallel build; leave it alive.
                            CommunicationsUtilities.Trace($"Could not connect to node with PID {msbuildProcess.Id} (status: {result.Status}); it is still running. This can occur when two multiprocess builds run in parallel and the other one 'stole' this node");
                            nodeFailure = ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("NodeConnectionFailed", msbuildProcess.Id, pipeName, errorMessage);
                        }
                    }
                    finally
                    {
                        msbuildProcess.Dispose();
                    }

                    if (isDeterministicHandshakeFailure)
                    {
                        break;
                    }
                }

                Interlocked.Exchange(ref lastFailure, nodeFailure);
                return false;
            }

            void CreateNodeContext(int nodeId, Process nodeToReuse, Stream nodeStream, byte negotiatedVersion)
            {
                HandshakeOptions handshakeOptions = nodeLaunchData.Handshake.HandshakeOptions;
                NodeContext nodeContext = new(nodeId, nodeToReuse, nodeStream, factory, terminateNode, negotiatedVersion, handshakeOptions, DoesConnectionPersistAcrossBuilds(handshakeOptions, negotiatedVersion));
                nodeContexts.Enqueue(nodeContext);
                createNode(nodeContext);
            }
        }

        /// <summary>
        /// Whether a node launched with these handshake options stays connected to this process after
        /// one of its builds completes, so that this process can use it again for the next one. Such
        /// a node resets in place rather than disconnecting, and more packets follow on its
        /// connection afterwards.
        /// False by default: a node disconnects at the end of a build and, if reusable, waits on its
        /// pipe for some other process to claim it.
        /// </summary>
        protected virtual bool DoesConnectionPersistAcrossBuilds(HandshakeOptions handshakeOptions, byte negotiatedVersion) => false;

        /// <summary>
        /// Finds processes that could be reusable MSBuild nodes.
        /// </summary>
        /// <param name="msbuildLocation">The location of the MSBuild executable used to derive the expected process name. </param>
        /// <param name="expectedNodeMode">The NodeMode to filter for, or null to include all.</param>
        /// <returns>
        /// Item 1 is a descriptive name of the processes being searched for.
        /// Item 2 is the list of matching processes, sorted by ID.
        /// </returns>
        private (string expectedProcessName, IList<Process> nodeProcesses) GetPossibleRunningNodes(
            string msbuildLocation = null,
            NodeMode? expectedNodeMode = null)
        {
            string[] processNamesToSearch = ResolveProcessNamesToSearch(
                msbuildLocation,
                _componentHost?.BuildParameters?.NodeExeLocation);

            Assumed.Positive(processNamesToSearch.Length, "Expected at least one process name to search for.");
            string expectedProcessName = processNamesToSearch.Length == 1
                ? processNamesToSearch[0]
                : string.Join(", ", processNamesToSearch);

            // Enumerate all candidate processes matching any of the target names.
            List<Process> processes = new();
            foreach (string name in processNamesToSearch)
            {
                try
                {
                    processes.AddRange(Process.GetProcessesByName(name));
                }
                catch
                {
                    // Process enumeration can fail due to permissions or transient OS errors.
                }
            }

            bool shouldFilterByNodeMode = expectedNodeMode.HasValue && ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_5);
            if (shouldFilterByNodeMode)
            {
                return (expectedProcessName, FilterProcessesByNodeMode(processes, expectedNodeMode.Value, expectedProcessName));
            }

            processes.Sort(static (left, right) => left.Id.CompareTo(right.Id));

            return (expectedProcessName, processes);
        }

        /// <summary>
        /// Returns the candidate process names to search for when locating worker nodes.
        /// On the reuse path (<paramref name="msbuildLocation"/> non-null) returns the single name
        /// that location would produce. On the shutdown path (<paramref name="msbuildLocation"/> null)
        /// derives the name from <paramref name="configuredNodeExeLocation"/> or the current MSBuild
        /// path — mirroring <see cref="GetNodes"/> — and adds the alternate host as a defensive
        /// fallback for idle nodes started by an earlier build under a different host kind.
        /// <paramref name="configuredNodeExeLocation"/> is a parameter (rather than instance state)
        /// so the resolver can be unit-tested in isolation.
        /// </summary>
        internal static string[] ResolveProcessNamesToSearch(string msbuildLocation, string configuredNodeExeLocation)
        {
            if (msbuildLocation != null)
            {
                return [GetProcessNameForLocation(msbuildLocation)];
            }

            string wouldLaunchPath = !string.IsNullOrEmpty(configuredNodeExeLocation)
                ? configuredNodeExeLocation
                : BuildEnvironmentHelper.Instance.CurrentMSBuildExePath;

#if RUNTIME_TYPE_NETCORE
            wouldLaunchPath = RemapAppHostToManagedDllIfHostedByDotnet(wouldLaunchPath);
#endif

            string primary = !string.IsNullOrEmpty(wouldLaunchPath)
                ? GetProcessNameForLocation(wouldLaunchPath)
                : (Path.GetFileNameWithoutExtension(CurrentHost.GetCurrentHost()) ?? Constants.MSBuildAppName);

            string alternate = string.Equals(primary, Constants.MSBuildAppName, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(CurrentHost.GetCurrentHost())
                : Constants.MSBuildAppName;

            return string.IsNullOrEmpty(alternate) || string.Equals(primary, alternate, StringComparison.OrdinalIgnoreCase)
                ? [primary]
                : [primary, alternate];

            // AppHost path -> "MSBuild"; managed DLL path -> current host name (e.g. "dotnet").
            static string GetProcessNameForLocation(string location)
            {
                bool isAppHost = Path.GetFileName(location)
                    .Equals(Constants.MSBuildExecutableName, StringComparison.OrdinalIgnoreCase);

                return Path.GetFileNameWithoutExtension(
                    isAppHost ? location : (CurrentHost.GetCurrentHost() ?? location));
            }
        }

#if RUNTIME_TYPE_NETCORE
        /// <summary>
        /// When the current process is <c>dotnet</c> and <paramref name="msbuildLocation"/> points
        /// at the MSBuild AppHost, returns the sibling <c>MSBuild.dll</c> (so workers launch via
        /// <c>dotnet MSBuild.dll</c> instead of the AppHost). Otherwise returns the input
        /// unchanged. Shared by <see cref="GetNodes"/> and <see cref="ResolveProcessNamesToSearch"/>.
        /// </summary>
        /// <remarks>
        /// This is a point-in-time workaround, not a permanent design choice. The AppHost was
        /// disabled for worker nodes by https://github.com/dotnet/msbuild/pull/13452 because it
        /// caused a NuGet restore performance regression (devdiv2857570). Once that regression is
        /// understood and resolved, worker nodes should launch via the AppHost again and this
        /// remap (along with its callers) should be removed. Tracked by
        /// https://github.com/dotnet/msbuild/issues/13464.
        /// </remarks>
        private static string RemapAppHostToManagedDllIfHostedByDotnet(string msbuildLocation)
        {
            if (string.IsNullOrEmpty(msbuildLocation)
                || !Path.GetFileName(msbuildLocation).Equals(Constants.MSBuildExecutableName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(EnvironmentUtilities.ProcessPath), Constants.DotnetProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return msbuildLocation;
            }

            string dllPath = Path.Combine(Path.GetDirectoryName(msbuildLocation), Constants.MSBuildAssemblyName);
            return File.Exists(dllPath) ? dllPath : msbuildLocation;
        }
#endif

        /// <summary>
        /// Filters candidate processes whose command-line NodeMode argument matches the expected value.
        /// Processes whose command line cannot be retrieved (unsupported platform) are included
        /// unconditionally to preserve node reuse on those platforms.
        /// </summary>
        private static IList<Process> FilterProcessesByNodeMode(List<Process> processes, NodeMode expectedNodeMode, string expectedProcessName)
        {
            CommunicationsUtilities.Trace($"Filtering {processes.Count} candidate processes by NodeMode {expectedNodeMode} for process name '{expectedProcessName}'");

            List<Process> filtered = new(capacity: processes.Count);

            foreach (Process process in processes)
            {
                try
                {
                    if (!process.TryGetCommandLine(out string commandLine))
                    {
                        CommunicationsUtilities.Trace($"Skipping process {process.Id} - unable to retrieve command line");
                        continue;
                    }

                    if (commandLine is null)
                    {
                        // Command-line retrieval is not supported on this platform.
                        // Include the process so that node reuse is not silently broken.
                        CommunicationsUtilities.Trace($"Including process {process.Id} - command line retrieval not supported on this platform");
                        filtered.Add(process);
                        continue;
                    }

                    NodeMode? processNodeMode = NodeModeHelper.ExtractFromCommandLine(commandLine);
                    if (processNodeMode.HasValue && processNodeMode.Value == expectedNodeMode)
                    {
                        CommunicationsUtilities.Trace($"Including process {process.Id} with matching NodeMode {processNodeMode.Value}");
                        filtered.Add(process);
                    }
                    else
                    {
                        CommunicationsUtilities.Trace(
                            $"Skipping process {process.Id} - NodeMode mismatch. Expected: {expectedNodeMode}, Found: {processNodeMode?.ToString() ?? "<null>"}. Command line: {commandLine}");
                    }
                }
                catch (Exception ex)
                {
                    CommunicationsUtilities.Trace($"Skipping process {process.Id} - error retrieving command line: {ex.Message}");
                }
            }

            filtered.Sort(static (left, right) => left.Id.CompareTo(right.Id));

            CommunicationsUtilities.Trace($"Filtered to {filtered.Count} processes matching NodeMode {expectedNodeMode}");

            return filtered;
        }

        /// <summary>
        /// Generate a string from task host context and the remote process to be used as key to lookup processes we have already
        /// attempted to connect to or are already connected to
        /// </summary>
        private string GetProcessesToIgnoreKey(Handshake hostHandshake, int nodeProcessId) =>
#if NET
            string.Create(CultureInfo.InvariantCulture, $"{hostHandshake}|{nodeProcessId}");
#else
            $"{hostHandshake}|{nodeProcessId.ToString(CultureInfo.InvariantCulture)}";
#endif

        /// <summary>
        /// Determines which nodes should be reused based on system-wide node count to avoid over-provisioning.
        /// </summary>
        /// <param name="nodeCount">The number of nodes in this MSBuild instance</param>
        /// <param name="enableReuse">Whether reuse is enabled at all</param>
        /// <returns>Array indicating which nodes should be reused (true) or terminated (false)</returns>
        protected virtual bool[] DetermineNodesForReuse(int nodeCount, bool enableReuse)
        {
            bool[] shouldReuse = new bool[nodeCount];

            // If reuse is disabled, no nodes should be reused
            if (!enableReuse)
            {
                return shouldReuse; // All false
            }

            // Get threshold for this node type
            int maxNodesToKeep = GetNodeReuseThreshold();

            // If threshold is 0, terminate all nodes in this instance
            if (maxNodesToKeep == 0)
            {
                CommunicationsUtilities.Trace($"Node reuse threshold is 0, terminating all {nodeCount} nodes");
                return shouldReuse; // All false
            }

            // Count system-wide active nodes of the same type
            int systemWideNodeCount = CountSystemWideActiveNodes();

            CommunicationsUtilities.Trace($"System-wide node count: {systemWideNodeCount}, threshold: {maxNodesToKeep}, this instance has: {nodeCount} nodes");

            // If we're already under the threshold system-wide, keep all our nodes
            if (systemWideNodeCount <= maxNodesToKeep)
            {
                for (int i = 0; i < nodeCount; i++)
                {
                    shouldReuse[i] = true;
                }
                return shouldReuse;
            }

            // We're over-provisioned. Determine how many of our nodes to keep.
            // Strategy: Keep nodes up to the threshold, terminate the rest.
            // This instance's contribution is limited to help reach the threshold.
            int nodesToKeepInThisInstance = Math.Max(0, maxNodesToKeep - (systemWideNodeCount - nodeCount));

            CommunicationsUtilities.Trace($"Keeping {nodesToKeepInThisInstance} of {nodeCount} nodes in this instance to help meet threshold of {maxNodesToKeep}");

            // Mark the first N nodes for reuse
            for (int i = 0; i < Math.Min(nodesToKeepInThisInstance, nodeCount); i++)
            {
                shouldReuse[i] = true;
            }

            return shouldReuse;
        }

        /// <summary>
        /// Gets the maximum number of nodes of this type that should remain active system-wide.
        /// </summary>
        /// <returns>The threshold for node reuse</returns>
        protected virtual int GetNodeReuseThreshold()
        {
            // Default for worker nodes: 1.5 * NUM_PROCS - aka if there are more nodes than 1 build would create
            return Math.Max(1, (3 * NativeMethodsShared.GetLogicalCoreCount()) / 2);
        }

        /// <summary>
        /// Counts the number of active MSBuild node processes of the same type system-wide.
        /// Uses improved node detection logic to filter by NodeMode and handle dotnet processes.
        /// </summary>
        /// <returns>The count of active node processes</returns>
        protected virtual int CountSystemWideActiveNodes()
            => CountActiveNodesWithMode(NodeMode.OutOfProcNode);

        /// <summary>
        /// Counts the number of active MSBuild processes running with the specified <see cref="NodeMode"/>.
        /// Includes the current process in the count if it matches.
        /// Used by out-of-proc nodes (e.g., server node) to detect over-provisioning at build completion.
        /// </summary>
        /// <param name="nodeMode">The node mode to filter for.</param>
        /// <returns>The number of matching processes, or 0 if enumeration fails or the feature wave is disabled.</returns>
        internal static int CountActiveNodesWithMode(NodeMode nodeMode)
        {
            try
            {
                (_, IList<Process> nodeProcesses) = GetPossibleRunningNodes(nodeMode);
                int count = nodeProcesses.Count;
                foreach (var process in nodeProcesses)
                {
                    process?.Dispose();
                }
                return count;
            }
            catch (Exception ex)
            {
                CommunicationsUtilities.Trace($"Error counting system-wide nodes with mode {nodeMode}: {ex.Message}");
                return 0;
            }
        }

        private static (string expectedProcessName, IList<Process> nodeProcesses) GetPossibleRunningNodes(NodeMode? expectedNodeMode)
        {
            var expectedProcessName = Constants.MSBuildAppName;

            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(expectedProcessName);
            }
            catch
            {
                return (expectedProcessName, Array.Empty<Process>());
            }

            if (expectedNodeMode.HasValue && ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_5))
            {
                List<Process> filteredProcesses = [];

                foreach (var process in processes)
                {
                    try
                    {
                        if (!process.TryGetCommandLine(out string commandLine))
                        {
                            continue;
                        }

                        if (commandLine is null)
                        {
                            filteredProcesses.Add(process);
                            continue;
                        }

                        NodeMode? processNodeMode = NodeModeHelper.ExtractFromCommandLine(commandLine);
                        if (processNodeMode.HasValue && processNodeMode.Value == expectedNodeMode.Value)
                        {
                            filteredProcesses.Add(process);
                        }
                    }
                    catch
                    {
                        continue;
                    }
                }

                filteredProcesses.Sort((left, right) => left.Id.CompareTo(right.Id));
                return (expectedProcessName, filteredProcesses);
            }

            Array.Sort(processes, (left, right) => left.Id.CompareTo(right.Id));
            return (expectedProcessName, processes);
        }

#if !FEATURE_PIPEOPTIONS_CURRENTUSERONLY
        // This code needs to be in a separate method so that we don't try (and fail) to load the Windows-only APIs when JIT-ing the code
        //  on non-Windows operating systems
        private static void ValidateRemotePipeSecurityOnWindows(NamedPipeClientStream nodeStream)
        {
            SecurityIdentifier identifier = s_currentWindowsIdentity.Owner;
            PipeSecurity remoteSecurity = nodeStream.GetAccessControl();
            IdentityReference remoteOwner = remoteSecurity.GetOwner(typeof(SecurityIdentifier));
            if (remoteOwner != identifier)
            {
                CommunicationsUtilities.Trace($"The remote pipe owner {remoteOwner.Value} does not match {identifier.Value}");
                throw new UnauthorizedAccessException();
            }
        }
#endif

        /// <summary>
        /// Gets the time to wait for a new node from MSBUILDNODECREATIONTIMEOUT, in milliseconds. Raising it helps
        /// when nodes start slowly, e.g. when the build runs at a lower priority on a busy machine. Values that are
        /// not positive are ignored: 0 would fail every launch, -1 would wait forever for a node that crashed at
        /// startup, and other negative values are not valid timeouts.
        /// </summary>
        private static int GetTimeoutForNewNodeCreationFromEnvironment()
        {
            int timeout = EnvironmentUtilities.GetValueAsInt32OrDefault("MSBUILDNODECREATIONTIMEOUT", DefaultTimeoutForNewNodeCreation);
            return timeout > 0 ? timeout : DefaultTimeoutForNewNodeCreation;
        }

        /// <summary>
        /// Attempts to connect to the specified process.
        /// </summary>
        private Stream TryConnectToProcess(int nodeProcessId, int timeout, Handshake handshake, out HandshakeResult result, Process nodeProcess = null)
        {
            // Try and connect to the process.
            string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(nodeProcessId);

            using CancellationTokenSource processExitCts = nodeProcess is not null ? new CancellationTokenSource() : null;
            EventHandler exitedHandler = null;
            if (nodeProcess is not null)
            {
                exitedHandler = (_, _) =>
                {
                    try
                    {
                        processExitCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Connection attempt already finished and disposed processExitCts.
                    }
                };

                try
                {
                    if (nodeProcess.HasExited)
                    {
                        processExitCts.Cancel();
                    }
                    else
                    {
                        nodeProcess.EnableRaisingEvents = true;
                        nodeProcess.Exited += exitedHandler;
                        if (nodeProcess.HasExited)
                        {
                            processExitCts.Cancel();
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                    // On Windows, NodeLauncher returns Process.GetProcessById(pid) after closing the native
                    // creation handles. If the child exits before EnableRaisingEvents acquires a handle,
                    // it can throw InvalidOperationException — cancel immediately rather than waiting for timeout.
                    processExitCts.Cancel();
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Access may be denied or unsupported; fall back to normal timeout.
                }
            }

#pragma warning disable SA1111, SA1009 // Closing parenthesis should be on line of last parameter
            NamedPipeClientStream nodeStream = new NamedPipeClientStream(
                serverName: ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous
#if FEATURE_PIPEOPTIONS_CURRENTUSERONLY
                | PipeOptions.CurrentUserOnly
#endif
            );
#pragma warning restore SA1111, SA1009 // Closing parenthesis should be on line of last parameter
            CommunicationsUtilities.Trace($"Attempting connect to PID {nodeProcessId} with pipe {pipeName} with timeout {timeout} ms");

            try
            {
                if (TryConnectToPipeStream(nodeStream, pipeName, handshake, timeout, out result, processExitCts?.Token ?? CancellationToken.None))
                {
                    NamedPipeClientStream connectedStream = nodeStream;
                    nodeStream = null;
                    return connectedStream;
                }
                else
                {
                    CommunicationsUtilities.Trace($"Failed to connect to pipe {pipeName}. {result.ErrorMessage.TrimEnd()}");
                    return null;
                }
            }
            catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
            {
                // Can be:
                // UnauthorizedAccessException -- Couldn't connect, might not be a node.
                // IOException -- Couldn't connect, already in use.
                // TimeoutException -- Couldn't connect, might not be a node.
                // InvalidOperationException – Couldn’t connect, probably a different build
                // OperationCanceledException -- Newly launched child process exited before opening the pipe.
                CommunicationsUtilities.Trace($"Failed to connect to pipe {pipeName}. {e.Message.TrimEnd()}");
                string failureMessage = e is OperationCanceledException && processExitCts?.IsCancellationRequested == true
                    ? new TimeoutException().Message
                    : e.Message;
                result = HandshakeResult.Failure(HandshakeStatus.Undefined, failureMessage);
            }
            finally
            {
                // If we don't close any stream on failure, we might hang up the child.
                nodeStream?.Dispose();

                if (nodeProcess is not null && exitedHandler is not null)
                {
                    try
                    {
                        nodeProcess.Exited -= exitedHandler;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Connect to named pipe stream and ensure validate handshake and security.
        /// </summary>
        /// <remarks>
        /// Reused by MSBuild server client <see cref="Microsoft.Build.Server.MSBuildClient"/>.
        /// </remarks>
        internal static bool TryConnectToPipeStream(NamedPipeClientStream nodeStream, string pipeName, Handshake handshake, int timeout, out HandshakeResult result, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.CanBeCanceled)
            {
                nodeStream.ConnectAsync(timeout, cancellationToken).GetAwaiter().GetResult();
            }
            else
            {
                nodeStream.Connect(timeout);
            }

#if !FEATURE_PIPEOPTIONS_CURRENTUSERONLY
            if (NativeMethodsShared.IsWindows)
            {
                // Verify that the owner of the pipe is us.  This prevents a security hole where a remote node has
                // been faked up with ACLs that would let us attach to it.  It could then issue fake build requests back to
                // us, potentially causing us to execute builds that do harmful or unexpected things.  The pipe owner can
                // only be set to the user's own SID by a normal, unprivileged process.  The conditions where a faked up
                // remote node could set the owner to something else would also let it change owners on other objects, so
                // this would be a security flaw upstream of us.
                ValidateRemotePipeSecurityOnWindows(nodeStream);
            }
#endif

            HandshakeComponents handshakeComponents = handshake.RetrieveHandshakeComponents();
            foreach (var component in handshakeComponents.EnumerateComponents())
            {
                CommunicationsUtilities.Trace($"Writing handshake part {component.Key} ({component.Value}) to pipe {pipeName}");
                nodeStream.WriteIntForHandshake(component.Value);
            }

            // This indicates that we have finished all the parts of our handshake; hopefully the endpoint has as well.
            nodeStream.WriteEndOfHandshakeSignal();

            CommunicationsUtilities.Trace($"Reading handshake from pipe {pipeName}");

            if (nodeStream.TryReadEndOfHandshakeSignal(
                true,
#if NETCOREAPP2_1_OR_GREATER
                timeout,
#endif
                out HandshakeResult innerResult))
            {
                // We got a connection.
                CommunicationsUtilities.Trace($"Successfully connected to pipe {pipeName}...!");
                result = HandshakeResult.Success(0, innerResult.NegotiatedPacketVersion);
                return true;
            }
            else
            {
                result = innerResult;
                return false;
            }
        }

        /// <summary>
        /// Class which wraps up the communications infrastructure for a given node.
        /// </summary>
        internal sealed class NodeContext
        {
            private enum ExitPacketState
            {
                None,
                ExitPacketQueued,
                ExitPacketSent
            }

            // The pipe(s) used to communicate with the node.
            private readonly Stream _pipeStream;

#if !FEATURE_APM
            /// <summary>
            /// Stream used for async packet reads.
            /// </summary>
            private readonly Stream _readStream;
#endif

            /// <summary>
            /// The factory used to create packets from data read off the pipe.
            /// </summary>
            private readonly INodePacketFactory _packetFactory;

            /// <summary>
            /// The node id assigned by the node provider.
            /// </summary>
            private readonly int _nodeId;

            /// <summary>
            /// The node process.
            /// </summary>
            private readonly Process _process;

            internal Process Process { get { return _process; } }

            /// <summary>
            /// An array used to store the header byte for each packet when read.
            /// </summary>
            private readonly byte[] _headerByte;

            /// <summary>
            /// Handshake options used to connect to the node.
            /// </summary>
            private HandshakeOptions _handshakeOptions;

            /// <summary>
            /// A buffer typically big enough to handle a packet body.
            /// We use this as a convenient way to manage and cache a byte[] that's resized
            /// automatically to fit our payload.
            /// </summary>
            private readonly MemoryStream _readBufferMemoryStream;

            /// <summary>
            /// A reusable buffer for writing packets.
            /// </summary>
            private readonly MemoryStream _writeBufferMemoryStream;

            private readonly ITranslator _readTranslator;

            private readonly ITranslator _writeTranslator;

#if FEATURE_APM
            // cached delegates for pipe stream read callbacks
            private readonly AsyncCallback _headerReadCompleteCallback;
            private readonly AsyncCallback _bodyReadCompleteCallback;
#endif

            /// <summary>
            /// A queue used for enqueuing packets to write to the stream asynchronously.
            /// </summary>
            private readonly ConcurrentQueue<INodePacket> _packetWriteQueue;

            /// <summary>
            /// Delegate called when the context terminates.
            /// </summary>
            private readonly NodeContextTerminateDelegate _terminateDelegate;

            /// <summary>
            /// A dedicated thread to consume enqueued packets.
            /// </summary>
            private readonly Thread _drainPacketQueueThread;

            /// <summary>
            /// Used to signal the consuming thread that a packet has been enqueued;
            /// </summary>
            private readonly AutoResetEvent _packetEnqueued;
            private bool _sendCompleted;
            private int _closed;

            /// <summary>
            /// Used to signal that the exit packet has been sent and we no longer need to wait for the queue to drain.
            /// </summary>
            private readonly CancellationTokenSource _packetQueueDrainDelayCancellation;

            /// <summary>
            /// Tracks the state of the packet sent to terminate the node.
            /// </summary>
            private ExitPacketState _exitPacketState;

            /// <summary>
            /// The minimum packet version supported by both the host and the node.
            /// </summary>
            private readonly byte _negotiatedPacketVersion;

            /// <summary>
            /// A snapshot of the build process environment most recently sent in full to this task-host connection.
            /// Used to avoid re-transmitting the (invariant) environment in every <see cref="TaskHostConfiguration"/>:
            /// when an outgoing configuration's environment matches this baseline it is sent as
            /// <see cref="InvariantPayloadTransferMode.Identical"/> instead.
            /// </summary>
            private Dictionary<string, string> _forwardEnvironmentBaseline;

            /// <summary>
            /// A snapshot of the global properties most recently sent in full to this task-host connection.
            /// Used to avoid re-transmitting the (largely invariant) global properties in every
            /// <see cref="TaskHostConfiguration"/>: when an outgoing configuration's global properties match this
            /// baseline they are sent as <see cref="InvariantPayloadTransferMode.Identical"/> instead. Held as a defensive
            /// copy for robustness and for consistency with <see cref="_forwardEnvironmentBaseline"/>; unlike the
            /// environment, the configuration's global-properties dictionary is freshly allocated per configuration
            /// today, so it is not actually aliased to a mutated-in-place source.
            /// </summary>
            private Dictionary<string, string> _forwardGlobalParametersBaseline;


#if FEATURE_APM
            // used in BodyReadComplete callback to avoid allocations due to passing state through BeginRead
            private int _currentPacketLength;
#endif

            /// <summary>
            /// Constructor.
            /// </summary>
            public NodeContext(
                int nodeId,
                Process process,
                Stream nodePipe,
                INodePacketFactory factory,
                NodeContextTerminateDelegate terminateDelegate,
                byte negotiatedVersion,
                HandshakeOptions handshakeOptions = HandshakeOptions.None,
                bool connectionPersistsAcrossBuilds = false)
            {
                _nodeId = nodeId;
                _connectionPersistsAcrossBuilds = connectionPersistsAcrossBuilds;
                _process = process;
                _pipeStream = nodePipe;
#if !FEATURE_APM
                _readStream = ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_11)
                    ? new BufferedReadStream(nodePipe, 64 * 1024)
                    : nodePipe;
#endif
                _packetFactory = factory;
                _headerByte = new byte[5]; // 1 for the packet type, 4 for the body length
                _readBufferMemoryStream = new MemoryStream();
                _writeBufferMemoryStream = new MemoryStream();
                _readTranslator = BinaryTranslator.GetReadTranslator(_readBufferMemoryStream, InterningBinaryReader.CreateSharedBuffer());
                _writeTranslator = BinaryTranslator.GetWriteTranslator(_writeBufferMemoryStream);
                _terminateDelegate = terminateDelegate;
                _handshakeOptions = handshakeOptions;
                _negotiatedPacketVersion = negotiatedVersion;
#if FEATURE_APM
                _headerReadCompleteCallback = HeaderReadComplete;
                _bodyReadCompleteCallback = BodyReadComplete;
                _currentPacketLength = 0;
#endif

                _packetWriteQueue = new ConcurrentQueue<INodePacket>();
                _packetEnqueued = new AutoResetEvent(false);
                _packetQueueDrainDelayCancellation = new CancellationTokenSource();

                // We select a thread size empirically - for debug builds the minimum possible stack size was too small.
                // The current size is reported to not have the issue.
                _drainPacketQueueThread = new Thread(DrainPacketQueue, 0x30000);
                _drainPacketQueueThread.Name = "DrainPacketQueueThread";
                _drainPacketQueueThread.IsBackground = true;
                _drainPacketQueueThread.Start(this);
            }

            /// <summary>
            /// Id of node.
            /// </summary>
            public int NodeId => _nodeId;

            /// <summary>
            /// Whether this node stays connected after a build completes, so that its owner can use
            /// it again for the next one, instead of disconnecting into the pool of nodes that any
            /// process may claim.
            /// </summary>
            private readonly bool _connectionPersistsAcrossBuilds;

            /// <summary>
            /// Whether this node stays connected after a build completes. Its owner uses this to
            /// tell the nodes that will disconnect from the ones it must retire itself.
            /// </summary>
            public bool ConnectionPersistsAcrossBuilds => _connectionPersistsAcrossBuilds;

            internal byte NegotiatedPacketVersion => _negotiatedPacketVersion;

            internal bool WaitForSendCompletion(int millisecondsTimeout) => _drainPacketQueueThread.Join(millisecondsTimeout);

            /// <summary>
            /// Starts a new asynchronous read operation for this node.
            /// </summary>
            public void BeginAsyncPacketRead()
            {
#if FEATURE_APM
                _pipeStream.BeginRead(_headerByte, 0, _headerByte.Length, _headerReadCompleteCallback, this);
#else
                ThreadPool.QueueUserWorkItem(delegate
                {
                    var ignored = RunPacketReadLoopAsync();
                });
#endif
            }

#if !FEATURE_APM
            public async Task RunPacketReadLoopAsync()
            {
                while (true)
                {
                    try
                    {
                        int totalBytesRead = 0;
                        while (totalBytesRead < _headerByte.Length)
                        {
                            int bytesRead = await _readStream.ReadAsync(_headerByte.AsMemory(totalBytesRead, _headerByte.Length - totalBytesRead), CancellationToken.None).ConfigureAwait(false);
                            if (bytesRead == 0)
                            {
                                break;
                            }

                            totalBytesRead += bytesRead;
                        }

                        if (!ProcessHeaderBytesRead(totalBytesRead))
                        {
                            return;
                        }
                    }
                    catch (IOException e)
                    {
                        CommunicationsUtilities.Trace(_nodeId, $"EXCEPTION in RunPacketReadLoopAsync: {e}");
                        _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                        Close();
                        return;
                    }

                    NodePacketType packetType = (NodePacketType)_headerByte[0];
                    int packetLength = BinaryPrimitives.ReadInt32LittleEndian(new Span<byte>(_headerByte, 1, 4));

                    _readBufferMemoryStream.SetLength(packetLength);
                    byte[] packetData = _readBufferMemoryStream.GetBuffer();

                    try
                    {
                        int totalBytesRead = 0;
                        while (totalBytesRead < packetLength)
                        {
                            int bytesRead = await _readStream.ReadAsync(packetData.AsMemory(totalBytesRead, packetLength - totalBytesRead), CancellationToken.None).ConfigureAwait(false);
                            if (bytesRead == 0)
                            {
                                break;
                            }

                            totalBytesRead += bytesRead;
                        }

                        if (!ProcessBodyBytesRead(totalBytesRead, packetLength, packetType))
                        {
                            return;
                        }
                    }
                    catch (IOException e)
                    {
                        CommunicationsUtilities.Trace(_nodeId, $"EXCEPTION in RunPacketReadLoopAsync (Reading): {e}");
                        _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                        Close();
                        return;
                    }

                    // Read and route the packet.
                    if (!ReadAndRoutePacket(packetType))
                    {
                        return;
                    }

                    if (packetType == NodePacketType.NodeShutdown)
                    {
                        Close();
                        return;
                    }
                }
            }
#endif

            /// <summary>
            /// Sends the specified packet to this node asynchronously.
            /// The method enqueues a task to write the packet and returns
            /// immediately. This is because SendData() is on a hot path
            /// under the primary lock (BuildManager's _syncLock)
            /// and we want to minimize our time there.
            /// </summary>
            /// <param name="packet">The packet to send.</param>
            public void SendData(INodePacket packet)
            {
                lock (_packetWriteQueue)
                {
                    if (_sendCompleted)
                    {
                        CommunicationsUtilities.Trace(_nodeId, $"Ignoring {packet.Type} after the node send queue closed.");
                        return;
                    }

                    if (IsExitPacket(packet))
                    {
                        _exitPacketState = ExitPacketState.ExitPacketQueued;
                    }
                    _packetWriteQueue.Enqueue(packet);
                    _packetEnqueued.Set();
                }
            }

            /// <summary>
            /// Marks an outgoing config <see cref="InvariantPayloadTransferMode.Identical"/> when its
            /// environment matches the connection baseline (leaving the dictionary off the wire); otherwise sends
            /// it in full and updates the baseline. Only <see cref="DrainPacketQueue"/> calls this, in wire order,
            /// and the child applies the same updates in the same order, so the baselines never drift and no
            /// locking is needed.
            /// </summary>
            private void MarkEnvironmentTransferMode(TaskHostConfiguration configuration)
            {
                Dictionary<string, string> environment = configuration.BuildProcessEnvironment;

                if (_forwardEnvironmentBaseline != null && CommunicationsUtilities.AreDictionariesEquivalent(environment, _forwardEnvironmentBaseline))
                {
                    configuration.EnvironmentMode = InvariantPayloadTransferMode.Identical;
                }
                else
                {
                    configuration.EnvironmentMode = InvariantPayloadTransferMode.Full;
                    _forwardEnvironmentBaseline = new Dictionary<string, string>(environment, CommunicationsUtilities.EnvironmentVariableComparer);
                }
            }

            /// <summary>
            /// Marks an outgoing config <see cref="InvariantPayloadTransferMode.Identical"/> when its global properties
            /// match the connection baseline (leaving the dictionary off the wire); otherwise sends them in full and
            /// snapshots them as the new baseline. As in <see cref="MarkEnvironmentTransferMode"/>, only
            /// <see cref="DrainPacketQueue"/> calls this in wire order, so the baselines never drift and no locking
            /// is needed.
            /// </summary>
            private void MarkGlobalParametersTransferMode(TaskHostConfiguration configuration)
            {
                Dictionary<string, string> globalParameters = configuration.GlobalProperties;

                if (_forwardGlobalParametersBaseline != null && CommunicationsUtilities.AreDictionariesEquivalent(globalParameters, _forwardGlobalParametersBaseline))
                {
                    configuration.GlobalParametersMode = InvariantPayloadTransferMode.Identical;
                }
                else
                {
                    configuration.GlobalParametersMode = InvariantPayloadTransferMode.Full;
                    _forwardGlobalParametersBaseline = globalParameters == null
                        ? null
                        : new Dictionary<string, string>(globalParameters, StringComparer.OrdinalIgnoreCase);
                }
            }

            /// <summary>
            /// We use a dedicated thread to avoid blocking a threadpool thread.
            /// </summary>
            /// <remarks>Usually there'll be a single packet in the queue, but sometimes
            /// a burst of SendData comes in, with 10-20 packets scheduled.</remarks>
            private void DrainPacketQueue(object state)
            {
                try
                {
                    DrainPacketQueueCore(state);
                }
                finally
                {
                    lock (_packetWriteQueue)
                    {
                        _sendCompleted = true;
                        _packetEnqueued.Dispose();
                        while (_packetWriteQueue.TryDequeue(out _))
                        {
                        }
                    }

                    _writeBufferMemoryStream.Dispose();
                }
            }

            private void DrainPacketQueueCore(object state)
            {
                NodeContext context = (NodeContext)state;
                MemoryStream writeStream = context._writeBufferMemoryStream;
                Stream serverToClientStream = context._pipeStream;

                while (true)
                {
                    context._packetEnqueued.WaitOne();
                    if (Volatile.Read(ref _closed) != 0)
                    {
                        return;
                    }

                    while (context._packetWriteQueue.TryDequeue(out INodePacket packet))
                    {
                        // clear the buffer but keep the underlying capacity to avoid reallocations
                        writeStream.SetLength(0);

                        ITranslator writeTranslator = context._writeTranslator;
                        try
                        {
                            NodePacketType packetType = packet.Type;

                            // Write packet type with extended header.
                            // On the receiving side we will check if the extended header is present before making an attempt to read the packet version.
                            bool extendedHeaderCreated = NodePacketTypeExtensions.TryCreateExtendedHeaderType(_handshakeOptions, packetType, out byte rawPacketType, _negotiatedPacketVersion);
                            writeStream.WriteByte(rawPacketType);

                            // Pad for the packet length
                            WriteInt32(writeStream, 0);

                            if (extendedHeaderCreated)
                            {
                                // Write extended header with version BEFORE writing packet data
                                NodePacketTypeExtensions.WriteVersion(writeStream, context._negotiatedPacketVersion);
                                writeTranslator.NegotiatedPacketVersion = context._negotiatedPacketVersion;
                            }
                            else if (!Handshake.IsHandshakeOptionEnabled(_handshakeOptions, HandshakeOptions.CLR2))
                            {
                                // CLR4 task hosts: set version to 0 to enable version-dependent fields.
                                // CLR2 task hosts: leave as null (default) to skip version-dependent fields.
                                writeTranslator.NegotiatedPacketVersion = 0;
                            }

                            // When the negotiated wire format supports it, send the (invariant) build process
                            // environment and global properties only when they changed; otherwise mark them
                            // as unchanged on the wire.
                            if (packet is TaskHostConfiguration taskHostConfiguration && writeTranslator.NegotiatedPacketVersion >= NodePacketTypeExtensions.EnvironmentDeltaMinVersion)
                            {
                                context.MarkEnvironmentTransferMode(taskHostConfiguration);
                                context.MarkGlobalParametersTransferMode(taskHostConfiguration);
                            }

                            packet.Translate(writeTranslator);

                            int writeStreamLength = (int)writeStream.Position;

                            // Now plug in the real packet length
                            writeStream.Position = 1;
                            WriteInt32(writeStream, writeStreamLength - 5);

                            byte[] writeStreamBuffer = writeStream.GetBuffer();

                            for (int i = 0; i < writeStreamLength; i += MaxPacketWriteSize)
                            {
                                int lengthToWrite = Math.Min(writeStreamLength - i, MaxPacketWriteSize);

                                serverToClientStream.Write(writeStreamBuffer, i, lengthToWrite);
                            }
                        }
                        catch (IOException e)
                        {
                            // Do nothing here because any exception will be caught by the async read handler
                            CommunicationsUtilities.Trace(context._nodeId, $"EXCEPTION in SendData: {e}");
                        }
                        catch (ObjectDisposedException) // This happens if a child dies unexpectedly
                        {
                            // Do nothing here because any exception will be caught by the async read handler
                        }

                        // Once the NodeBuildComplete packet has been dequeued, the node is shutting down and no
                        // further packets will be enqueued, so the drain thread must terminate. This has to run even
                        // when writing the packet above threw (e.g. the child already exited and the pipe was
                        // disposed); otherwise the thread loops back to WaitOne() and blocks forever, leaking the
                        // thread and the NodeContext it captures. In a long-lived host like Visual Studio these
                        // leaked threads accumulate across builds.
                        //
                        // A node that stays connected is the exception: its owner sends it more packets after this
                        // one, so the drain thread has to keep running.
                        if (packet is NodeBuildComplete buildComplete &&
                            !(_connectionPersistsAcrossBuilds && buildComplete.PrepareForReuse))
                        {
                            if (IsExitPacket(packet))
                            {
                                context._exitPacketState = ExitPacketState.ExitPacketSent;
                                try
                                {
                                    context._packetQueueDrainDelayCancellation.Cancel();
                                }
                                catch (ObjectDisposedException)
                                {
                                }
                            }

                            return;
                        }
                    }
                }
            }

            private static bool IsExitPacket(INodePacket packet)
            {
                return packet is NodeBuildComplete buildCompletePacket && !buildCompletePacket.PrepareForReuse;
            }

            /// <summary>
            /// Avoid having a BinaryWriter just to write a 4-byte int
            /// </summary>
            private static void WriteInt32(MemoryStream stream, int value)
            {
                stream.WriteByte((byte)value);
                stream.WriteByte((byte)(value >> 8));
                stream.WriteByte((byte)(value >> 16));
                stream.WriteByte((byte)(value >> 24));
            }

            /// <summary>
            /// Closes the node's context, disconnecting it from the node.
            /// </summary>
            private void Close()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0)
                {
                    return;
                }

                lock (_packetWriteQueue)
                {
                    if (!_sendCompleted)
                    {
                        _sendCompleted = true;
                        _packetEnqueued.Set();
                    }
                }

                _pipeStream.Dispose();
                _terminateDelegate(_nodeId);
            }

            /// <summary>
            /// Waits for the child node process to exit.
            /// </summary>
            public async Task WaitForExitAsync(ILoggingService loggingService)
            {
                if (_exitPacketState == ExitPacketState.ExitPacketQueued)
                {
                    // Wait up to 100ms until all remaining packets are sent.
                    // We don't need to wait long, just long enough for the Task to start running on the ThreadPool.
#if NET
                    await Task.Delay(100, _packetQueueDrainDelayCancellation.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#else
                    await Task.WhenAny(Task.Delay(100, _packetQueueDrainDelayCancellation.Token));
#endif
                }

                _packetQueueDrainDelayCancellation?.Dispose();

                if (_exitPacketState == ExitPacketState.ExitPacketSent)
                {
                    CommunicationsUtilities.Trace($"Waiting for node with pid = {_process.Id} to exit");

#if NET11_0_OR_GREATER
                    // Do not enable this for older targets: there, NodeLauncher drains suppressed node output with
                    // Begin*ReadLine, and Process.WaitForExitAsync would also wait for that output to reach EOF, which
                    // descendants holding the pipe can delay. On .NET 11+, node standard streams use the null device.
                    if (await WaitForExitAsync(_process, TimeoutForWaitForExit).ConfigureAwait(false))
                    {
                        return;
                    }
#else
                    // .NET 5 introduces a real WaitForExitAsyc.
                    // This is a poor man's implementation that uses polling.
                    int timeout = TimeoutForWaitForExit;
                    int delay = 5;
                    while (timeout > 0)
                    {
                        bool exited = _process.WaitForExit(milliseconds: 0);
                        if (exited)
                        {
                            return;
                        }
                        timeout -= delay;
                        await Task.Delay(delay).ConfigureAwait(false);

                        // Double delay up to 500ms.
                        delay = Math.Min(delay * 2, 500);
                    }
#endif
                }

                // Kill the child and do a blocking wait.
                loggingService?.LogWarning(
                    BuildEventContext.Invalid,
                    DiagnosticSubcategory.None,
                    ElementLocation.Empty,
                    "KillingProcessWithPid",
                    _process.Id);
                CommunicationsUtilities.Trace($"Killing node with pid = {_process.Id}");

#if NET11_0_OR_GREATER
                // Same as KillTree(timeoutMilliseconds: 5000), but the bounded post-kill wait is asynchronous.
                _process.Kill(entireProcessTree: true);
                await WaitForExitAsync(_process, 5000).ConfigureAwait(false);
#else
                _process.KillTree(timeoutMilliseconds: 5000);
#endif
            }

#if NET11_0_OR_GREATER
            /// <summary>
            /// Waits up to <paramref name="timeoutMilliseconds"/> for the process to exit.
            /// </summary>
            /// <returns><see langword="true"/> if the process exited; <see langword="false"/> if the wait timed out.</returns>
            private static async Task<bool> WaitForExitAsync(Process process, int timeoutMilliseconds)
            {
                using CancellationTokenSource timeout = new(timeoutMilliseconds);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    return false;
                }
            }
#endif

            private bool ProcessHeaderBytesRead(int bytesRead)
            {
                if (bytesRead != _headerByte.Length)
                {
                    CommunicationsUtilities.Trace(_nodeId, $"COMMUNICATIONS ERROR (HRC) Node: {_nodeId} Process: {_process.Id} Bytes Read: {bytesRead} Expected: {_headerByte.Length}");
                    try
                    {
                        if (_process.HasExited)
                        {
                            CommunicationsUtilities.Trace(_nodeId, $"   Child Process {_process.Id} has exited.");
                        }
                        else
                        {
                            CommunicationsUtilities.Trace(_nodeId, $"   Child Process {_process.Id} is still running.");
                        }
                    }
                    catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
                    {
                        CommunicationsUtilities.Trace(_nodeId, $"Unable to retrieve remote process information. {e}");
                    }

                    _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                    Close();
                    return false;
                }

                return true;
            }

#if FEATURE_APM
            /// <summary>
            /// Callback invoked by the completion of a read of a header byte on one of the named pipes.
            /// </summary>
            private void HeaderReadComplete(IAsyncResult result)
            {
                int bytesRead;
                try
                {
                    try
                    {
                        bytesRead = _pipeStream.EndRead(result);
                    }

                    // Workaround for CLR stress bug; it sporadically calls us twice on the same async
                    // result, and EndRead will throw on the second one. Pretend the second one never happened.
                    catch (ArgumentException)
                    {
                        CommunicationsUtilities.Trace(_nodeId, "Hit CLR bug #825607: called back twice on same async result; ignoring");
                        return;
                    }

                    if (!ProcessHeaderBytesRead(bytesRead))
                    {
                        return;
                    }
                }
                catch (IOException e)
                {
                    CommunicationsUtilities.Trace(_nodeId, $"EXCEPTION in HeaderReadComplete: {e}");
                    _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                    Close();
                    return;
                }

                _currentPacketLength = BinaryPrimitives.ReadInt32LittleEndian(new Span<byte>(_headerByte, 1, 4));
                MSBuildEventSource.Log.PacketReadSize(_currentPacketLength);

                // Ensures the buffer is at least this length.
                // It avoids reallocations if the buffer is already large enough.
                _readBufferMemoryStream.SetLength(_currentPacketLength);
                byte[] packetData = _readBufferMemoryStream.GetBuffer();

                _pipeStream.BeginRead(packetData, 0, _currentPacketLength, _bodyReadCompleteCallback, this);
            }
#endif

            private bool ProcessBodyBytesRead(int bytesRead, int packetLength, NodePacketType packetType)
            {
                if (bytesRead != packetLength)
                {
                    CommunicationsUtilities.Trace(_nodeId, $"Bad packet read for packet {packetType} - Expected {packetLength} bytes, got {bytesRead}");
                    _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                    Close();
                    return false;
                }
                return true;
            }

            private bool ReadAndRoutePacket(NodePacketType packetType)
            {
                try
                {
                    _readBufferMemoryStream.Position = 0;

                    _readTranslator.NegotiatedPacketVersion = _negotiatedPacketVersion;
                    _packetFactory.DeserializeAndRoutePacket(_nodeId, packetType, _readTranslator);
                }
                catch (IOException e)
                {
                    CommunicationsUtilities.Trace(_nodeId, $"EXCEPTION in ReadAndRoutePacket: {e}");
                    _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                    Close();
                    return false;
                }

                return true;
            }

#if FEATURE_APM
            /// <summary>
            /// Method called when the body of a packet has been read.
            /// </summary>
            private void BodyReadComplete(IAsyncResult result)
            {
                NodePacketType packetType = (NodePacketType)_headerByte[0];
                int bytesRead;

                try
                {
                    try
                    {
                        bytesRead = _pipeStream.EndRead(result);
                    }

                    // Workaround for CLR stress bug; it sporadically calls us twice on the same async
                    // result, and EndRead will throw on the second one. Pretend the second one never happened.
                    catch (ArgumentException)
                    {
                        CommunicationsUtilities.Trace(_nodeId, "Hit CLR bug #825607: called back twice on same async result; ignoring");
                        return;
                    }

                    if (!ProcessBodyBytesRead(bytesRead, _currentPacketLength, packetType))
                    {
                        return;
                    }
                }
                catch (IOException e)
                {
                    CommunicationsUtilities.Trace(_nodeId, $"EXCEPTION in BodyReadComplete (Reading): {e}");
                    _packetFactory.RoutePacket(_nodeId, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
                    Close();
                    return;
                }

                // Read and route the packet.
                if (!ReadAndRoutePacket(packetType))
                {
                    return;
                }

                if (packetType != NodePacketType.NodeShutdown)
                {
                    // Read the next packet.
                    BeginAsyncPacketRead();
                }
                else
                {
                    Close();
                }
            }
#endif
        }
    }
}
