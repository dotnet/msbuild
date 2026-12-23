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
                    new RemoteTaskParameterKind.String(),
                    RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Required),
                new RemoteTaskParameterDescriptor(
                    "Result",
                    "Example.Tasks.Result",
                    new RemoteTaskParameterKind.CustomItem(),
                    RemoteTaskParameterFlags.Output),
                new RemoteTaskParameterDescriptor(
                    "Count",
                    "System.Int32",
                    new RemoteTaskParameterKind.Primitive(TypeCode.Int32),
                    RemoteTaskParameterFlags.None),
                new RemoteTaskParameterDescriptor(
                    "DateOutput",
                    "System.DateOnly",
                    new RemoteTaskParameterKind.OutputValueType(),
                    RemoteTaskParameterFlags.Output),
                new RemoteTaskParameterDescriptor(
                    "ItemOutput",
                    "Microsoft.Build.Framework.ITaskItem<System.DateOnly>",
                    new RemoteTaskParameterKind.OutputTaskItem(),
                    RemoteTaskParameterFlags.Output),
            ]);

        ((ITranslatable)descriptor).Translate(TranslationHelpers.GetWriteTranslator());
        RemoteTaskDescriptor deserialized = RemoteTaskDescriptor.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.TaskName.ShouldBe(descriptor.TaskName);
        deserialized.TaskTypeName.ShouldBe(descriptor.TaskTypeName);
        deserialized.AssemblyPath.ShouldBe(descriptor.AssemblyPath);
        deserialized.ModuleVersionId.ShouldBe(descriptor.ModuleVersionId);
        deserialized.Parameters.Count.ShouldBe(5);
        deserialized.Parameters[0].Name.ShouldBe("Input");
        deserialized.Parameters[0].DeclaredTypeName.ShouldBe("System.String[]");
        (deserialized.Parameters[0].Kind is RemoteTaskParameterKind.String).ShouldBeTrue();
        deserialized.Parameters[0].Flags.ShouldBe(RemoteTaskParameterFlags.Vector | RemoteTaskParameterFlags.Required);
        deserialized.Parameters[1].Name.ShouldBe("Result");
        (deserialized.Parameters[1].Kind is RemoteTaskParameterKind.CustomItem).ShouldBeTrue();
        deserialized.Parameters[1].Flags.ShouldBe(RemoteTaskParameterFlags.Output);
        (deserialized.Parameters[2].Kind is RemoteTaskParameterKind.Primitive { Code: TypeCode.Int32 }).ShouldBeTrue();
        (deserialized.Parameters[3].Kind is RemoteTaskParameterKind.OutputValueType).ShouldBeTrue();
        (deserialized.Parameters[4].Kind is RemoteTaskParameterKind.OutputTaskItem).ShouldBeTrue();
    }

    [Fact]
    public void PrimitiveParameterSerializesItsTypeCode()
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
                    new RemoteTaskParameterKind.Primitive(TypeCode.Int32),
                    RemoteTaskParameterFlags.None),
            ]);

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

        (deserialized.Parameters[0].Kind is RemoteTaskParameterKind.Primitive { Code: TypeCode.Int32 }).ShouldBeTrue();
        deserializedSentinel.ShouldBe(42);
    }

    [Fact]
    public void TaskHostPrepareTaskRequest_WritesOnlyTaggedIdentity()
    {
        TaskHostPrepareTaskRequest request = new(
            requestId: 42,
            taskName: "ExampleTask",
            assemblyReference: new TaskAssemblyReference.AssemblyName("Example.Tasks, Version=1.2.3.4"));

        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        writer.NegotiatedPacketVersion = NodePacketTypeExtensions.TaskPreparationMinVersion;
        request.Translate(writer);

        stream.Position = 0;
        using ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.PoolingBuffer);
        int requestId = 0;
        string taskName = string.Empty;
        byte referenceKind = 0;
        string location = string.Empty;
        reader.Translate(ref requestId);
        reader.Translate(ref taskName);
        reader.Translate(ref referenceKind);
        reader.Translate(ref location);
        requestId.ShouldBe(42);
        taskName.ShouldBe("ExampleTask");
        referenceKind.ShouldBe((byte)1);
        location.ShouldBe("Example.Tasks, Version=1.2.3.4");
        stream.Position.ShouldBe(stream.Length);
    }

    [Fact]
    public void TaskHostPrepareTaskRequest_RoundTripsFilePathReference()
    {
        TaskHostPrepareTaskRequest request = new(
            requestId: 42,
            taskName: "ExampleTask",
            assemblyReference: new TaskAssemblyReference.FilePath("Example.Tasks.dll"));

        ITranslator writer = TranslationHelpers.GetWriteTranslator();
        writer.NegotiatedPacketVersion = NodePacketTypeExtensions.PacketVersion;
        ((ITranslatable)request).Translate(writer);
        ITranslator reader = TranslationHelpers.GetReadTranslator();
        reader.NegotiatedPacketVersion = NodePacketTypeExtensions.PacketVersion;
        TaskHostPrepareTaskRequest deserialized =
            (TaskHostPrepareTaskRequest)TaskHostPrepareTaskRequest.FactoryForDeserialization(reader);

        (deserialized.AssemblyReference is TaskAssemblyReference.FilePath { Path: "Example.Tasks.dll" }).ShouldBeTrue();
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
        TaskHostPrepareTaskResponse response = new(42, new TaskPreparationResult.Prepared(17, descriptor));

        ((ITranslatable)response).Translate(TranslationHelpers.GetWriteTranslator());
        TaskHostPrepareTaskResponse deserialized =
            (TaskHostPrepareTaskResponse)TaskHostPrepareTaskResponse.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.RequestId.ShouldBe(42);
        var prepared = deserialized.Result.Value.ShouldBeOfType<TaskPreparationResult.Prepared>();
        prepared.Handle.ShouldBe(17);
        prepared.Descriptor.TaskTypeName.ShouldBe(descriptor.TaskTypeName);
        ((byte)response.Type).ShouldBe((byte)0x18);
    }

    [Fact]
    public void TaskHostPrepareTaskResponse_RoundTripsStructuredFailure()
    {
        TaskHostPrepareTaskResponse response = new(
            42,
            new TaskPreparationResult.Failed(
                "TaskInstantiationFailureError",
                ["ExampleTask", @"C:\Tasks\Example.Tasks.dll", string.Empty]));

        ((ITranslatable)response).Translate(TranslationHelpers.GetWriteTranslator());
        TaskHostPrepareTaskResponse deserialized =
            (TaskHostPrepareTaskResponse)TaskHostPrepareTaskResponse.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

        deserialized.RequestId.ShouldBe(42);
        var failed = deserialized.Result.Value.ShouldBeOfType<TaskPreparationResult.Failed>();
        failed.ErrorCode.ShouldBe("TaskInstantiationFailureError");
        failed.Arguments.ShouldBe(["ExampleTask", @"C:\Tasks\Example.Tasks.dll", string.Empty]);
    }

    [Fact]
    public void TaskHostPrepareTaskResponse_RejectsMissingResultBeforeWriting()
    {
        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        TaskHostPrepareTaskResponse response = new();

        Should.Throw<InvalidDataException>(() => new TaskHostPrepareTaskResponse(42, default));
        Should.Throw<InvalidDataException>(() => response.Translate(writer));

        stream.Length.ShouldBe(0);
    }

    [Fact]
    public void TaskHostPrepareTaskResponse_RejectsUnknownResultKind()
    {
        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        int requestId = 42;
        int unknownResultKind = int.MaxValue;
        writer.Translate(ref requestId);
        writer.Translate(ref unknownResultKind);

        stream.Position = 0;
        using ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.PoolingBuffer);
        Should.Throw<InvalidDataException>(() => new TaskHostPrepareTaskResponse().Translate(reader));
    }

    [Theory]
    [InlineData(int.MaxValue, TypeCode.Empty)]
    [InlineData(1, TypeCode.Empty)]
    public void RemoteTaskParameterDescriptor_RejectsInvalidWireKindAndPrimitiveCode(int kind, TypeCode primitiveCode)
    {
        using MemoryStream stream = new();
        using ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        string name = "Input";
        string declaredTypeName = "System.Int32";
        int flags = 0;
        int code = (int)primitiveCode;
        writer.Translate(ref name);
        writer.Translate(ref declaredTypeName);
        writer.Translate(ref kind);
        writer.Translate(ref flags);
        if (kind == 1)
        {
            writer.Translate(ref code);
        }

        stream.Position = 0;
        using ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.PoolingBuffer);
        Should.Throw<InvalidDataException>(() => new RemoteTaskParameterDescriptor().Translate(reader));
    }

    [Fact]
    public void RemoteTaskParameterDescriptor_RejectsUnknownFlags()
    {
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Input",
                "System.String",
                new RemoteTaskParameterKind.String(),
                (RemoteTaskParameterFlags)int.MaxValue));
    }

    [Fact]
    public void RemoteTaskParameterDescriptor_RequiresOutputFlagForOpaqueOutputKinds()
    {
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Output",
                "System.DateOnly",
                new RemoteTaskParameterKind.OutputValueType(),
                RemoteTaskParameterFlags.None));
        Should.Throw<InvalidDataException>(() =>
            new RemoteTaskParameterDescriptor(
                "Output",
                "System.DateOnly",
                new RemoteTaskParameterKind.OutputTaskItem(),
                RemoteTaskParameterFlags.None));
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
