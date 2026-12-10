// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;

namespace Microsoft.Build.BackEnd;

internal union TaskAssemblyReference(TaskAssemblyReference.FilePath, TaskAssemblyReference.AssemblyName)
{
    internal string Location => this switch
    {
        FilePath file => file.Path,
        AssemblyName assembly => assembly.Name,
    };

    internal sealed record FilePath
    {
        internal FilePath(string path)
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            Path = path;
        }

        internal string Path { get; }
    }

    internal sealed record AssemblyName
    {
        internal AssemblyName(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            Name = name;
        }

        internal string Name { get; }
    }
}
