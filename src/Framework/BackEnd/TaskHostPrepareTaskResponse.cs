// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.IO;

namespace Microsoft.Build.BackEnd;

internal sealed class TaskHostPrepareTaskResponse : INodePacket
{
    private int _requestId;
    private long _preparedTaskId;
    private RemoteTaskDescriptor? _descriptor;
    private string _errorCode = string.Empty;
    private string[] _errorArguments = [];

    public TaskHostPrepareTaskResponse()
    {
    }

    internal TaskHostPrepareTaskResponse(int requestId, long preparedTaskId, RemoteTaskDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        _requestId = requestId;
        _preparedTaskId = preparedTaskId;
        _descriptor = descriptor;
        Validate();
    }

    internal TaskHostPrepareTaskResponse(int requestId, string errorCode, string[] errorArguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(errorCode);
        ArgumentNullException.ThrowIfNull(errorArguments);

        _requestId = requestId;
        _errorCode = errorCode;
        _errorArguments = (string[])errorArguments.Clone();
        Validate();
    }

    public NodePacketType Type => NodePacketType.TaskHostPrepareTaskResponse;

    internal int RequestId => _requestId;

    internal long PreparedTaskId => _preparedTaskId;

    internal RemoteTaskDescriptor? Descriptor => _descriptor;

    internal string ErrorCode => _errorCode;

    internal string[] ErrorArguments => _errorArguments;

    public void Translate(ITranslator translator)
    {
        if (translator.Mode == TranslationDirection.WriteToStream)
        {
            Validate();
        }

        translator.Translate(ref _requestId);
        translator.Translate(ref _preparedTaskId);

        bool hasDescriptor = _descriptor is not null;
        translator.Translate(ref hasDescriptor);
        if (hasDescriptor)
        {
            RemoteTaskDescriptor descriptor = _descriptor!;
            translator.Translate(ref descriptor);
            _descriptor = descriptor;
        }
        else
        {
            _descriptor = null;
        }

        translator.Translate(ref _errorCode);
        translator.Translate(ref _errorArguments);
        Validate();
    }

    internal static INodePacket FactoryForDeserialization(ITranslator translator)
        => TranslatableFactory.FactoryForDeserialization<TaskHostPrepareTaskResponse>(translator);

    private void Validate()
    {
        if (_errorArguments is null)
        {
            throw new InvalidDataException("The TaskHost preparation response contains null error arguments.");
        }

        if (_descriptor is not null)
        {
            if (_preparedTaskId <= 0 || !string.IsNullOrEmpty(_errorCode) || _errorArguments.Length != 0)
            {
                throw new InvalidDataException("The successful TaskHost preparation response contains inconsistent fields.");
            }

            return;
        }

        if (_preparedTaskId != 0 || string.IsNullOrEmpty(_errorCode))
        {
            throw new InvalidDataException("The failed TaskHost preparation response contains inconsistent fields.");
        }

        foreach (string? argument in _errorArguments)
        {
            if (argument is null)
            {
                throw new InvalidDataException("The TaskHost preparation error contains a null argument.");
            }
        }
    }
}
