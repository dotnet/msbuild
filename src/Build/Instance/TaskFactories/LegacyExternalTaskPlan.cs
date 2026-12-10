// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using Microsoft.Build.Framework;

namespace Microsoft.Build.BackEnd;

internal sealed class LegacyExternalTaskPlan(
    TaskHostParameters hostParameters,
    string taskName,
    string taskTypeName,
    string registeredAssemblyLocation,
    string taskAssemblyPath)
{
    internal TaskHostParameters HostParameters { get; } = hostParameters;
    internal string TaskName { get; } = taskName;
    internal string TaskTypeName { get; } = taskTypeName;
    internal string RegisteredAssemblyLocation { get; } = registeredAssemblyLocation;
    internal string TaskAssemblyPath { get; } = taskAssemblyPath;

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
