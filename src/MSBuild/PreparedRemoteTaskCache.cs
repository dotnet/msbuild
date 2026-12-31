// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework.Utilities;
using Microsoft.Build.Shared;

namespace Microsoft.Build.CommandLine;

internal sealed class PreparedRemoteTaskCache
{
    private readonly object _lock = new();
    private readonly Dictionary<(string TaskName, TaskAssemblyReference AssemblyReference), HostPreparedTask> _tasksByRegistration = [];
    private readonly Dictionary<long, HostPreparedTask> _tasksById = [];
    private long _nextTaskId;

    internal HostPreparedTask GetOrCreate(
        string taskName,
        TaskAssemblyReference assemblyReference,
        Func<LoadedType> loadTaskType)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentNullException.ThrowIfNull(loadTaskType);

        var registrationKey = (taskName, assemblyReference);
        lock (_lock)
        {
            if (_tasksByRegistration.TryGetValue(registrationKey, out HostPreparedTask? existingTask))
            {
                if (MatchesAssemblyOnDisk(existingTask))
                {
                    return existingTask;
                }

                Invalidate(existingTask);
            }

            LoadedType taskType = loadTaskType();
            string assemblyPath = assemblyReference is TaskAssemblyReference.FilePath file ? file.Path : taskType.Path;
            RemoteTaskDescriptor descriptor = RemoteTaskDescriptorBuilder.Create(taskName, taskType);
            HostPreparedTask preparedTask = new(++_nextTaskId, taskType, descriptor, assemblyReference, assemblyPath);
            if (!MatchesAssemblyOnDisk(preparedTask))
            {
                // The runtime loader can still return the old assembly after its file is replaced.
                throw AssemblyChanged(assemblyPath);
            }

            _tasksByRegistration.Add(registrationKey, preparedTask);
            _tasksById.Add(preparedTask.Id, preparedTask);
            return preparedTask;
        }
    }

    internal HostPreparedTask GetForExecution(long taskId)
    {
        lock (_lock)
        {
            if (!_tasksById.TryGetValue(taskId, out HostPreparedTask? preparedTask))
            {
                throw new InvalidOperationException($"Prepared task handle {taskId} is not valid for this TaskHost session.");
            }

            if (!MatchesAssemblyOnDisk(preparedTask))
            {
                Invalidate(preparedTask);
                throw AssemblyChanged(preparedTask.AssemblyPath);
            }

            return preparedTask;
        }
    }

    private void Invalidate(HostPreparedTask task)
    {
        _tasksByRegistration.Remove((task.Descriptor.TaskName, task.AssemblyReference));
        _tasksById.Remove(task.Id);
    }

    private static bool MatchesAssemblyOnDisk(HostPreparedTask task)
    {
        using FileStream stream = File.OpenRead(task.AssemblyPath);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();
        return reader.GetGuid(reader.GetModuleDefinition().Mvid) == task.TaskType.LoadedAssembly.ManifestModule.ModuleVersionId;
    }

    private static FileLoadException AssemblyChanged(string path)
        => new(MessageFormatter.Format(AssemblyResources.GetString("PreparedTaskAssemblyChanged"), path), path);
}

internal sealed record HostPreparedTask(
    long Id,
    LoadedType TaskType,
    RemoteTaskDescriptor Descriptor,
    TaskAssemblyReference AssemblyReference,
    string AssemblyPath);
