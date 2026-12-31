// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Eventing;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
#if FEATURE_REPORTFILEACCESSES
using Microsoft.Build.Experimental.FileAccess;
using Microsoft.Build.FileAccesses;
#endif

#nullable disable

namespace Microsoft.Build.BackEnd
{
    /// <summary>
    /// Dispatches an external task through its selected TaskHost protocol.
    /// </summary>
    internal partial class TaskHostTask : IGeneratedTask, ICancelableTask, INodePacketFactory, INodePacketHandler
    {
        /// <summary>
        /// The IBuildEngine callback object.
        /// </summary>
        private IBuildEngine _buildEngine;

        /// <summary>
        /// The host object that can be passed to this task.
        /// </summary>
        private ITaskHost _hostObject;

        /// <summary>
        /// Logging context for logging errors / issues
        /// encountered in the TaskHostTask itself.
        /// </summary>
        private TaskLoggingContext _taskLoggingContext;

        /// <summary>
        /// Location of the task in the project file.
        /// </summary>
        private IElementLocation _taskLocation;

        /// <summary>
        ///  The provider for the task host nodes.
        /// </summary>
        private IBuildComponentHost _buildComponentHost;

        /// <summary>
        /// The packet factory.
        /// </summary>
        private NodePacketFactory _packetFactory;

        /// <summary>
        /// The event which is set when we receive packets.
        /// </summary>
        private AutoResetEvent _packetReceivedEvent;

        /// <summary>
        /// The packet that is the end result of the task host task execution process
        /// </summary>
        private ConcurrentQueue<INodePacket> _receivedPackets;

#nullable enable
        private readonly ExternalTaskPlan _plan;
#nullable disable

#if FEATURE_APPDOMAIN
        /// <summary>
        /// The AppDomainSetup we'll want to apply to the AppDomain that we may
        /// want to load the OOP task into.
        /// </summary>
        private AppDomainSetup _appDomainSetup;
#endif

        /// <summary>
        /// The task host context of the task host we're launching -- used to
        /// communicate with the task host.
        /// </summary>
        private HandshakeOptions _requiredContext = HandshakeOptions.None;

        /// <summary>
        /// The ID of the node on which this task is scheduled to run.
        /// </summary>
        private readonly int _scheduledNodeId;

        /// <summary>
        /// True if currently connected to the task host; false otherwise.
        /// </summary>
        private bool _connectedToTaskHost = false;
        private NodeProviderOutOfProcBase.NodeContext _taskHostConnection;

        /// <summary>
        /// The provider for task host nodes.
        /// </summary>
        private NodeProviderOutOfProcTaskHost _taskHostProvider;

        /// <summary>
        /// Lock object to serialize access to the task host.
        /// </summary>
        private LockType _taskHostLock;

        /// <summary>
        /// Keeps track of whether the wrapped task has had cancel called against it.
        /// </summary>
        private bool _taskCancelled;

        /// <summary>
        /// The set of parameters that has been set to this wrapped task -- save them
        /// here so that we can forward them on to the task host.
        /// </summary>
        private IDictionary<string, object> _setParameters;

        /// <summary>
        /// Did the task succeed?
        /// </summary>
        private bool _taskExecutionSucceeded = false;

        /// <summary>
        /// Whether this task host may be launched with node reuse, so that it does not exit at the
        /// end of the build. False only when <c>TaskFactory="TaskHostFactory"</c> was explicitly
        /// requested, where the caller wants a short-lived process that releases its assembly locks.
        /// </summary>
        /// <remarks>
        /// This says nothing about whether the resulting task host is a sidecar. It is also true for
        /// a task host of a different runtime or architecture, which is reusable but stays pooled;
        /// <see cref="NodeProviderOutOfProcTaskHost.DoesConnectionPersistAcrossBuilds"/> makes that
        /// distinction.
        /// </remarks>
        private bool _allowNodeReuse = false;

        /// <summary>
        /// Whether console output should be forwarded because this task was moved out of process solely for multi-threaded compatibility.
        /// </summary>
        private readonly bool _forwardConsoleOutput;

        internal bool ForwardConsoleOutput => _forwardConsoleOutput;

        private readonly HostServices _hostServices;

        /// <summary>
        /// The project file path that requests task execution.
        /// </summary>
        private string _projectFile;

        /// <summary>
        /// The task environment for virtualized environment operations.
        /// </summary>
        private readonly TaskEnvironment _taskEnvironment;

        private ParameterConversionRequirement? _parameterConversionRequirement;

        internal bool IsNetTaskHost =>
            string.Equals(_plan.HostParameters.Runtime, XMakeAttributes.MSBuildRuntimeValues.net, StringComparison.OrdinalIgnoreCase);

        internal TaskHostParameters HostParameters => _plan.HostParameters;

        internal bool SupportsTaskPreparation =>
            AssemblyTaskFactory.IsTaskHostPreparationEnabledForRuntime(_plan.HostParameters.Runtime);

        internal bool RequiresParameterConversion => _parameterConversionRequirement.HasValue;

        internal static bool CanConvertTaskParameters(byte negotiatedPacketVersion)
            => negotiatedPacketVersion >= NodePacketTypeExtensions.TaskParameterConversionMinVersion;

        private readonly record struct ParameterConversionRequirement(
            string ParameterType,
            string ParameterName,
            string TaskName,
            IElementLocation Location);

        /// <summary>
        /// Constructor.
        /// </summary>
        public TaskHostTask(
            IElementLocation taskLocation,
            TaskLoggingContext taskLoggingContext,
            IBuildComponentHost buildComponentHost,
#nullable enable
            ExternalTaskPlan plan,
#nullable disable
            bool allowNodeReuse,
            bool forwardConsoleOutput,
            string projectFile,
#if FEATURE_APPDOMAIN
            AppDomainSetup appDomainSetup,
#endif
            HostServices hostServices,
            int scheduledNodeId,
            TaskEnvironment taskEnvironment)
        {
            Assumed.NotNull(taskEnvironment);

            _scheduledNodeId = scheduledNodeId;

            _taskLocation = taskLocation;
            _taskLoggingContext = taskLoggingContext;
            _buildComponentHost = buildComponentHost;
            _plan = plan;
#if FEATURE_APPDOMAIN
            _appDomainSetup = appDomainSetup;
#endif
            _hostServices = hostServices;
            _projectFile = projectFile;
            _allowNodeReuse = allowNodeReuse;
            _forwardConsoleOutput = forwardConsoleOutput;
            _taskEnvironment = taskEnvironment;

            _packetFactory = new NodePacketFactory();

            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.LogMessage, LogMessagePacket.FactoryForDeserialization, this);
            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.TaskHostTaskComplete, TaskHostTaskComplete.FactoryForDeserialization, this);
            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.TaskHostPrepareTaskResponse, TaskHostPrepareTaskResponse.FactoryForDeserialization, this);
            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.NodeShutdown, NodeShutdown.FactoryForDeserialization, this);
            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.TaskHostIsRunningMultipleNodesRequest, TaskHostIsRunningMultipleNodesRequest.FactoryForDeserialization, this);
            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.TaskHostCoresRequest, TaskHostCoresRequest.FactoryForDeserialization, this);
            (this as INodePacketFactory).RegisterPacketHandler(NodePacketType.TaskHostBuildRequest, TaskHostBuildRequest.FactoryForDeserialization, this);
            _packetReceivedEvent = new AutoResetEvent(false);
            _receivedPackets = new ConcurrentQueue<INodePacket>();
            _taskHostLock = new();

            _setParameters = new Dictionary<string, object>();
        }

        /// <summary>
        /// THe IBuildEngine callback object
        /// </summary>
        public IBuildEngine BuildEngine
        {
            get
            {
                return _buildEngine;
            }

            set
            {
                _buildEngine = value;
            }
        }

        /// <summary>
        /// The host object that can be passed to this task.
        /// </summary>
        public ITaskHost HostObject
        {
            get
            {
                return _hostObject;
            }

            set
            {
                _hostObject = value;
            }
        }

        /// <summary>
        /// Sets the requested task parameter to the requested value.
        /// </summary>
        public void SetPropertyValue(TaskPropertyInfo property, object value)
        {
            _setParameters[property.Name] = value;
        }

        /// <summary>
        /// Returns the value of the requested task parameter
        /// </summary>
        public object GetPropertyValue(TaskPropertyInfo property)
        {
            if (_setParameters.TryGetValue(property.Name, out object value))
            {
                if (value is TaskParameter taskParameter)
                {
                    value = taskParameter.WrappedParameter;
                }

                // If we returned an exception, then we want to throw it when we
                // do the get.
                if (value is Exception ex)
                {
                    throw ex;
                }

                return value;
            }

            throw new MissingMemberException(_plan.TaskTypeName, property.Name);
        }

        internal bool IsTaskItemOutput(string parameterName)
        {
            if (!_setParameters.TryGetValue(parameterName, out object value)
                || value is not TaskParameter taskParameter)
            {
                return false;
            }

            if (taskParameter.WrappedParameter is Exception exception)
            {
                throw exception;
            }

            return taskParameter.ParameterType is TaskParameterType.ITaskItem or TaskParameterType.ITaskItemArray;
        }

        /// <summary>
        /// Cancels the currently executing task
        /// </summary>
        public void Cancel()
        {
            if (!_taskCancelled)
            {
                lock (_taskHostLock)
                {
                    if (_taskHostProvider != null && _connectedToTaskHost)
                    {
                        _taskHostConnection.SendData(new TaskHostTaskCancelled());
                    }
                }

                _taskCancelled = true;
            }
        }

        internal void RequireParameterConversion(
            string parameterType,
            string parameterName,
            string taskName,
            IElementLocation location)
        {
            _parameterConversionRequirement ??=
                new ParameterConversionRequirement(parameterType, parameterName, taskName, location);
        }

        /// <summary>
        /// Executes the task.
        /// </summary>
        public bool Execute()
        {
            MSBuildEventSource.Log.TaskHostDispatchStart(_plan.TaskTypeName);
            try
            {
                _taskLoggingContext.LogComment(
                    MessageImportance.Low,
                    "ExecutingTaskInTaskHost",
                    _plan.TaskName,
                    _plan.RegisteredAssemblyLocation,
                    _plan.HostParameters.Runtime,
                    _plan.HostParameters.Architecture);

                // set up the node
                lock (_taskHostLock)
                {
                    _taskHostProvider = (NodeProviderOutOfProcTaskHost)_buildComponentHost.GetComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
                    Assumed.NotNull(_taskHostProvider);
                }

                try
                {
                    NodeProviderOutOfProcTaskHost.HostAcquisition acquisition;
                    bool effectiveNodeReuse;
                    string loggedTaskTypeName = _plan.TaskName;

                    lock (_taskHostLock)
                    {
                        effectiveNodeReuse = _buildComponentHost.BuildParameters.EnableNodeReuse && _allowNodeReuse;
                        _requiredContext = CommunicationsUtilities.GetHandshakeOptions(
                            taskHost: true,

                            // Determine if we should use node reuse based on build parameters or user preferences (comes from UsingTask element).
                            nodeReuse: effectiveNodeReuse,
                            taskHostParameters: _plan.HostParameters);

                        if (_plan is PreparedExternalTaskPlan && !TaskPreparationWasUnsupported)
                        {
                            PreparedRemoteTask prepared = GetRequiredPreparedTask();
                            loggedTaskTypeName = GetSimpleTypeName(prepared.Descriptor.TaskTypeName);
                            if (_connectedToTaskHost)
                            {
                                Assumed.True(ReferenceEquals(prepared.Host.Connection, _taskHostConnection));
                                _taskHostConnection.SendData(CreateConfiguration(new TaskHostExecutionReference.Prepared(prepared.Handle)));
                                acquisition = prepared.Host;
                            }
                            else
                            {
                                acquisition = new NodeProviderOutOfProcTaskHost.HostAcquisition.Unavailable();
                            }
                        }
                        else
                        {
                            acquisition = _taskHostProvider.AcquireAndSetUpHost(
                                new TaskHostNodeKey(_requiredContext, _scheduledNodeId, _forwardConsoleOutput),
                                this,
                                this,
                                CreateConfiguration(new TaskHostExecutionReference.Legacy()),
                                _plan.HostParameters,
                                RequiresParameterConversion,
                                requiresTaskPreparation: false);

                            if (acquisition is NodeProviderOutOfProcTaskHost.HostAcquisition.Acquired acquired)
                            {
                                _taskHostConnection = acquired.Connection;
                                _connectedToTaskHost = true;
                            }
                        }
                    }

                    if (acquisition is NodeProviderOutOfProcTaskHost.HostAcquisition.ParameterConversionUnsupported)
                    {
                        LogUnsupportedParameterConversion();
                        return false;
                    }

                    if (acquisition is NodeProviderOutOfProcTaskHost.HostAcquisition.Acquired host)
                    {
                        _taskLoggingContext.LogComment(
                            MessageImportance.Low,
                            "TaskHostDetails",
                            loggedTaskTypeName,
                            host.ProcessId,
                            Process.GetCurrentProcess().Id,
                            host.WasNewlyCreated,
                            _allowNodeReuse,
                            effectiveNodeReuse);

                        try
                        {
                            bool taskFinished = false;

                            while (!taskFinished)
                            {
                                _packetReceivedEvent.WaitOne();
                                taskFinished = DrainReceivedPackets();
                            }
                        }
                        finally
                        {
                            lock (_taskHostLock)
                            {
                                _taskHostProvider.DisconnectFromHost(_taskHostConnection, this);
                                _connectedToTaskHost = false;
                                _taskHostConnection = null;
                            }
                        }
                    }
                    else
                    {
                        LogErrorUnableToCreateTaskHost(_requiredContext, null);
                    }
                }
                catch (BuildAbortedException ex)
                {
                    LogErrorUnableToCreateTaskHost(_requiredContext, ex);
                }
                catch (NodeFailedToLaunchException e)
                {
                    LogErrorUnableToCreateTaskHost(_requiredContext, e);
                }
            }
            finally
            {
                MSBuildEventSource.Log.TaskHostDispatchStop(_plan.TaskTypeName, _taskExecutionSucceeded);
            }

            return _taskExecutionSucceeded;
        }

        private TaskHostConfiguration CreateConfiguration(TaskHostExecutionReference executionReference)
#if FEATURE_APPDOMAIN
            => new(
                _buildComponentHost.BuildParameters.NodeId,
                _taskEnvironment.ProjectDirectory,
                (IDictionary<string, string>)_taskEnvironment.GetEnvironmentVariables(),
                _buildComponentHost.BuildParameters.Culture,
                _buildComponentHost.BuildParameters.UICulture,
                _hostServices?.ToHostServicesData(),
                _appDomainSetup,
                BuildEngine.LineNumberOfTaskNode,
                BuildEngine.ColumnNumberOfTaskNode,
                BuildEngine.ProjectFileOfTaskNode,
                BuildEngine.ContinueOnError,
                _plan.TaskTypeName,
                _plan.TaskAssemblyLocation,
                _taskLoggingContext?.TargetLoggingContext?.Target?.Name,
                _projectFile,
                _buildComponentHost.BuildParameters.LogTaskInputs,
                _setParameters,
                GetGlobalPropertiesForTaskHost(),
                _taskLoggingContext.GetWarningsAsErrors(),
                _taskLoggingContext.GetWarningsNotAsErrors(),
                _taskLoggingContext.GetWarningsAsMessages(),
                executionReference);
#else
            => new(
                _buildComponentHost.BuildParameters.NodeId,
                _taskEnvironment.ProjectDirectory,
                (IDictionary<string, string>)_taskEnvironment.GetEnvironmentVariables(),
                _buildComponentHost.BuildParameters.Culture,
                _buildComponentHost.BuildParameters.UICulture,
                _hostServices?.ToHostServicesData(),
                BuildEngine.LineNumberOfTaskNode,
                BuildEngine.ColumnNumberOfTaskNode,
                BuildEngine.ProjectFileOfTaskNode,
                BuildEngine.ContinueOnError,
                _plan.TaskTypeName,
                _plan.TaskAssemblyLocation,
                _taskLoggingContext?.TargetLoggingContext?.Target?.Name,
                _projectFile,
                _buildComponentHost.BuildParameters.LogTaskInputs,
                _setParameters,
                GetGlobalPropertiesForTaskHost(),
                _taskLoggingContext.GetWarningsAsErrors(),
                _taskLoggingContext.GetWarningsNotAsErrors(),
                _taskLoggingContext.GetWarningsAsMessages(),
                executionReference);
#endif

        /// <summary>
        /// Gets the global properties to send to the out-of-proc TaskHost.
        /// Under ChangeWave 18.6, uses request-level properties from BuildEngine via
        /// <see cref="IBuildEngine6.GetGlobalProperties"/> because those include per-request
        /// properties like MSBuildRestoreSessionId that are added by ExecuteRestore() but are
        /// not present in the build-level BuildParameters.GlobalProperties.
        /// </summary>
        private Dictionary<string, string> GetGlobalPropertiesForTaskHost()
        {
            if (ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_6) && BuildEngine is IBuildEngine6 buildEngine6)
            {
                IReadOnlyDictionary<string, string> requestProperties = buildEngine6.GetGlobalProperties();
                var result = new Dictionary<string, string>(requestProperties.Count);
                foreach (KeyValuePair<string, string> kvp in requestProperties)
                {
                    result[kvp.Key] = kvp.Value;
                }

                return result;
            }

            return new Dictionary<string, string>(_buildComponentHost.BuildParameters.GlobalProperties);
        }

        /// <summary>
        /// Registers the specified handler for a particular packet type.
        /// </summary>
        /// <param name="packetType">The packet type.</param>
        /// <param name="factory">The factory for packets of the specified type.</param>
        /// <param name="handler">The handler to be called when packets of the specified type are received.</param>
        public void RegisterPacketHandler(NodePacketType packetType, NodePacketFactoryMethod factory, INodePacketHandler handler)
        {
            _packetFactory.RegisterPacketHandler(packetType, factory, handler);
        }

        /// <summary>
        /// Unregisters a packet handler.
        /// </summary>
        /// <param name="packetType">The packet type.</param>
        public void UnregisterPacketHandler(NodePacketType packetType)
        {
            _packetFactory.UnregisterPacketHandler(packetType);
        }

        /// <summary>
        /// Takes a serializer, deserializes the packet and routes it to the appropriate handler.
        /// </summary>
        /// <param name="nodeId">The node from which the packet was received.</param>
        /// <param name="packetType">The packet type.</param>
        /// <param name="translator">The translator containing the data from which the packet should be reconstructed.</param>
        public void DeserializeAndRoutePacket(int nodeId, NodePacketType packetType, ITranslator translator)
        {
            _packetFactory.DeserializeAndRoutePacket(nodeId, packetType, translator);
        }

        /// <summary>
        /// Takes a serializer and deserializes the packet.
        /// </summary>
        /// <param name="packetType">The packet type.</param>
        /// <param name="translator">The translator containing the data from which the packet should be reconstructed.</param>
        public INodePacket DeserializePacket(NodePacketType packetType, ITranslator translator)
        {
            return _packetFactory.DeserializePacket(packetType, translator);
        }

        /// <summary>
        /// Routes the specified packet
        /// </summary>
        /// <param name="nodeId">The node from which the packet was received.</param>
        /// <param name="packet">The packet to route.</param>
        public void RoutePacket(int nodeId, INodePacket packet)
        {
            _packetFactory.RoutePacket(nodeId, packet);
        }

        /// <summary>
        /// This method is invoked by the NodePacketRouter when a packet is received and is intended for
        /// this recipient.
        /// </summary>
        /// <param name="node">The node from which the packet was received.</param>
        /// <param name="packet">The packet.</param>
        public void PacketReceived(int node, INodePacket packet)
        {
            _receivedPackets.Enqueue(packet);
            _packetReceivedEvent.Set();
        }

        internal bool DrainReceivedPackets()
        {
            bool taskFinished = false;

            // A packet after completion would reset taskFinished and keep Execute waiting.
            while (!taskFinished && _receivedPackets.TryDequeue(out INodePacket packet))
            {
                if (packet is not null)
                {
                    HandlePacket(packet, out taskFinished);
                }
            }

            return taskFinished;
        }

        /// <summary>
        /// Called by TaskHostFactory to let the task know that if it needs to do any additional cleanup steps,
        /// now would be the time.
        /// </summary>
        internal void Cleanup()
        {
            ReleasePreparedHostConnection();
        }

        private void LogUnsupportedParameterConversion()
        {
            ParameterConversionRequirement requirement = _parameterConversionRequirement.Value;
            _taskLoggingContext.LogError(
                requirement.Location,
                "UnsupportedTaskParameterTypeError",
                requirement.ParameterType,
                requirement.ParameterName,
                requirement.TaskName);
        }

        /// <summary>
        /// Handles the packets received from the task host.
        /// </summary>
        private void HandlePacket(INodePacket packet, out bool taskFinished)
        {
            Debug.WriteLine("[TaskHostTask] Handling packet {0} at {1}", packet.Type, DateTime.Now);
            taskFinished = false;

            switch (packet.Type)
            {
                case NodePacketType.TaskHostTaskComplete:
                    HandleTaskHostTaskComplete(packet as TaskHostTaskComplete);
                    taskFinished = true;
                    break;
                case NodePacketType.TaskHostPrepareTaskResponse:
                    HandleTaskHostPrepareTaskResponse(packet as TaskHostPrepareTaskResponse);
                    break;
                case NodePacketType.NodeShutdown:
                    HandleNodeShutdown(packet as NodeShutdown);
                    taskFinished = true;
                    break;
                case NodePacketType.LogMessage:
                    HandleLoggedMessage(BuildEngine, packet as LogMessagePacket);
                    break;
                case NodePacketType.TaskHostIsRunningMultipleNodesRequest:
                    HandleIsRunningMultipleNodesRequest(packet as TaskHostIsRunningMultipleNodesRequest);
                    break;
                case NodePacketType.TaskHostCoresRequest:
                    HandleCoresRequest(packet as TaskHostCoresRequest);
                    break;
                case NodePacketType.TaskHostBuildRequest:
                    HandleBuildRequest(packet as TaskHostBuildRequest);
                    break;
                default:
                    Assumed.Unreachable();
                    break;
            }
        }

        /// <summary>
        /// Task completed executing in the task host
        /// </summary>
        private void HandleTaskHostTaskComplete(TaskHostTaskComplete taskHostTaskComplete)
        {
#if FEATURE_REPORTFILEACCESSES
            if (taskHostTaskComplete.FileAccessData?.Count > 0)
            {
                IFileAccessManager fileAccessManager = ((IFileAccessManager)_buildComponentHost.GetComponent(BuildComponentType.FileAccessManager));
                foreach (FileAccessData fileAccessData in taskHostTaskComplete.FileAccessData)
                {
                    fileAccessManager.ReportFileAccess(fileAccessData, _buildComponentHost.BuildParameters.NodeId);
                }
            }
#endif

            // If it crashed, or if it failed, it didn't succeed.
            _taskExecutionSucceeded = taskHostTaskComplete.TaskResult == TaskCompleteType.Success ? true : false;

            // In the TaskHostTaskComplete packet, EnvironmentMode == Identical means the task did not change the
            // environment while running in the task host, so it already matches this node's environment and there is
            // nothing to apply. Any other mode carries the task's post-execution environment, which we must propagate
            // back here.
            if (taskHostTaskComplete.EnvironmentMode != InvariantPayloadTransferMode.Identical)
            {
                _taskEnvironment.SetEnvironment(taskHostTaskComplete.BuildProcessEnvironment);
            }

            // If it crashed during the execution phase, then we can effectively replicate the inproc task execution
            // behaviour by just throwing here and letting the taskbuilder code take care of it the way it would
            // have normally.
            // We will also replicate the same behaviour if the TaskHost caught some exceptions after execution of the task.
            if ((taskHostTaskComplete.TaskResult == TaskCompleteType.CrashedDuringExecution) ||
                (taskHostTaskComplete.TaskResult == TaskCompleteType.CrashedAfterExecution))
            {
                throw new TargetInvocationException(taskHostTaskComplete.TaskException);
            }

            // On the other hand, if it crashed during initialization, there's not really a way to effectively replicate
            // the inproc behavior -- in the inproc case, the task would have failed to load and crashed long before now.
            // Furthermore, if we were just to throw here like in the execution case, we'd lose the ability to log
            // different messages based on the circumstances of the initialization failure -- whether it was a setter failure,
            // the task just could not be loaded, etc.

            // So instead, when we catch the exception in the task host, we'll also record what message we want it to use
            // when the error is logged; and given that information, log that error here.  This has the effect of differing
            // from the inproc case insofar as ContinueOnError is now respected, instead of forcing a stop here.
            if (taskHostTaskComplete.TaskResult == TaskCompleteType.CrashedDuringInitialization)
            {
                string exceptionMessage;
                string[] exceptionMessageArgs;

                if (taskHostTaskComplete.TaskExceptionMessage != null)
                {
                    exceptionMessage = taskHostTaskComplete.TaskExceptionMessage;
                    exceptionMessageArgs = taskHostTaskComplete.TaskExceptionMessageArgs;
                }
                else
                {
                    exceptionMessageArgs = [_plan.TaskName,
                        _plan.TaskAssemblyLocation,
                        string.Empty];
                }

                _taskLoggingContext.LogFatalError(taskHostTaskComplete.TaskException, _taskLocation, taskHostTaskComplete.TaskExceptionMessage, taskHostTaskComplete.TaskExceptionMessageArgs);
            }

            // Set the output parameters for later
            foreach (KeyValuePair<string, TaskParameter> outputParam in taskHostTaskComplete.TaskOutputParameters)
            {
                _setParameters[outputParam.Key] = outputParam.Value;
            }
        }

        /// <summary>
        /// The task host node failed for some reason
        /// </summary>
        private void HandleNodeShutdown(NodeShutdown nodeShutdown)
        {
            // if the task was canceled, it may send the shutdown packet before the task itself has exited --
            // in this case, the shutdown is expected, so don't log errors.  Also don't update taskExecutionSucceeded,
            // as it has already been set properly (likely also to false) when we dealt with the TaskComplete
            // packet that was sent immediately prior to this.
            if (!_taskCancelled)
            {
                // nothing much else to say.
                _taskExecutionSucceeded = false;

                _taskLoggingContext.LogError(_taskLocation, "TaskHostExitedPrematurely", (nodeShutdown.Exception == null) ? String.Empty : nodeShutdown.Exception.ToString());
            }
        }

        /// <summary>
        /// Handle logged messages from the task host.
        /// </summary>
        internal static void HandleLoggedMessage(IBuildEngine buildEngine, LogMessagePacket logMessagePacket)
        {
            // Before Wave18_12, TaskHostTask dropped event kinds that its switch did not enumerate.
            // Disabling the wave restores that behavior because forwarding a warning can fail /warnAsError builds.
            if (!ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_12)
                && logMessagePacket.EventType is not (LoggingEventType.BuildErrorEvent
                    or LoggingEventType.BuildWarningEvent
                    or LoggingEventType.TaskCommandLineEvent
                    or LoggingEventType.BuildMessageEvent
                    or LoggingEventType.CustomEvent))
            {
                return;
            }

            BuildEventArgs buildEvent = logMessagePacket.NodeBuildEvent.Value.Value;
            switch (buildEvent)
            {
                case BuildErrorEventArgs error:
                    buildEngine.LogErrorEvent(error);
                    break;
                case BuildWarningEventArgs warning:
                    buildEngine.LogWarningEvent(warning);
                    break;
                case BuildMessageEventArgs message:
                    buildEngine.LogMessageEvent(message);
                    break;
                case CustomBuildEventArgs custom:
                    buildEngine.LogCustomEvent(custom);
                    break;
                case TelemetryEventArgs telemetry when buildEngine is IBuildEngine5 buildEngine5:
                    buildEngine5.LogTelemetry(telemetry.EventName, telemetry.Properties);
                    break;
            }
        }

        /// <summary>
        /// Handle IsRunningMultipleNodes request from the TaskHost.
        /// </summary>
        private void HandleIsRunningMultipleNodesRequest(TaskHostIsRunningMultipleNodesRequest request)
        {
            bool result = _buildEngine is IBuildEngine2 engine2 && engine2.IsRunningMultipleNodes;
            var response = new TaskHostIsRunningMultipleNodesResponse(request.RequestId, result);
            _taskHostConnection.SendData(response);
        }

        /// <summary>
        /// Handle RequestCores/ReleaseCores request from the TaskHost.
        /// Forwards the call to the in-process TaskHost's IBuildEngine9 implementation,
        /// which handles implicit core accounting and scheduler communication.
        /// </summary>
        private void HandleCoresRequest(TaskHostCoresRequest request)
        {
            // Default to 1 for RequestCores (not 0) to satisfy the API contract (return in [1, requested]).
            // For ReleaseCores, 0 is correct as it's just an acknowledgment.
            int grantedCores = request.IsRelease ? 0 : 1;

            if (request.IsRelease)
            {
                if (_buildEngine is IBuildEngine9 engine9)
                {
                    engine9.ReleaseCores(request.RequestedCores);
                }
            }
            else
            {
                if (_buildEngine is IBuildEngine9 engine9)
                {
                    grantedCores = engine9.RequestCores(request.RequestedCores);
                }
            }

            var response = new TaskHostCoresResponse(request.RequestId, grantedCores);
            _taskHostConnection.SendData(response);
        }

        /// <summary>
        /// Handle BuildProjectFile* request from the TaskHost.
        /// Forwards the call to the in-process IBuildEngine3.BuildProjectFilesInParallel,
        /// which handles project resolution, scheduler interaction, and target execution.
        /// </summary>
        private void HandleBuildRequest(TaskHostBuildRequest request)
        {
            TaskHostBuildResponse response = null;
            try
            {
                if (_buildEngine is not IBuildEngine3 engine3)
                {
                    InternalError.Throw($"HandleBuildRequest requires IBuildEngine3 but _buildEngine is {_buildEngine?.GetType().Name ?? "null"}");
                    return; // unreachable, but satisfies flow analysis
                }

                // Reconstruct IDictionary[] from the serialized Dictionary<string, string>[]
                System.Collections.IDictionary[] globalProperties = null;
                if (request.GlobalProperties is not null)
                {
                    globalProperties = new System.Collections.IDictionary[request.GlobalProperties.Length];
                    for (int i = 0; i < request.GlobalProperties.Length; i++)
                    {
                        globalProperties[i] = request.GlobalProperties[i];
                    }
                }

                // Reconstruct IList<string>[] from List<string>[]
                IList<string>[] removeGlobalProperties = null;
                if (request.RemoveGlobalProperties is not null)
                {
                    removeGlobalProperties = new IList<string>[request.RemoveGlobalProperties.Length];
                    for (int i = 0; i < request.RemoveGlobalProperties.Length; i++)
                    {
                        removeGlobalProperties[i] = request.RemoveGlobalProperties[i];
                    }
                }

                BuildEngineResult result = engine3.BuildProjectFilesInParallel(
                    request.ProjectFileNames,
                    request.TargetNames,
                    globalProperties,
                    removeGlobalProperties,
                    request.ToolsVersions,
                    request.ReturnTargetOutputs);

                // Cancellation can return before Cancel() runs, without reacquiring the node.
                // Only an active request may restore its handler before resuming the remote task.
                if (!_taskCancelled && _buildEngine is TaskHost { IsRequestActive: true }
                    && !_taskHostProvider.TryReactivateTaskHandler(_taskHostConnection, this))
                {
                    CommunicationsUtilities.Trace(_taskHostConnection.NodeId, "The returning build callback no longer has an attached TaskHost handler.");
                }

                response = TaskHostBuildResponse.FromBuildEngineResult(request.RequestId, result);
            }
            finally
            {
                // Always send a response to prevent the OOP task from hanging.
                // On success, sends the real result; on exception, sends failure.
                // Exceptions propagate to TaskBuilder which handles them identically
                // to the in-proc TaskHost path (CircularDependencyException, etc.).
                response ??= new TaskHostBuildResponse(request.RequestId, false, null);
                _taskHostConnection.SendData(response);
            }
        }

        /// <summary>
        /// Since we log that we weren't able to connect to the task host in a couple of different places,
        /// extract it out into a separate method.
        /// </summary>
        private void LogErrorUnableToCreateTaskHost(HandshakeOptions requiredContext, Exception e)
        {
            string taskHostLocation = null;

            if (Handshake.IsHandshakeOptionEnabled(requiredContext, HandshakeOptions.NET))
            {
                (_, string msbuildPath) = NodeProviderOutOfProcTaskHost.GetMSBuildLocationForNETRuntime(requiredContext, _plan.HostParameters);
                if (msbuildPath != null)
                {
                    (taskHostLocation, _) = NodeProviderOutOfProcTaskHost.ResolveNetTaskHostLaunchPath(msbuildPath);
                }
            }
            else
            {
                taskHostLocation = NodeProviderOutOfProcTaskHost.GetMSBuildExecutablePathForNonNETRuntimes(requiredContext);
            }

            string msbuildLocation = taskHostLocation ??
                // We don't know the path -- probably we're trying to get a 64-bit assembly on a
                // 32-bit machine.  At least give them the exe name to look for, though ...
                ((requiredContext & HandshakeOptions.CLR2) == HandshakeOptions.CLR2
                ? "MSBuildTaskHost.exe"
                : NodeProviderOutOfProcTaskHost.GetTaskHostNameFromHostContext(requiredContext));

            if (e == null)
            {
                _taskLoggingContext.LogError(_taskLocation, "TaskHostAcquireFailed", _plan.TaskName, _plan.HostParameters.Runtime, _plan.HostParameters.Architecture, msbuildLocation);
            }
            else
            {
                _taskLoggingContext.LogError(
                    _taskLocation,
                    "TaskHostNodeFailedToLaunch",
                    _plan.TaskName,
                    _plan.HostParameters.Runtime,
                    _plan.HostParameters.Architecture,
                    msbuildLocation,
                    e is NodeFailedToLaunchException nodeFailedExc ? nodeFailedExc.ErrorCode : string.Empty,
                    e.Message);
            }
        }
    }
}
