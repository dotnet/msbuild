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
        byte formatVersion = RemoteTaskDescriptorFormat.NegotiateVersion(1, 3);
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
                new RemoteTaskParameterDescriptor(
                    "Count",
                    "System.Int32",
                    RemoteTaskParameterKind.Primitive,
                    RemoteTaskParameterFlags.None,
                    formatVersion,
                    TypeCode.Int32),
                new RemoteTaskParameterDescriptor(
                    "DateOutput",
                    "System.DateOnly",
                    RemoteTaskParameterKind.OutputValueType,
                    RemoteTaskParameterFlags.Output,
                    formatVersion),
                new RemoteTaskParameterDescriptor(
                    "ItemOutput",
                    "Microsoft.Build.Framework.ITaskItem<System.DateOnly>",
                    RemoteTaskParameterKind.OutputTaskItem,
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
        deserialized.Parameters.Count.ShouldBe(5);
        deserialized.Parameters[0].Name.ShouldBe("Input");
        deserialized.Parameters[0].FormatVersion.ShouldBe(formatVersion);
        deserialized.Parameters[0].DeclaredTypeName.ShouldBe("System.String[]");
        deserialized.Parameters[0].Kind.ShouldBe(RemoteTaskParameterKind.String);
        deserialized.Parameters[0].Flags.ShouldBe(RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Required);
        deserialized.Parameters[1].Name.ShouldBe("Result");
        deserialized.Parameters[1].FormatVersion.ShouldBe(formatVersion);
        deserialized.Parameters[1].Kind.ShouldBe(RemoteTaskParameterKind.CustomItem);
        deserialized.Parameters[1].Flags.ShouldBe(RemoteTaskParameterFlags.Output);
        deserialized.Parameters[2].PrimitiveTypeCode.ShouldBe(TypeCode.Int32);
        deserialized.Parameters[3].Kind.ShouldBe(RemoteTaskParameterKind.OutputValueType);
        deserialized.Parameters[4].Kind.ShouldBe(RemoteTaskParameterKind.OutputTaskItem);
    }

    [Fact]
    public void VersionOneDescriptorKeepsItsOriginalPrimitiveWireShape()
    {
        RemoteTaskDescriptor descriptor = new(
            taskName: "ExampleTask",
            taskTypeName: "Example.Tasks.ExampleTask",
            assemblyPath: @"C:\Tasks\Example.Tasks.dll",
            moduleVersionId: "7d17654e-a5c6-40ce-a8c0-7de1de8de88f",
            parameters:
            [
                new RemoteTaskParameterDescriptor(
                    "Count",
                    "System.Int32",
                    RemoteTaskParameterKind.Primitive,
                    RemoteTaskParameterFlags.None,
                    formatVersion: 1),
            ],
            formatVersion: 1);

        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        ((ITranslatable)descriptor).Translate(writer);
        int sentinel = 42;
        writer.Translate(ref sentinel);

        stream.Position = 0;
        using ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.CreateSharedBuffer());
        RemoteTaskDescriptor deserialized = RemoteTaskDescriptor.FactoryForDeserialization(reader);
        int deserializedSentinel = 0;
        reader.Translate(ref deserializedSentinel);

        deserialized.FormatVersion.ShouldBe((byte)1);
        deserialized.Parameters[0].PrimitiveTypeCode.ShouldBe(TypeCode.Empty);
        deserializedSentinel.ShouldBe(42);
    }

    [Fact]
    public void TaskHostPrepareTaskRequest_RoundTripsIdentityAndDescriptorVersionRange()
    {
        TaskHostPrepareTaskRequest request = new(
            requestId: 42,
            taskName: "ExampleTask",
            assemblyReference: TaskAssemblyReference.FromAssemblyName("Example.Tasks, Version=1.2.3.4"),
            minimumDescriptorVersion: 1,
            maximumDescriptorVersion: 3);

        ITranslator writer = TranslationHelpers.GetWriteTranslator();
        writer.NegotiatedPacketVersion = NodePacketTypeExtensions.PacketVersion;
        ((ITranslatable)request).Translate(writer);
        ITranslator reader = TranslationHelpers.GetReadTranslator();
        reader.NegotiatedPacketVersion = NodePacketTypeExtensions.PacketVersion;
        TaskHostPrepareTaskRequest deserialized =
            (TaskHostPrepareTaskRequest)TaskHostPrepareTaskRequest.FactoryForDeserialization(reader);

        deserialized.RequestId.ShouldBe(request.RequestId);
        deserialized.TaskName.ShouldBe(request.TaskName);
        deserialized.AssemblyLocation.ShouldBe(request.AssemblyLocation);
        deserialized.AssemblyReference.Kind.ShouldBe(TaskAssemblyReferenceKind.AssemblyName);
        deserialized.MinimumDescriptorVersion.ShouldBe((byte)1);
        deserialized.MaximumDescriptorVersion.ShouldBe((byte)3);
        NodePacketTypeExtensions.TaskPreparationMinVersion.ShouldBe((byte)9);
        NodePacketTypeExtensions.AssemblyNameTaskPreparationMinVersion.ShouldBe((byte)10);
        NodePacketTypeExtensions.PacketVersion.ShouldBe(NodePacketTypeExtensions.AssemblyNameTaskPreparationMinVersion);
        ((byte)request.Type).ShouldBe((byte)0x17);
    }

    [Fact]
    public void TaskHostPrepareTaskRequest_Version9KeepsFilePathWireShape()
    {
        TaskHostPrepareTaskRequest request = new(
            requestId: 42,
            taskName: "ExampleTask",
            assemblyLocation: "Example.Tasks.dll",
            minimumDescriptorVersion: 1,
            maximumDescriptorVersion: 3);

        ITranslator writer = TranslationHelpers.GetWriteTranslator();
        writer.NegotiatedPacketVersion = NodePacketTypeExtensions.TaskPreparationMinVersion;
        ((ITranslatable)request).Translate(writer);
        ITranslator reader = TranslationHelpers.GetReadTranslator();
        reader.NegotiatedPacketVersion = NodePacketTypeExtensions.TaskPreparationMinVersion;
        TaskHostPrepareTaskRequest deserialized =
            (TaskHostPrepareTaskRequest)TaskHostPrepareTaskRequest.FactoryForDeserialization(reader);

        deserialized.AssemblyReference.Kind.ShouldBe(TaskAssemblyReferenceKind.FilePath);
        deserialized.AssemblyLocation.ShouldBe(request.AssemblyLocation);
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

    [Fact]
    public void RemoteTaskParameterDescriptor_RequiresPrimitiveTypeCodeOnlyForPrimitiveKind()
    {
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Input",
                "System.Int32",
                RemoteTaskParameterKind.Primitive,
                RemoteTaskParameterFlags.None));
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Input",
                "System.String",
                RemoteTaskParameterKind.String,
                RemoteTaskParameterFlags.None,
                primitiveTypeCode: TypeCode.Int32));

        RemoteTaskParameterDescriptor versionOnePrimitive = new(
            "Input",
            "System.Int32",
            RemoteTaskParameterKind.Primitive,
            RemoteTaskParameterFlags.None,
            formatVersion: 1);
        versionOnePrimitive.PrimitiveTypeCode.ShouldBe(TypeCode.Empty);
    }

    [Fact]
    public void RemoteTaskParameterDescriptor_RequiresVersionThreeAndOutputFlagForOpaqueOutputKinds()
    {
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Output",
                "System.DateOnly",
                RemoteTaskParameterKind.OutputValueType,
                RemoteTaskParameterFlags.Output,
                formatVersion: 2));
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Output",
                "System.DateOnly",
                RemoteTaskParameterKind.OutputValueType,
                RemoteTaskParameterFlags.None,
                formatVersion: 3));
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Output",
                "System.DateOnly",
                RemoteTaskParameterKind.OutputTaskItem,
                RemoteTaskParameterFlags.None,
                formatVersion: 3));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1, 255, 3)]
    [InlineData(2, 255, 3)]
    [InlineData(3, 255, 3)]
    public void RemoteTaskDescriptor_NegotiatesHighestCommonFormat(byte minimumVersion, byte maximumVersion, byte expectedVersion)
    {
        RemoteTaskDescriptorFormat.NegotiateVersion(minimumVersion, maximumVersion).ShouldBe(expectedVersion);
    }

    [Fact]
    public void RemoteTaskDescriptor_RejectsInvalidVersionRange()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => RemoteTaskDescriptorFormat.NegotiateVersion(2, 1));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 4)]
    public void RemoteTaskDescriptor_RejectsPeersWithoutACommonFormat(byte minimumVersion, byte maximumVersion)
    {
        Should.Throw<NotSupportedException>(() =>
            RemoteTaskDescriptorFormat.NegotiateVersion(minimumVersion, maximumVersion));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 4)]
    [InlineData(false, 0)]
    [InlineData(false, 4)]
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
