// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Reflection;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

namespace Microsoft.Build.CommandLine;

internal partial class OutOfProcTaskHostNode
{
    private readonly PreparedRemoteTaskCache _preparedRemoteTasks = new();

    private void HandleTaskHostPrepareTaskRequest(INodePacket packet)
    {
        if (packet is not TaskHostPrepareTaskRequest request)
        {
            InternalError.Throw($"Expected {nameof(TaskHostPrepareTaskRequest)}, received {packet.GetType().Name}.");
            return;
        }

        if (_nodeEndpoint.NegotiatedPacketVersion < NodePacketTypeExtensions.TaskPreparationMinVersion)
        {
            InternalError.Throw("Received a task preparation request from a peer without task preparation support.");
            return;
        }

        TaskAssemblyReference assemblyReference = request.AssemblyReference;
        TaskHostPrepareTaskResponse response;
        try
        {
            HostPreparedTask preparedTask = _preparedRemoteTasks.GetOrCreate(
                request.TaskName,
                assemblyReference,
                () => LoadTaskType(request.TaskName, assemblyReference));
            response = new TaskHostPrepareTaskResponse(
                request.RequestId,
                new TaskPreparationResult.Prepared(preparedTask.Id, preparedTask.Descriptor));
        }
        catch (Exception exception) when (!ExceptionHandling.IsCriticalException(exception))
        {
            Exception exceptionToReport = exception;
            if (exception is TargetInvocationException invocationException
                && invocationException.InnerException is Exception innerException)
            {
                exceptionToReport = innerException;
            }

            string failureDetails = ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword(
                "TaskHostPreparationFailureDetails",
                XMakeAttributes.GetCurrentMSBuildRuntime(),
                exceptionToReport.Message);

            response = new TaskHostPrepareTaskResponse(
                request.RequestId,
                new TaskPreparationResult.Failed(
                    "TaskInstantiationFailureError",
                    [request.TaskName, assemblyReference.Location, failureDetails]));
        }

        _nodeEndpoint.SendData(response);
    }

    private static LoadedType LoadTaskType(string taskName, TaskAssemblyReference assemblyReference)
    {
        if (assemblyReference is TaskAssemblyReference.FilePath file)
        {
            TaskFactoryUtilities.RegisterAssemblyResolveHandlersFromManifest(file.Path);
        }

        AssemblyLoadInfo loadInfo = assemblyReference switch
        {
            TaskAssemblyReference.FilePath filePath => AssemblyLoadInfo.Create(null, filePath.Path),
            TaskAssemblyReference.AssemblyName assemblyName => AssemblyLoadInfo.Create(assemblyName.Name, null),
        };

        TypeLoader typeLoader = TypeLoader.Create<ITask>();
        return typeLoader.Load(
            taskName,
            loadInfo,
            logWarning: static (format, args) => { },
            useTaskHost: false,
            taskHostParamsMatchCurrentProc: true)
            ?? throw new TypeLoadException($"Task '{taskName}' could not be found in '{assemblyReference.Location}'.");
    }
}
