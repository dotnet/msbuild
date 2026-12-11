// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static Microsoft.Build.Shared.XMakeAttributes;

namespace Microsoft.Build.Shared;

internal sealed class TaskAssemblyMetadata
{
    private TaskAssemblyMetadata(string? name, string? runtime, string architecture)
    {
        Name = name;
        Runtime = runtime;
        Architecture = architecture;
    }

    internal string? Name { get; }

    internal string? Runtime { get; }

    internal string Architecture { get; }

    internal static TaskAssemblyMetadata Read(PEReader peReader)
    {
        ArgumentNullException.ThrowIfNull(peReader);
        MetadataReader reader = peReader.GetMetadataReader();
        string? name = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : null;
        return new TaskAssemblyMetadata(name, ReadRuntime(reader), ReadArchitecture(peReader.PEHeaders));
    }

    private static string? ReadRuntime(MetadataReader reader)
    {
        // Preserve the legacy System.Runtime fallback when the target framework is absent or unreadable.
        try
        {
            foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                CustomAttribute attribute = reader.GetCustomAttribute(handle);
                if (!AttributeHasTypeName(reader, attribute.Constructor, "System.Runtime.Versioning", "TargetFrameworkAttribute"))
                {
                    continue;
                }

                BlobHandle signatureHandle = attribute.Constructor.Kind == HandleKind.MemberReference
                    ? reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Signature
                    : reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).Signature;
                BlobReader signature = reader.GetBlobReader(signatureHandle);
                if (!signature.ReadSignatureHeader().IsGeneric
                    && signature.ReadCompressedInteger() == 1
                    && signature.ReadSignatureTypeCode() == SignatureTypeCode.Void
                    && signature.ReadSignatureTypeCode() == SignatureTypeCode.String)
                {
                    BlobReader value = reader.GetBlobReader(attribute.Value);
                    if (value.ReadUInt16() == 1)
                    {
                        string? targetFramework = value.ReadSerializedString();
                        return targetFramework?.StartsWith(".NETCore", StringComparison.Ordinal) == true
                            ? MSBuildRuntimeValues.net
                            : MSBuildRuntimeValues.clr4;
                    }
                }

                break;
            }
        }
        catch (BadImageFormatException)
        {
            // An invalid attribute does not prevent reading the assembly references or PE headers.
        }

        foreach (AssemblyReferenceHandle handle in reader.AssemblyReferences)
        {
            if (reader.StringComparer.Equals(reader.GetAssemblyReference(handle).Name, "System.Runtime", ignoreCase: true))
            {
                return MSBuildRuntimeValues.net;
            }
        }

        return null;
    }

    private static string ReadArchitecture(PEHeaders headers)
    {
        CorFlags flags = headers.CorHeader?.Flags ?? 0;
        if ((flags & (CorFlags.Requires32Bit | CorFlags.Prefers32Bit)) != 0)
        {
            return MSBuildArchitectureValues.x86;
        }

        return headers.CoffHeader.Machine switch
        {
            Machine.I386 when (flags & CorFlags.ILOnly) != 0 => MSBuildArchitectureValues.any,
            Machine.I386 => MSBuildArchitectureValues.x86,
            Machine.Amd64 => MSBuildArchitectureValues.x64,
            Machine.Arm64 => MSBuildArchitectureValues.arm64,
            _ => MSBuildArchitectureValues.any,
        };
    }

    internal static bool AttributeHasTypeName(MetadataReader reader, EntityHandle constructor, string typeNamespace, string name)
    {
        EntityHandle attributeType = constructor.Kind switch
        {
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            _ => default,
        };

        switch (attributeType.Kind)
        {
            case HandleKind.TypeDefinition when !attributeType.IsNil:
                TypeDefinition definition = reader.GetTypeDefinition((TypeDefinitionHandle)attributeType);
                return !definition.IsNested
                    && reader.StringComparer.Equals(definition.Namespace, typeNamespace)
                    && reader.StringComparer.Equals(definition.Name, name);

            case HandleKind.TypeReference:
                TypeReference reference = reader.GetTypeReference((TypeReferenceHandle)attributeType);
                return reference.ResolutionScope.Kind != HandleKind.TypeReference
                    && reader.StringComparer.Equals(reference.Namespace, typeNamespace)
                    && reader.StringComparer.Equals(reference.Name, name);

            default:
                return false;
        }
    }
}
