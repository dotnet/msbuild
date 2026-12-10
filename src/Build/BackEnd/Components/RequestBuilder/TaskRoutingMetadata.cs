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
    private const string RunInSTAAttributeName = "RunInSTAAttribute";
    private const string LoadInSeparateAppDomainAttributeName = "LoadInSeparateAppDomainAttribute";

    internal enum MultiThreadableStatus
    {
        Unknown,
        Unmarked,
        Marked,
    }

    internal readonly record struct TaskRequirements(bool RequiresSTAThread, bool RequiresSeparateAppDomain);

    // LoadInSeparateAppDomainAttribute is inherited. Return null if its base-type chain cannot be
    // followed entirely from this module; callers must not interpret incomplete metadata as "no requirements".
    internal static TaskRequirements? ReadTaskRequirements(string? assemblyPath, string? taskTypeName, Guid? expectedModuleVersionId = null)
    {
        if (assemblyPath is null || assemblyPath.Length == 0
            || taskTypeName is null || taskTypeName.Length == 0
            || taskTypeName.IndexOf('\\') >= 0)
        {
            return null;
        }

        try
        {
            using FileStream stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            MetadataReader reader = peReader.GetMetadataReader();

            if (expectedModuleVersionId is { } moduleVersionId
                && reader.GetGuid(reader.GetModuleDefinition().Mvid) != moduleVersionId)
            {
                return null;
            }

            if (!TryFindTypeDefinition(reader, taskTypeName, out TypeDefinitionHandle match))
            {
                return null;
            }

            bool requiresSTAThread = false;
            bool requiresSeparateAppDomain = false;
            TypeDefinitionHandle current = match;
            while (!current.IsNil)
            {
                TypeDefinition definition = reader.GetTypeDefinition(current);
                foreach (CustomAttributeHandle handle in definition.GetCustomAttributes())
                {
                    CustomAttribute attribute = reader.GetCustomAttribute(handle);
                    requiresSTAThread |= TaskAssemblyMetadata.AttributeHasTypeName(
                        reader,
                        attribute.Constructor,
                        AttributeNamespace,
                        RunInSTAAttributeName);
                    requiresSeparateAppDomain |= TaskAssemblyMetadata.AttributeHasTypeName(
                        reader,
                        attribute.Constructor,
                        AttributeNamespace,
                        LoadInSeparateAppDomainAttributeName);
                }

                EntityHandle baseType = definition.BaseType;
                if (baseType.Kind == HandleKind.TypeDefinition)
                {
                    current = (TypeDefinitionHandle)baseType;
                }
                else if (IsSystemObject(reader, baseType))
                {
                    break;
                }
                else
                {
                    return null;
                }
            }

            return new TaskRequirements(requiresSTAThread, requiresSeparateAppDomain);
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

            if (!TryFindTypeDefinition(reader, taskTypeName, out TypeDefinitionHandle match))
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

    private static bool IsSystemObject(MetadataReader reader, EntityHandle typeHandle)
    {
        if (typeHandle.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        TypeReference type = reader.GetTypeReference((TypeReferenceHandle)typeHandle);
        if (type.ResolutionScope.Kind != HandleKind.AssemblyReference
            || !reader.StringComparer.Equals(type.Namespace, "System")
            || !reader.StringComparer.Equals(type.Name, "Object"))
        {
            return false;
        }

        string assemblyName = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
        return assemblyName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("netstandard", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryFindTypeDefinition(MetadataReader reader, string taskTypeName, out TypeDefinitionHandle match)
    {
        string[] nameParts = taskTypeName.Split('+');
        int namespaceEnd = nameParts[0].LastIndexOf('.');
        string typeNamespace = namespaceEnd < 0 ? string.Empty : nameParts[0].Substring(0, namespaceEnd);
        nameParts[0] = nameParts[0].Substring(namespaceEnd + 1);

        match = default;
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            if (!MatchesTypeName(reader, handle, typeNamespace, nameParts))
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
