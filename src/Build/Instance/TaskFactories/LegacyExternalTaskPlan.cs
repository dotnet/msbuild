// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

namespace Microsoft.Build.BackEnd;

internal abstract record ExternalTaskPlan(
    TaskHostParameters HostParameters,
    string TaskName,
    string TaskTypeName,
    string RegisteredAssemblyLocation,
    string TaskAssemblyLocation);

internal sealed record LegacyExternalTaskPlan(
    TaskHostParameters hostParameters,
    string taskName,
    string taskTypeName,
    string registeredAssemblyLocation,
    string taskAssemblyLocation)
    : ExternalTaskPlan(hostParameters, taskName, taskTypeName, registeredAssemblyLocation, taskAssemblyLocation)
{
    internal static LegacyExternalTaskPlan FromTaskType(
        TaskHostParameters hostParameters,
        Type taskType,
        string registeredAssemblyLocation)
    {
        ArgumentNullException.ThrowIfNull(taskType);
        ArgumentNullException.ThrowIfNull(registeredAssemblyLocation);

        string? taskTypeName = taskType.FullName;
        ArgumentException.ThrowIfNullOrEmpty(taskTypeName);

        // Inline tasks loaded from bytes do not have an assembly location.
        string loadedAssemblyLocation = taskType.Assembly.Location;
        return new LegacyExternalTaskPlan(
            hostParameters,
            taskType.Name,
            taskTypeName,
            registeredAssemblyLocation,
            string.IsNullOrEmpty(loadedAssemblyLocation) ? registeredAssemblyLocation : loadedAssemblyLocation);
    }
}

internal sealed record PreparedExternalTaskPlan(
    TaskHostParameters hostParameters,
    string taskName,
    string registeredAssemblyLocation,
    TaskAssemblyReference AssemblyReference)
    : ExternalTaskPlan(hostParameters, taskName, taskName, registeredAssemblyLocation, AssemblyReference.Value)
{
    internal static PreparedExternalTaskPlan FromRegistration(
        TaskHostParameters hostParameters,
        string taskName,
        AssemblyLoadInfo loadInfo)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentNullException.ThrowIfNull(loadInfo);

        TaskAssemblyReference assemblyReference = loadInfo.AssemblyName is string assemblyName
            ? TaskAssemblyReference.FromAssemblyName(assemblyName)
            : TaskAssemblyReference.FromFilePath(loadInfo.AssemblyFile);

        return new PreparedExternalTaskPlan(hostParameters, taskName, loadInfo.AssemblyLocation, assemblyReference);
    }
}
