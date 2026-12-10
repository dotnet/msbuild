// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.IO;

namespace Microsoft.Build.BackEnd;

internal sealed class TaskHostPrepareTaskRequest : INodePacket
{
    private const byte FilePathReference = 0;
    private const byte AssemblyNameReference = 1;

    private int _requestId;
    private string _taskName = string.Empty;
    private TaskAssemblyReference _assemblyReference;

    public TaskHostPrepareTaskRequest()
    {
    }

    internal TaskHostPrepareTaskRequest(
        int requestId,
        string taskName,
        TaskAssemblyReference assemblyReference)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);

        _requestId = requestId;
        _taskName = taskName;
        _assemblyReference = assemblyReference;
        Validate();
    }

    public NodePacketType Type => NodePacketType.TaskHostPrepareTaskRequest;

    internal int RequestId => _requestId;

    internal string TaskName => _taskName;

    internal TaskAssemblyReference AssemblyReference => _assemblyReference;

    public void Translate(ITranslator translator)
    {
        if (translator.NegotiatedPacketVersion < NodePacketTypeExtensions.TaskPreparationMinVersion)
        {
            throw new InvalidOperationException("Task preparation requires packet version 9 or later.");
        }

        bool writing = translator.Mode == TranslationDirection.WriteToStream;
        byte discriminator = default;
        string location = string.Empty;
        if (writing)
        {
            Validate();
            discriminator = _assemblyReference switch
            {
                TaskAssemblyReference.FilePath => FilePathReference,
                TaskAssemblyReference.AssemblyName => AssemblyNameReference,
            };
            location = _assemblyReference.Location;
        }

        translator.Translate(ref _requestId);
        translator.Translate(ref _taskName);
        translator.Translate(ref discriminator);
        translator.Translate(ref location);
        if (!writing)
        {
            if (string.IsNullOrEmpty(location))
            {
                throw new InvalidDataException("The TaskHost preparation request contains incomplete task identity.");
            }

            _assemblyReference = discriminator switch
            {
                FilePathReference => new TaskAssemblyReference.FilePath(location),
                AssemblyNameReference => new TaskAssemblyReference.AssemblyName(location),
                _ => throw new InvalidDataException("The TaskHost preparation request contains an invalid assembly reference."),
            };
            Validate();
        }
    }

    internal static INodePacket FactoryForDeserialization(ITranslator translator)
        => TranslatableFactory.FactoryForDeserialization<TaskHostPrepareTaskRequest>(translator);

    private void Validate()
    {
        if (string.IsNullOrEmpty(_taskName) || _assemblyReference.Value is null)
        {
            throw new InvalidDataException("The TaskHost preparation request contains incomplete task identity.");
        }
    }
}
