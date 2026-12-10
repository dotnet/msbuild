// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using Microsoft.Build.BackEnd;
using Microsoft.Build.CommandLine;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.CommandLine.UnitTests;

public sealed class PreparedRemoteTaskCache_Tests
{
    [Fact]
    public void GetOrCreate_PreparesRegistrationOnceAndReturnsSessionHandle()
    {
        Type taskType = typeof(RemoteTaskDescriptorBuilder_Tests.DescriptorTask);
        var assembly = taskType.Assembly;
        LoadedType loadedType = new(
            taskType,
            AssemblyLoadInfo.Create(null, assembly.Location),
            assembly,
            typeof(Microsoft.Build.Framework.ITaskItem));
        PreparedRemoteTaskCache cache = new();
        int loadCount = 0;
        TaskAssemblyReference assemblyReference = TaskAssemblyReference.FromFilePath(assembly.Location);

        HostPreparedTask first = cache.GetOrCreate(
            "ExampleTask",
            assemblyReference,
            RemoteTaskDescriptorFormat.CurrentVersion,
            LoadTaskType);
        HostPreparedTask second = cache.GetOrCreate(
            "ExampleTask",
            assemblyReference,
            RemoteTaskDescriptorFormat.CurrentVersion,
            LoadTaskType);
        HostPreparedTask assemblyNameRegistration = cache.GetOrCreate(
            "ExampleTask",
            TaskAssemblyReference.FromAssemblyName(assembly.Location),
            RemoteTaskDescriptorFormat.CurrentVersion,
            LoadTaskType);

        loadCount.ShouldBe(2);
        second.Id.ShouldBe(first.Id);
        second.TaskType.ShouldBeSameAs(first.TaskType);
        second.Descriptor.ShouldBeSameAs(first.Descriptor);
        assemblyNameRegistration.Id.ShouldNotBe(first.Id);
        cache.TryGet(first.Id, out HostPreparedTask? storedTask).ShouldBeTrue();
        storedTask.ShouldBeSameAs(first);

        LoadedType LoadTaskType()
        {
            loadCount++;
            return loadedType;
        }
    }
}
