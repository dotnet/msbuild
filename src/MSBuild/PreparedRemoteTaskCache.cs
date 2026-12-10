// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Shared;

namespace Microsoft.Build.CommandLine;

internal sealed class PreparedRemoteTaskCache
{
    private readonly object _lock = new();
    private readonly Dictionary<(string TaskName, TaskAssemblyReference AssemblyReference, byte DescriptorFormatVersion), HostPreparedTask> _tasksByRegistration = [];
    private readonly Dictionary<long, HostPreparedTask> _tasksById = [];
    private long _nextTaskId;

    internal HostPreparedTask GetOrCreate(
        string taskName,
        TaskAssemblyReference assemblyReference,
        byte descriptorFormatVersion,
        Func<LoadedType> loadTaskType)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentNullException.ThrowIfNull(assemblyReference);
        ArgumentNullException.ThrowIfNull(loadTaskType);

        RemoteTaskDescriptorFormat.ValidateVersion(descriptorFormatVersion);
        var registrationKey = (taskName, assemblyReference, descriptorFormatVersion);
        lock (_lock)
        {
            if (_tasksByRegistration.TryGetValue(registrationKey, out HostPreparedTask? existingTask))
            {
                return existingTask;
            }

            LoadedType taskType = loadTaskType();
            RemoteTaskDescriptor descriptor = RemoteTaskDescriptorBuilder.Create(taskName, taskType, descriptorFormatVersion);
            HostPreparedTask preparedTask = new(++_nextTaskId, taskType, descriptor);
            _tasksByRegistration.Add(registrationKey, preparedTask);
            _tasksById.Add(preparedTask.Id, preparedTask);
            return preparedTask;
        }
    }

    internal bool TryGet(long taskId, out HostPreparedTask? preparedTask)
    {
        lock (_lock)
        {
            return _tasksById.TryGetValue(taskId, out preparedTask);
        }
    }
}

internal sealed record HostPreparedTask(long Id, LoadedType TaskType, RemoteTaskDescriptor Descriptor);
