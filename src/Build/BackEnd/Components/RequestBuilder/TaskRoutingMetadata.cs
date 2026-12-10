// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Build.Shared;

namespace Microsoft.Build.BackEnd;

internal static class TaskRoutingMetadata
{
    private const string AttributeNamespace = "Microsoft.Build.Framework";
    private const string AttributeName = "MSBuildMultiThreadableTaskAttribute";
    internal const string MultiThreadableAttributeFullName = AttributeNamespace + "." + AttributeName;

    internal enum MultiThreadableStatus
    {
        Unknown,
        Unmarked,
        Marked,
    }

    // This probe only handles an unambiguous, fully qualified type in the specified assembly. It does
    // not resolve task aliases, forwarded types, or dependencies. Unknown must not be treated as a local opt-in.
    internal static MultiThreadableStatus ReadMultiThreadableStatus(string assemblyPath, string taskTypeName)
    {
        if (string.IsNullOrEmpty(assemblyPath) || string.IsNullOrEmpty(taskTypeName))
        {
            return MultiThreadableStatus.Unknown;
        }

        using FileStream stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();
        TypeDefinitionHandle match = default;
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            if (string.Equals(GetTypeFullName(reader, handle), taskTypeName, StringComparison.OrdinalIgnoreCase))
            {
                if (!match.IsNil)
                {
                    return MultiThreadableStatus.Unknown;
                }

                match = handle;
            }
        }

        if (match.IsNil)
        {
            return MultiThreadableStatus.Unknown;
        }

        foreach (CustomAttributeHandle handle in reader.GetTypeDefinition(match).GetCustomAttributes())
        {
            if (TaskAssemblyMetadata.AttributeHasTypeName(reader, reader.GetCustomAttribute(handle).Constructor, AttributeNamespace, AttributeName))
            {
                return MultiThreadableStatus.Marked;
            }
        }

        return MultiThreadableStatus.Unmarked;
    }

    private static string GetTypeFullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        TypeDefinition type = reader.GetTypeDefinition(handle);
        TypeDefinitionHandle declaringType = type.GetDeclaringType();
        string name = reader.GetString(type.Name);
        if (!declaringType.IsNil)
        {
            return GetTypeFullName(reader, declaringType) + "+" + name;
        }

        string typeNamespace = reader.GetString(type.Namespace);
        return typeNamespace.Length == 0 ? name : typeNamespace + "." + name;
    }
}
