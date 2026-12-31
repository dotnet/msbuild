// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Build.Shared;

#nullable enable

namespace Microsoft.Build.BackEnd;

internal static class TaskRoutingMetadata
{
    private const string AttributeNamespace = "Microsoft.Build.Framework";
    private const string AttributeName = "MSBuildMultiThreadableTaskAttribute";
    internal const string MultiThreadableAttributeFullName = AttributeNamespace + "." + AttributeName;

    internal union MultiThreadableStatus(
        MultiThreadableStatus.Unknown,
        MultiThreadableStatus.Unmarked,
        MultiThreadableStatus.Marked)
    {
        internal sealed record Unknown;
        internal sealed record Unmarked;
        internal sealed record Marked;
    }

    internal static TaskAssemblyMetadata? ReadTaskAssemblyMetadata(string? assemblyPath)
    {
        if (assemblyPath is null || assemblyPath.Length == 0)
        {
            return null;
        }

        try
        {
            using FileStream stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            return peReader.HasMetadata ? TaskAssemblyMetadata.Read(peReader) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    // This probe only handles an unambiguous, fully qualified type in the specified assembly. It does
    // not resolve task aliases, forwarded types, or dependencies. Unknown must not be treated as a local opt-in.
    internal static MultiThreadableStatus ReadMultiThreadableStatus(string? assemblyPath, string? taskTypeName, Guid? expectedModuleVersionId = null)
    {
        if (assemblyPath is null || assemblyPath.Length == 0
            || taskTypeName is null || taskTypeName.Length == 0
            || taskTypeName.IndexOf('\\') >= 0)
        {
            return new MultiThreadableStatus.Unknown();
        }

        try
        {
            using FileStream stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return new MultiThreadableStatus.Unknown();
            }

            MetadataReader reader = peReader.GetMetadataReader();

            if (expectedModuleVersionId is { } moduleVersionId
                && reader.GetGuid(reader.GetModuleDefinition().Mvid) != moduleVersionId)
            {
                return new MultiThreadableStatus.Unknown();
            }

            if (!TryFindTypeDefinition(reader, taskTypeName, out TypeDefinitionHandle match))
            {
                return new MultiThreadableStatus.Unknown();
            }

            foreach (CustomAttributeHandle handle in reader.GetTypeDefinition(match).GetCustomAttributes())
            {
                if (TaskAssemblyMetadata.AttributeHasTypeName(reader, reader.GetCustomAttribute(handle).Constructor, AttributeNamespace, AttributeName))
                {
                    return new MultiThreadableStatus.Marked();
                }
            }

            return new MultiThreadableStatus.Unmarked();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return new MultiThreadableStatus.Unknown();
        }
    }

    internal static MultiThreadableStatus ReadMultiThreadableStatusForLoadedType(string? assemblyPath, Type taskType)
    {
        ArgumentNullException.ThrowIfNull(taskType);
        return ReadMultiThreadableStatus(assemblyPath, taskType.FullName, taskType.Module.ModuleVersionId);
    }

    private static bool TryFindTypeDefinition(MetadataReader reader, string taskTypeName, out TypeDefinitionHandle match)
    {
        match = default;
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            if (!TypeLoader.IsPartialTypeNameMatch(GetTypeFullName(reader, handle), taskTypeName))
            {
                continue;
            }

            if (!match.IsNil)
            {
                match = default;
                return false;
            }

            match = handle;
        }

        return !match.IsNil;
    }

    private static string GetTypeFullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        TypeDefinition type = reader.GetTypeDefinition(handle);
        string typeName = reader.GetString(type.Name);
        TypeDefinitionHandle declaringType = type.GetDeclaringType();
        if (!declaringType.IsNil)
        {
            return string.Concat(GetTypeFullName(reader, declaringType), "+", typeName);
        }

        string typeNamespace = reader.GetString(type.Namespace);
        return typeNamespace.Length == 0
            ? typeName
            : string.Concat(typeNamespace, ".", typeName);
    }
}
