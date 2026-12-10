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

        TaskHostPrepareTaskResponse response;
        try
        {
            byte descriptorFormatVersion = RemoteTaskDescriptorFormat.NegotiateVersion(
                request.MinimumDescriptorVersion,
                request.MaximumDescriptorVersion);
            HostPreparedTask preparedTask = _preparedRemoteTasks.GetOrCreate(
                request.TaskName,
                request.AssemblyReference,
                descriptorFormatVersion,
                () => LoadTaskType(request.TaskName, request.AssemblyReference));
            response = new TaskHostPrepareTaskResponse(request.RequestId, preparedTask.Id, preparedTask.Descriptor);
        }
        catch (Exception exception) when (!ExceptionHandling.IsCriticalException(exception))
        {
            Exception exceptionToReport = exception;
            if (exception is TargetInvocationException invocationException
                && invocationException.InnerException is Exception innerException)
            {
                exceptionToReport = innerException;
            }
            response = new TaskHostPrepareTaskResponse(
                request.RequestId,
                "TaskInstantiationFailureError",
                [request.TaskName, request.AssemblyLocation, exceptionToReport.Message]);
        }

        _nodeEndpoint.SendData(response);
    }

    private static LoadedType LoadTaskType(string taskName, TaskAssemblyReference assemblyReference)
    {
        AssemblyLoadInfo loadInfo = assemblyReference.Kind switch
        {
            TaskAssemblyReferenceKind.FilePath => AssemblyLoadInfo.Create(null, assemblyReference.Value),
            TaskAssemblyReferenceKind.AssemblyName => AssemblyLoadInfo.Create(assemblyReference.Value, null),
            _ => throw new ArgumentOutOfRangeException(nameof(assemblyReference)),
        };

        if (assemblyReference.Kind == TaskAssemblyReferenceKind.FilePath)
        {
            TaskFactoryUtilities.RegisterAssemblyResolveHandlersFromManifest(assemblyReference.Value);
        }

        TypeLoader typeLoader = TypeLoader.Create<ITask>();
        return typeLoader.Load(
            taskName,
            loadInfo,
            logWarning: static (format, args) => { },
            useTaskHost: false,
            taskHostParamsMatchCurrentProc: true)
            ?? throw new TypeLoadException($"Task '{taskName}' could not be found in '{assemblyReference.Value}'.");
    }
}
