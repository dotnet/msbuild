// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.IO;
using Microsoft.Build.BackEnd;
using Microsoft.Build.CommandLine;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;

namespace Microsoft.Build.CommandLine.UnitTests;

public sealed class PreparedRemoteTaskCache_Tests(ITestOutputHelper output)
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
        HostPreparedTask first = cache.GetOrCreate(
            "ExampleTask",
            new TaskAssemblyReference.FilePath(assembly.Location),
            LoadTaskType);
        HostPreparedTask second = cache.GetOrCreate(
            "ExampleTask",
            new TaskAssemblyReference.FilePath(assembly.Location),
            LoadTaskType);
        HostPreparedTask assemblyNameRegistration = cache.GetOrCreate(
            "ExampleTask",
            new TaskAssemblyReference.AssemblyName(assembly.Location),
            LoadTaskType);

        loadCount.ShouldBe(2);
        second.Id.ShouldBe(first.Id);
        second.TaskType.ShouldBeSameAs(first.TaskType);
        second.Descriptor.ShouldBeSameAs(first.Descriptor);
        assemblyNameRegistration.Id.ShouldNotBe(first.Id);
        cache.GetForExecution(first.Id).ShouldBeSameAs(first);

        PreparedRemoteTaskCache newSession = new();
        Should.Throw<InvalidOperationException>(() => newSession.GetForExecution(first.Id));
        newSession.GetOrCreate("ExampleTask", new TaskAssemblyReference.FilePath(assembly.Location), LoadTaskType)
            .Descriptor.ShouldNotBeSameAs(first.Descriptor);
        loadCount.ShouldBe(3);

        LoadedType LoadTaskType()
        {
            loadCount++;
            return loadedType;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingAssemblyInvalidatesPreparedHandle(bool prepareAgainFirst)
    {
        using TestEnvironment env = TestEnvironment.Create(output);
        string path = env.CreateFile("task.dll", string.Empty).Path;
        Type taskType = typeof(RemoteTaskDescriptorBuilder_Tests.DescriptorTask);
        var assembly = taskType.Assembly;
        File.Copy(assembly.Location, path, overwrite: true);
        LoadedType loadedType = new(
            taskType,
            AssemblyLoadInfo.Create(null, path),
            assembly,
            typeof(Microsoft.Build.Framework.ITaskItem));
        PreparedRemoteTaskCache cache = new();
        TaskAssemblyReference reference = new TaskAssemblyReference.FilePath(path);
        HostPreparedTask first = cache.GetOrCreate("ExampleTask", reference, () => loadedType);

        File.Copy(typeof(PreparedRemoteTaskCache).Assembly.Location, path, overwrite: true);
        if (prepareAgainFirst)
        {
            Should.Throw<FileLoadException>(() => cache.GetOrCreate("ExampleTask", reference, () => loadedType));
        }
        else
        {
            Should.Throw<FileLoadException>(() => cache.GetForExecution(first.Id));
        }

        File.Copy(assembly.Location, path, overwrite: true);
        Should.Throw<InvalidOperationException>(() => cache.GetForExecution(first.Id));
        cache.GetOrCreate("ExampleTask", reference, () => loadedType).Id.ShouldNotBe(first.Id);
    }
}
