// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Threading;
using Microsoft.Build.Internal;
using static Microsoft.Build.BackEnd.NodeProviderOutOfProcTaskHost.HostAcquisition;

namespace Microsoft.Build.BackEnd;

internal partial class TaskHostTask
{
    private static int s_nextPreparationRequestId;
    private TaskHostPrepareTaskResponse? _preparationResponse;
    private PreparationOutcome? _preparationOutcome;

    internal bool RequiresTaskPreparation => _plan is PreparedExternalTaskPlan && !TaskPreparationWasUnsupported;
    internal bool TaskPreparationWasUnsupported => _preparationOutcome is TaskPreparationUnsupported;

    internal void PrepareRemoteTask()
    {
        if (_plan is not PreparedExternalTaskPlan preparedPlan || !SupportsTaskPreparation)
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
            taskHostParameters: preparedPlan.HostParameters);

        int requestId = Interlocked.Increment(ref s_nextPreparationRequestId);
        TaskHostPrepareTaskRequest request = new(
            requestId,
            preparedPlan.TaskName,
            preparedPlan.AssemblyReference);

        Acquired host;
        lock (_taskHostLock)
        {
            NodeProviderOutOfProcTaskHost.HostAcquisition acquisition = _taskHostProvider.AcquireAndSetUpHost(
                new TaskHostNodeKey(_requiredContext, _scheduledNodeId, _forwardConsoleOutput),
                this,
                this,
                request,
                preparedPlan.HostParameters,
                requiresParameterConversion: false,
                requiresTaskPreparation: true);

            if (acquisition is not Acquired acquired)
            {
                if (acquisition is TaskPreparationUnsupported unsupported)
                {
                    _preparationOutcome = unsupported;
                }

                return;
            }

            host = acquired;
            _taskHostConnection = acquired.Connection;
            _connectedToTaskHost = true;
        }

        TaskHostPrepareTaskResponse? response = WaitForPreparationResponse();
        if (response is null)
        {
            ReleasePreparedHostConnection();
            return;
        }

        Assumed.Equal(response.RequestId, requestId);
        _preparationOutcome = response.Result switch
        {
            TaskPreparationResult.Prepared prepared => new PreparedRemoteTask(host, prepared.Handle, prepared.Descriptor),
            TaskPreparationResult.Failed failed => failed,
        };
    }

    internal RemoteTaskDescriptor GetPreparedTaskDescriptor() => GetRequiredPreparedTask().Descriptor;

    // Matches Type.Name, which the legacy path logs for task-host diagnostics.
    private static string GetSimpleTypeName(string typeName)
        => typeName.Substring(typeName.LastIndexOfAny(['.', '+']) + 1);

    private PreparedRemoteTask GetRequiredPreparedTask()
    {
        if (_preparationOutcome is { } outcome
            && outcome is PreparedRemoteTask prepared)
        {
            return prepared;
        }

        string failureReason = "The selected TaskHost did not return a compatible prepared task descriptor.";
        if (_preparationOutcome is { } failure)
        {
            switch (failure)
            {
                case TaskPreparationResult.Failed failed:
                    ProjectErrorUtilities.ThrowInvalidProject(_taskLocation, failed.ErrorCode, failed.Arguments);
                    break;
                case TaskPreparationUnsupported:
                    failureReason = "The selected TaskHost does not support task preparation.";
                    break;
            }
        }

        ProjectErrorUtilities.ThrowInvalidProject(
            _taskLocation,
            "TaskLoadFailure",
            _plan.TaskName,
            _plan.RegisteredAssemblyLocation,
            failureReason);
        return InternalError.Throw<PreparedRemoteTask>("Expected the task preparation failure to throw.");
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
        Acquired Host,
        long Handle,
        RemoteTaskDescriptor Descriptor);

    internal union PreparationOutcome(PreparedRemoteTask, TaskPreparationResult.Failed, TaskPreparationUnsupported);
}
