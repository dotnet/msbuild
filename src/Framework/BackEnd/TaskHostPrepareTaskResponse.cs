// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.IO;

namespace Microsoft.Build.BackEnd;

internal union TaskPreparationResult(TaskPreparationResult.Prepared, TaskPreparationResult.Failed)
{
    internal sealed record Prepared(long Handle, RemoteTaskDescriptor Descriptor);

    internal sealed record Failed(string ErrorCode, string[] Arguments);
}

internal sealed class TaskHostPrepareTaskResponse : INodePacket
{
    private enum WireResultKind : byte
    {
        Prepared,
        Failed,
    }

    private int _requestId;
    private TaskPreparationResult? _result;

    public TaskHostPrepareTaskResponse()
    {
    }

    internal TaskHostPrepareTaskResponse(int requestId, TaskPreparationResult result)
    {
        if (result.Value is null)
        {
            throw new InvalidDataException("The TaskHost preparation response contains no result.");
        }

        _requestId = requestId;
        _result = result switch
        {
            TaskPreparationResult.Prepared prepared when prepared.Handle > 0 && prepared.Descriptor is not null => prepared,
            TaskPreparationResult.Prepared => throw new InvalidDataException("The successful TaskHost preparation response contains inconsistent fields."),
            TaskPreparationResult.Failed failed => new TaskPreparationResult.Failed(failed.ErrorCode, (string[])ValidateFailure(failed.ErrorCode, failed.Arguments).Clone()),
        };
    }

    public NodePacketType Type => NodePacketType.TaskHostPrepareTaskResponse;

    internal int RequestId => _requestId;

    internal TaskPreparationResult Result
        => _result ?? throw new InvalidDataException("The TaskHost preparation response contains no result.");

    public void Translate(ITranslator translator)
    {
        WireResultKind kind = default;
        long handle = 0;
        RemoteTaskDescriptor descriptor = null!;
        string errorCode = string.Empty;
        string[] errorArguments = [];
        if (translator.Mode == TranslationDirection.WriteToStream)
        {
            switch (Result)
            {
                case TaskPreparationResult.Prepared prepared:
                    kind = WireResultKind.Prepared;
                    handle = prepared.Handle;
                    descriptor = prepared.Descriptor;
                    break;
                case TaskPreparationResult.Failed failed:
                    kind = WireResultKind.Failed;
                    errorCode = failed.ErrorCode;
                    errorArguments = ValidateFailure(failed.ErrorCode, failed.Arguments);
                    break;
            }
        }

        translator.Translate(ref _requestId);
        translator.TranslateEnum(ref kind, (int)kind);

        if (translator.Mode == TranslationDirection.ReadFromStream)
        {
            _result = null;
        }

        switch (kind)
        {
            case WireResultKind.Prepared:
                translator.Translate(ref handle);
                translator.Translate(ref descriptor);
                if (translator.Mode == TranslationDirection.ReadFromStream)
                {
                    if (handle <= 0 || descriptor is null)
                    {
                        throw new InvalidDataException("The successful TaskHost preparation response contains inconsistent fields.");
                    }

                    _result = new TaskPreparationResult.Prepared(handle, descriptor);
                }

                break;

            case WireResultKind.Failed:
                translator.Translate(ref errorCode);
                translator.Translate(ref errorArguments);
                if (translator.Mode == TranslationDirection.ReadFromStream)
                {
                    _result = new TaskPreparationResult.Failed(
                        errorCode,
                        (string[])ValidateFailure(errorCode, errorArguments).Clone());
                }

                break;

            default:
                throw new InvalidDataException("The TaskHost preparation response contains an unsupported result kind.");
        }
    }

    internal static INodePacket FactoryForDeserialization(ITranslator translator)
        => TranslatableFactory.FactoryForDeserialization<TaskHostPrepareTaskResponse>(translator);

    private static string[] ValidateFailure(string? errorCode, string[]? arguments)
    {
        if (string.IsNullOrEmpty(errorCode) || arguments is null)
        {
            throw new InvalidDataException("The failed TaskHost preparation response contains inconsistent fields.");
        }

        foreach (string? argument in arguments)
        {
            if (argument is null)
            {
                throw new InvalidDataException("The TaskHost preparation error contains a null argument.");
            }
        }

        return arguments;
    }
}
