// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;

namespace Microsoft.Build.BackEnd;

internal enum TaskAssemblyReferenceKind : byte
{
    FilePath,
    AssemblyName,
}

internal sealed record TaskAssemblyReference
{
    private TaskAssemblyReference(TaskAssemblyReferenceKind kind, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);

        if (kind is not TaskAssemblyReferenceKind.FilePath and not TaskAssemblyReferenceKind.AssemblyName)
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        Kind = kind;
        Value = value;
    }

    internal TaskAssemblyReferenceKind Kind { get; }

    internal string Value { get; }

    internal static TaskAssemblyReference FromFilePath(string path)
        => new(TaskAssemblyReferenceKind.FilePath, path);

    internal static TaskAssemblyReference FromAssemblyName(string name)
        => new(TaskAssemblyReferenceKind.AssemblyName, name);

    internal static TaskAssemblyReference Create(TaskAssemblyReferenceKind kind, string value)
        => new(kind, value);
}
