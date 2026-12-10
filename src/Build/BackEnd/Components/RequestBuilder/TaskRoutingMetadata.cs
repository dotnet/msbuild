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
    internal static MultiThreadableStatus ReadMultiThreadableStatus(string? assemblyPath, string? taskTypeName, Guid? expectedModuleVersionId = null)
    {
        if (assemblyPath is null || assemblyPath.Length == 0
            || taskTypeName is null || taskTypeName.Length == 0
            || taskTypeName.IndexOf('\\') >= 0)
        {
            return MultiThreadableStatus.Unknown;
        }

        try
        {
            using FileStream stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            MetadataReader reader = peReader.GetMetadataReader();

            if (expectedModuleVersionId is { } moduleVersionId
                && reader.GetGuid(reader.GetModuleDefinition().Mvid) != moduleVersionId)
            {
                return MultiThreadableStatus.Unknown;
            }

            string[] nameParts = taskTypeName.Split('+');
            int namespaceEnd = nameParts[0].LastIndexOf('.');
            string typeNamespace = namespaceEnd < 0 ? string.Empty : nameParts[0].Substring(0, namespaceEnd);
            nameParts[0] = nameParts[0].Substring(namespaceEnd + 1);

            TypeDefinitionHandle match = default;
            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                if (MatchesTypeName(reader, handle, typeNamespace, nameParts))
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return MultiThreadableStatus.Unknown;
        }
    }

    internal static MultiThreadableStatus ReadMultiThreadableStatusForLoadedType(string? assemblyPath, Type taskType)
    {
        ArgumentNullException.ThrowIfNull(taskType);
        return ReadMultiThreadableStatus(assemblyPath, taskType.FullName, taskType.Module.ModuleVersionId);
    }

    private static bool MatchesTypeName(MetadataReader reader, TypeDefinitionHandle handle, string typeNamespace, string[] nameParts)
    {
        for (int part = nameParts.Length - 1; ; part--)
        {
            TypeDefinition type = reader.GetTypeDefinition(handle);
            if (!reader.StringComparer.Equals(type.Name, nameParts[part], ignoreCase: true))
            {
                return false;
            }

            if (part == 0)
            {
                return !type.IsNested && reader.StringComparer.Equals(type.Namespace, typeNamespace, ignoreCase: true);
            }

            handle = type.GetDeclaringType();
            if (handle.IsNil)
            {
                return false;
            }
        }
    }
}
