// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.IO;
using Microsoft.Build.BackEnd;
using Microsoft.Build.UnitTests.BackEnd;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests.BackEnd;

public class RemoteTaskDescriptor_Tests
{
    [Fact]
    public void RemoteTaskDescriptor_RoundTripsPortableParameterMetadata()
    {
        byte formatVersion = RemoteTaskDescriptorFormat.NegotiateVersion(1, 2);
        RemoteTaskDescriptor descriptor = new(
            taskName: "ExampleTask",
            taskTypeName: "Example.Tasks.ExampleTask",
            assemblyPath: @"C:\Tasks\Example.Tasks.dll",
            moduleVersionId: "7d17654e-a5c6-40ce-a8c0-7de1de8de88f",
            parameters:
            [
                new RemoteTaskParameterDescriptor(
                    "Input",
                    "System.String[]",
                    RemoteTaskParameterKind.String,
                    RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Required,
                    formatVersion),
                new RemoteTaskParameterDescriptor(
                    "Result",
                    "Example.Tasks.Result",
                    RemoteTaskParameterKind.CustomItem,
                    RemoteTaskParameterFlags.Output,
                    formatVersion),
            ],
            formatVersion: formatVersion);

        ((ITranslatable)descriptor).Translate(TranslationHelpers.GetWriteTranslator());
        RemoteTaskDescriptor deserialized = RemoteTaskDescriptor.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.FormatVersion.ShouldBe(formatVersion);
        deserialized.TaskName.ShouldBe(descriptor.TaskName);
        deserialized.TaskTypeName.ShouldBe(descriptor.TaskTypeName);
        deserialized.AssemblyPath.ShouldBe(descriptor.AssemblyPath);
        deserialized.ModuleVersionId.ShouldBe(descriptor.ModuleVersionId);
        deserialized.Parameters.Count.ShouldBe(2);
        deserialized.Parameters[0].Name.ShouldBe("Input");
        deserialized.Parameters[0].FormatVersion.ShouldBe(formatVersion);
        deserialized.Parameters[0].DeclaredTypeName.ShouldBe("System.String[]");
        deserialized.Parameters[0].Kind.ShouldBe(RemoteTaskParameterKind.String);
        deserialized.Parameters[0].Flags.ShouldBe(RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Required);
        deserialized.Parameters[1].Name.ShouldBe("Result");
        deserialized.Parameters[1].FormatVersion.ShouldBe(formatVersion);
        deserialized.Parameters[1].Kind.ShouldBe(RemoteTaskParameterKind.CustomItem);
        deserialized.Parameters[1].Flags.ShouldBe(RemoteTaskParameterFlags.Output);
    }

    [Fact]
    public void TaskHostPrepareTaskRequest_RoundTripsIdentityAndDescriptorVersionRange()
    {
        TaskHostPrepareTaskRequest request = new(
            requestId: 42,
            taskName: "ExampleTask",
            assemblyLocation: @"C:\Tasks\Example.Tasks.dll",
            minimumDescriptorVersion: 1,
            maximumDescriptorVersion: 3);

        ((ITranslatable)request).Translate(TranslationHelpers.GetWriteTranslator());
        TaskHostPrepareTaskRequest deserialized =
            (TaskHostPrepareTaskRequest)TaskHostPrepareTaskRequest.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.RequestId.ShouldBe(request.RequestId);
        deserialized.TaskName.ShouldBe(request.TaskName);
        deserialized.AssemblyLocation.ShouldBe(request.AssemblyLocation);
        deserialized.MinimumDescriptorVersion.ShouldBe((byte)1);
        deserialized.MaximumDescriptorVersion.ShouldBe((byte)3);
        NodePacketTypeExtensions.TaskPreparationMinVersion.ShouldBe((byte)9);
        NodePacketTypeExtensions.PacketVersion.ShouldBe(NodePacketTypeExtensions.TaskPreparationMinVersion);
        ((byte)request.Type).ShouldBe((byte)0x17);
    }

    [Fact]
    public void TaskHostPrepareTaskResponse_RoundTripsPreparedDescriptorAndHandle()
    {
        RemoteTaskDescriptor descriptor = new(
            taskName: "ExampleTask",
            taskTypeName: "Example.Tasks.ExampleTask",
            assemblyPath: @"C:\Tasks\Example.Tasks.dll",
            moduleVersionId: "7d17654e-a5c6-40ce-a8c0-7de1de8de88f",
            parameters: []);
        TaskHostPrepareTaskResponse response = new(42, 17, descriptor);

        ((ITranslatable)response).Translate(TranslationHelpers.GetWriteTranslator());
        TaskHostPrepareTaskResponse deserialized =
            (TaskHostPrepareTaskResponse)TaskHostPrepareTaskResponse.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.RequestId.ShouldBe(42);
        deserialized.PreparedTaskId.ShouldBe(17);
        deserialized.Descriptor.ShouldNotBeNull();
        deserialized.Descriptor!.TaskTypeName.ShouldBe(descriptor.TaskTypeName);
        deserialized.ErrorCode.ShouldBeEmpty();
        deserialized.ErrorArguments.ShouldBeEmpty();
        ((byte)response.Type).ShouldBe((byte)0x18);
    }

    [Fact]
    public void TaskHostPrepareTaskResponse_RoundTripsStructuredFailure()
    {
        TaskHostPrepareTaskResponse response = new(
            42,
            "TaskInstantiationFailureError",
            ["ExampleTask", @"C:\Tasks\Example.Tasks.dll", string.Empty]);

        ((ITranslatable)response).Translate(TranslationHelpers.GetWriteTranslator());
        TaskHostPrepareTaskResponse deserialized =
            (TaskHostPrepareTaskResponse)TaskHostPrepareTaskResponse.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.RequestId.ShouldBe(42);
        deserialized.PreparedTaskId.ShouldBe(0);
        deserialized.Descriptor.ShouldBeNull();
        deserialized.ErrorCode.ShouldBe("TaskInstantiationFailureError");
        deserialized.ErrorArguments.ShouldBe(["ExampleTask", @"C:\Tasks\Example.Tasks.dll", string.Empty]);
    }

    [Fact]
    public void TaskHostPrepareTaskResponse_RejectsIncompleteFailureBeforeWriting()
    {
        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        TaskHostPrepareTaskResponse response = new();

        Should.Throw<InvalidDataException>(() => response.Translate(writer));

        stream.Length.ShouldBe(0);
    }

    [Fact]
    public void RemoteTaskParameterDescriptor_RejectsUnknownKinds()
    {
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Input",
                "Example.Unknown",
                (RemoteTaskParameterKind)int.MaxValue,
                RemoteTaskParameterFlags.None));
    }

    [Fact]
    public void RemoteTaskParameterDescriptor_RejectsUnknownFlags()
    {
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Input",
                "System.String",
                RemoteTaskParameterKind.String,
                (RemoteTaskParameterFlags)int.MaxValue));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 255)]
    public void RemoteTaskDescriptor_NegotiatesHighestCommonFormat(byte minimumVersion, byte maximumVersion)
    {
        RemoteTaskDescriptorFormat.NegotiateVersion(minimumVersion, maximumVersion).ShouldBe((byte)1);
    }

    [Fact]
    public void RemoteTaskDescriptor_RejectsInvalidVersionRange()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => RemoteTaskDescriptorFormat.NegotiateVersion(2, 1));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 2)]
    public void RemoteTaskDescriptor_RejectsPeersWithoutACommonFormat(byte minimumVersion, byte maximumVersion)
    {
        Should.Throw<NotSupportedException>(() =>
            RemoteTaskDescriptorFormat.NegotiateVersion(minimumVersion, maximumVersion));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    public void RemoteTaskDescriptor_RejectsUnsupportedFormatBeforeReadingPayload(bool parameterDescriptor, byte version)
    {
        using MemoryStream stream = new();
        stream.WriteByte(version);
        stream.WriteByte(0xFF);
        stream.Position = 0;
        using ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.PoolingBuffer);

        Should.Throw<NotSupportedException>(() =>
        {
            if (parameterDescriptor)
            {
                new RemoteTaskParameterDescriptor().Translate(reader);
            }
            else
            {
                RemoteTaskDescriptor.FactoryForDeserialization(reader);
            }
        });

        stream.Position.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemoteTaskDescriptor_RejectsInvalidPayloadBeforeWriting(bool parameterDescriptor)
    {
        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        ITranslatable descriptor = parameterDescriptor
            ? new RemoteTaskParameterDescriptor()
            : new RemoteTaskDescriptor();

        Should.Throw<InvalidDataException>(() => descriptor.Translate(writer));

        stream.Length.ShouldBe(0);
    }
}
