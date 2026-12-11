// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

namespace Microsoft.Build.BackEnd;

internal union ExternalTaskPlan(LegacyExternalTaskPlan, PreparedExternalTaskPlan)
{
    internal TaskHostParameters HostParameters => this switch
    {
        LegacyExternalTaskPlan legacy => legacy.HostParameters,
        PreparedExternalTaskPlan prepared => prepared.HostParameters,
    };

    internal string TaskName => this switch
    {
        LegacyExternalTaskPlan legacy => legacy.TaskName,
        PreparedExternalTaskPlan prepared => prepared.TaskName,
    };

    internal string TaskTypeName => this switch
    {
        LegacyExternalTaskPlan legacy => legacy.TaskTypeName,
        PreparedExternalTaskPlan prepared => prepared.TaskName,
    };

    internal string RegisteredAssemblyLocation => this switch
    {
        LegacyExternalTaskPlan legacy => legacy.RegisteredAssemblyLocation,
        PreparedExternalTaskPlan prepared => prepared.RegisteredAssemblyLocation,
    };

    internal string TaskAssemblyLocation => this switch
    {
        LegacyExternalTaskPlan legacy => legacy.TaskAssemblyLocation,
        PreparedExternalTaskPlan prepared => prepared.AssemblyReference.Location,
    };
}

internal sealed record LegacyExternalTaskPlan(
    TaskHostParameters HostParameters,
    string TaskName,
    string TaskTypeName,
    string RegisteredAssemblyLocation,
    string TaskAssemblyLocation)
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
    TaskHostParameters HostParameters,
    string TaskName,
    string RegisteredAssemblyLocation,
    TaskAssemblyReference AssemblyReference)
{
    internal static PreparedExternalTaskPlan FromRegistration(
        TaskHostParameters hostParameters,
        string taskName,
        AssemblyLoadInfo loadInfo)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentNullException.ThrowIfNull(loadInfo);

        TaskAssemblyReference assemblyReference = loadInfo.AssemblyName is string assemblyName
            ? new TaskAssemblyReference.AssemblyName(assemblyName)
            : new TaskAssemblyReference.FilePath(loadInfo.AssemblyFile);

        return new PreparedExternalTaskPlan(hostParameters, taskName, loadInfo.AssemblyLocation, assemblyReference);
    }
}
