// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Threading;
using Microsoft.Build.Internal;

namespace Microsoft.Build.BackEnd;

internal partial class TaskHostTask
{
    private static int s_nextPreparationRequestId;
    private TaskHostPrepareTaskResponse? _preparationResponse;
    private TaskHostPrepareTaskResponse? _preparationFailureResponse;
    private PreparedRemoteTask? _preparedRemoteTask;
    private bool _taskPreparationUnsupported;
    private int _preparedHostProcessId = -1;
    private bool _preparedHostWasNewlyCreated;

    internal RemoteTaskDescriptor? PreparedTaskDescriptor => _preparedRemoteTask?.Descriptor;
    internal bool RequiresTaskPreparation => _plan is PreparedExternalTaskPlan;

    internal void PrepareRemoteTask()
    {
        if (!IsNetTaskHost)
        {
            return;
        }

        lock (_taskHostLock)
        {
            _taskHostProvider = (NodeProviderOutOfProcTaskHost)_buildComponentHost.GetComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
            Assumed.NotNull(_taskHostProvider);
        }

        bool effectiveNodeReuse = _buildComponentHost.BuildParameters.EnableNodeReuse && _allowNodeReuse;
        _requiredContext = CommunicationsUtilities.GetHandshakeOptions(
            taskHost: true,
            nodeReuse: effectiveNodeReuse,
            taskHostParameters: _plan.HostParameters);

        int requestId = Interlocked.Increment(ref s_nextPreparationRequestId);
        PreparedExternalTaskPlan preparedPlan = _plan as PreparedExternalTaskPlan
            ?? throw new InvalidOperationException("Task preparation requires a prepared external task plan.");
        TaskHostPrepareTaskRequest request = new(
            requestId,
            _plan.TaskTypeName,
            preparedPlan.AssemblyReference,
            RemoteTaskDescriptorFormat.MinimumVersion,
            RemoteTaskDescriptorFormat.CurrentVersion);

        bool taskPreparationUnsupported;
        bool connected;
        lock (_taskHostLock)
        {
            connected = _taskHostProvider.AcquireAndSetUpHost(
                new TaskHostNodeKey(_requiredContext, _scheduledNodeId, _forwardConsoleOutput),
                this,
                this,
                request,
                _plan.HostParameters,
                requiresParameterConversion: false,
                requiresTaskPreparation: true,
                requiresAssemblyNameTaskPreparation:
                    preparedPlan.AssemblyReference.Kind == TaskAssemblyReferenceKind.AssemblyName,
                out _,
                out taskPreparationUnsupported,
                out _preparedHostProcessId,
                out _preparedHostWasNewlyCreated,
                out _taskHostConnection);

            if (connected)
            {
                _connectedToTaskHost = true;
            }
        }

        if (!connected || taskPreparationUnsupported)
        {
            _taskPreparationUnsupported = taskPreparationUnsupported;
            return;
        }

        TaskHostPrepareTaskResponse? response = WaitForPreparationResponse();
        if (response is null)
        {
            ReleasePreparedHostConnection();
            return;
        }

        Assumed.Equal(response.RequestId, requestId);
        if (response.Descriptor is RemoteTaskDescriptor descriptor)
        {
            _preparedRemoteTask = new PreparedRemoteTask(
                _taskHostConnection,
                response.PreparedTaskId,
                descriptor);
        }
        else
        {
            _preparationFailureResponse = response;
        }
    }

    internal void EnsurePreparationSucceeded(Microsoft.Build.Shared.IElementLocation location)
    {
        if (!RequiresTaskPreparation)
        {
            return;
        }

        if (PreparedTaskDescriptor is RemoteTaskDescriptor descriptor
            && descriptor.FormatVersion >= RemoteTaskDescriptorFormat.PrimitiveTypeCodeVersion)
        {
            return;
        }

        if (_preparationFailureResponse is TaskHostPrepareTaskResponse response)
        {
            ProjectErrorUtilities.ThrowInvalidProject(location, response.ErrorCode, response.ErrorArguments);
        }

        string failureReason = _taskPreparationUnsupported
            ? "The selected TaskHost does not support task preparation."
            : "The selected TaskHost did not return a compatible prepared task descriptor.";
        ProjectErrorUtilities.ThrowInvalidProject(
            location,
            "TaskLoadFailure",
            _plan.TaskName,
            _plan.RegisteredAssemblyLocation,
            failureReason);
    }

    private TaskHostPrepareTaskResponse? WaitForPreparationResponse()
    {
        while (_preparationResponse is null)
        {
            _packetReceivedEvent.WaitOne();
            if (DrainReceivedPackets())
            {
                return null;
            }
        }

        TaskHostPrepareTaskResponse response = _preparationResponse;
        _preparationResponse = null;
        return response;
    }

    private void HandleTaskHostPrepareTaskResponse(TaskHostPrepareTaskResponse response)
    {
        Assumed.Null(_preparationResponse);
        _preparationResponse = response;
    }

    private void ReleasePreparedHostConnection()
    {
        lock (_taskHostLock)
        {
            if (_connectedToTaskHost)
            {
                _taskHostProvider.DisconnectFromHost(_taskHostConnection, this);
                _connectedToTaskHost = false;
                _taskHostConnection = null;
            }
        }
    }

    internal sealed record PreparedRemoteTask(
        NodeProviderOutOfProcBase.NodeContext HostSession,
        long Handle,
        RemoteTaskDescriptor Descriptor);
}
