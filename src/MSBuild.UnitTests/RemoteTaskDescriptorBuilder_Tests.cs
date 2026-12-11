// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.IO;
using System.Linq;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.CommandLine.UnitTests;

public sealed class RemoteTaskDescriptorBuilder_Tests
{
    [Fact]
    public void Create_DescribesTaskParametersWithoutRetainingRuntimeTypes()
    {
        Type taskType = typeof(DescriptorTask);
        var assembly = taskType.Assembly;
        LoadedType loadedType = new(
            taskType,
            AssemblyLoadInfo.Create(null, assembly.Location),
            assembly,
            typeof(ITaskItem));

        RemoteTaskDescriptor descriptor = RemoteTaskDescriptorBuilder.Create("ExampleTask", loadedType);

        descriptor.TaskName.ShouldBe("ExampleTask");
        descriptor.TaskTypeName.ShouldBe(taskType.FullName);
        descriptor.AssemblyPath.ShouldBe(loadedType.Path);
        descriptor.ModuleVersionId.ShouldBe(assembly.ManifestModule.ModuleVersionId.ToString("D"));
        int expectedParameterCount = 9;
#if NET
        expectedParameterCount += 2;
#endif
        descriptor.Parameters.Count.ShouldBe(expectedParameterCount);

        GetParameter(descriptor, nameof(DescriptorTask.Names)).ShouldSatisfyAllConditions(
            parameter => (parameter.Kind is RemoteTaskParameterKind.String).ShouldBeTrue(),
            parameter => parameter.Flags.ShouldBe(RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Required));
        GetParameter(descriptor, nameof(DescriptorTask.Items)).ShouldSatisfyAllConditions(
            parameter => (parameter.Kind is RemoteTaskParameterKind.TaskItem).ShouldBeTrue(),
            parameter => parameter.Flags.ShouldBe(RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Output));
        (GetParameter(descriptor, nameof(DescriptorTask.TypedItem)).Kind is RemoteTaskParameterKind.CustomItem).ShouldBeTrue();
        (GetParameter(descriptor, nameof(DescriptorTask.Location)).Kind is RemoteTaskParameterKind.Path).ShouldBeTrue();
        (GetParameter(descriptor, nameof(DescriptorTask.Count)).Kind is RemoteTaskParameterKind.Primitive { Code: TypeCode.Int32 }).ShouldBeTrue();
        (GetParameter(descriptor, nameof(DescriptorTask.Mode)).Kind is RemoteTaskParameterKind.Enum).ShouldBeTrue();
        (GetParameter(descriptor, nameof(DescriptorTask.Unsupported)).Kind is RemoteTaskParameterKind.Unsupported).ShouldBeTrue();
        GetParameter(descriptor, nameof(DescriptorTask.ReadOnly)).Flags.ShouldBe(RemoteTaskParameterFlags.ReadOnly);
        GetParameter(descriptor, nameof(DescriptorTask.Matrix)).ShouldSatisfyAllConditions(
            parameter => (parameter.Kind is RemoteTaskParameterKind.Unsupported).ShouldBeTrue(),
            parameter => parameter.Flags.ShouldBe(RemoteTaskParameterFlags.Vector));
#if NET
        (GetParameter(descriptor, nameof(DescriptorTask.DateOutput)).Kind is RemoteTaskParameterKind.OutputValueType).ShouldBeTrue();
        (GetParameter(descriptor, nameof(DescriptorTask.TypedDateOutput)).Kind is RemoteTaskParameterKind.OutputTaskItem).ShouldBeTrue();
#endif
    }

    private static RemoteTaskParameterDescriptor GetParameter(RemoteTaskDescriptor descriptor, string name)
        => descriptor.Parameters.Single(parameter => parameter.Name == name);

    public sealed class DescriptorTask
    {
        [Required]
        public string[] Names { get; set; } = [];

        [Output]
        public ITaskItem[] Items { get; set; } = [];

        public ITaskItem<int> TypedItem { get; set; } = new TaskItem<int>();

        public FileInfo Location { get; set; } = new("file.txt");

        public int Count { get; set; }

        public DayOfWeek Mode { get; set; }

        public Guid Unsupported { get; set; }

        public string ReadOnly => string.Empty;

        public int[,] Matrix { get; set; } = new int[0, 0];

#if NET
        [Output]
        public DateOnly DateOutput { get; set; }

        [Output]
        public ITaskItem<DateOnly> TypedDateOutput { get; set; } = new TaskItem<DateOnly>();
#endif
    }
}
