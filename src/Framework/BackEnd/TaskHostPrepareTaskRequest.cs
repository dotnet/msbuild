// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.IO;

namespace Microsoft.Build.BackEnd;

internal sealed class TaskHostPrepareTaskRequest : INodePacket
{
    private int _requestId;
    private string _taskName = string.Empty;
    private string _assemblyLocation = string.Empty;
    private byte _assemblyReferenceKind = (byte)TaskAssemblyReferenceKind.FilePath;
    private byte _minimumDescriptorVersion = RemoteTaskDescriptorFormat.MinimumVersion;
    private byte _maximumDescriptorVersion = RemoteTaskDescriptorFormat.CurrentVersion;

    public TaskHostPrepareTaskRequest()
    {
    }

    internal TaskHostPrepareTaskRequest(
        int requestId,
        string taskName,
        string assemblyLocation,
        byte minimumDescriptorVersion,
        byte maximumDescriptorVersion)
        : this(
            requestId,
            taskName,
            TaskAssemblyReference.FromFilePath(assemblyLocation),
            minimumDescriptorVersion,
            maximumDescriptorVersion)
    {
    }

    internal TaskHostPrepareTaskRequest(
        int requestId,
        string taskName,
        TaskAssemblyReference assemblyReference,
        byte minimumDescriptorVersion,
        byte maximumDescriptorVersion)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentNullException.ThrowIfNull(assemblyReference);

        _requestId = requestId;
        _taskName = taskName;
        _assemblyLocation = assemblyReference.Value;
        _assemblyReferenceKind = (byte)assemblyReference.Kind;
        _minimumDescriptorVersion = minimumDescriptorVersion;
        _maximumDescriptorVersion = maximumDescriptorVersion;
        Validate();
    }

    public NodePacketType Type => NodePacketType.TaskHostPrepareTaskRequest;

    internal int RequestId => _requestId;

    internal string TaskName => _taskName;

    internal string AssemblyLocation => _assemblyLocation;

    internal TaskAssemblyReference AssemblyReference
        => TaskAssemblyReference.Create((TaskAssemblyReferenceKind)_assemblyReferenceKind, _assemblyLocation);

    internal byte MinimumDescriptorVersion => _minimumDescriptorVersion;

    internal byte MaximumDescriptorVersion => _maximumDescriptorVersion;

    public void Translate(ITranslator translator)
    {
        if (translator.Mode == TranslationDirection.WriteToStream)
        {
            Validate();
        }

        translator.Translate(ref _requestId);
        translator.Translate(ref _taskName);
        translator.Translate(ref _assemblyLocation);
        translator.Translate(ref _minimumDescriptorVersion);
        translator.Translate(ref _maximumDescriptorVersion);
        if (translator.NegotiatedPacketVersion >= NodePacketTypeExtensions.AssemblyNameTaskPreparationMinVersion)
        {
            translator.Translate(ref _assemblyReferenceKind);
        }
        else if (translator.Mode == TranslationDirection.WriteToStream
            && _assemblyReferenceKind != (byte)TaskAssemblyReferenceKind.FilePath)
        {
            throw new InvalidOperationException("Assembly-name task preparation requires packet version 10 or later.");
        }

        Validate();
    }

    internal static INodePacket FactoryForDeserialization(ITranslator translator)
        => TranslatableFactory.FactoryForDeserialization<TaskHostPrepareTaskRequest>(translator);

    private void Validate()
    {
        if (string.IsNullOrEmpty(_taskName) || string.IsNullOrEmpty(_assemblyLocation))
        {
            throw new InvalidDataException("The TaskHost preparation request contains incomplete task identity.");
        }

        try
        {
            _ = AssemblyReference;
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("The TaskHost preparation request contains an invalid assembly reference.", exception);
        }

        _ = RemoteTaskDescriptorFormat.NegotiateVersion(_minimumDescriptorVersion, _maximumDescriptorVersion);
    }
}
