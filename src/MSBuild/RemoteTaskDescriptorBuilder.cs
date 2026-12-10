// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

namespace Microsoft.Build.CommandLine;

internal static class RemoteTaskDescriptorBuilder
{
    internal static RemoteTaskDescriptor Create(
        string taskName,
        LoadedType loadedType,
        byte formatVersion = RemoteTaskDescriptorFormat.CurrentVersion)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentNullException.ThrowIfNull(loadedType);
        RemoteTaskDescriptorFormat.ValidateVersion(formatVersion);

        Type taskType = loadedType.Type;
        List<RemoteTaskParameterDescriptor> parameters = new(loadedType.Properties.Length);

        foreach (ReflectableTaskPropertyInfo property in loadedType.Properties)
        {
            Type propertyType = property.PropertyType;
            bool isVector = propertyType.IsArray;
            RemoteTaskParameterFlags flags = RemoteTaskParameterFlags.None;

            if (isVector)
            {
                flags |= RemoteTaskParameterFlags.Vector;
            }

            if (property.Required)
            {
                flags |= RemoteTaskParameterFlags.Required;
            }

            if (property.Output)
            {
                flags |= RemoteTaskParameterFlags.Output;
            }

            if (property.Reflection.GetSetMethod(nonPublic: true) is null)
            {
                flags |= RemoteTaskParameterFlags.ReadOnly;
            }

            RemoteTaskParameterKind kind = GetParameterKind(propertyType, property.Output, formatVersion);
            parameters.Add(new RemoteTaskParameterDescriptor(
                property.Name,
                GetDiagnosticTypeName(propertyType),
                kind,
                flags,
                formatVersion,
                kind == RemoteTaskParameterKind.Primitive
                    && formatVersion >= RemoteTaskDescriptorFormat.PrimitiveTypeCodeVersion
                    ? Type.GetTypeCode(isVector ? propertyType.GetElementType()! : propertyType)
                    : TypeCode.Empty));
        }

        return new RemoteTaskDescriptor(
            taskName,
            taskType.FullName ?? taskType.Name,
            loadedType.Path,
            loadedType.LoadedAssembly.ManifestModule.ModuleVersionId.ToString("D"),
            parameters,
            formatVersion);
    }

    private static string GetDiagnosticTypeName(Type type)
        => type.AssemblyQualifiedName ?? type.FullName ?? type.Name;

    private static RemoteTaskParameterKind GetParameterKind(Type propertyType, bool isOutput, byte formatVersion)
    {
        bool isVector = propertyType.IsArray;
        if (isVector && (propertyType.GetArrayRank() != 1 || propertyType.GetElementType()!.IsArray))
        {
            return RemoteTaskParameterKind.Unsupported;
        }

        Type elementType = isVector ? propertyType.GetElementType()! : propertyType;

        if (elementType == typeof(string))
        {
            return RemoteTaskParameterKind.String;
        }

        if (elementType.IsEnum)
        {
            return RemoteTaskParameterKind.Enum;
        }

        if (TaskItemTypeDetector.TryGetTaskItemValueType(elementType, out Type? valueType))
        {
            if (ValueTypeParser.IsSupportedType(valueType))
            {
                return RemoteTaskParameterKind.CustomItem;
            }

            return isOutput && formatVersion >= RemoteTaskDescriptorFormat.OutputTypeVersion
                ? RemoteTaskParameterKind.OutputTaskItem
                : RemoteTaskParameterKind.Unsupported;
        }

        if (typeof(ITaskItem).IsAssignableFrom(elementType))
        {
            return RemoteTaskParameterKind.TaskItem;
        }

        if (TaskItemTypeDetector.IsSupportedPathType(elementType))
        {
            return RemoteTaskParameterKind.Path;
        }

        if (ValueTypeParser.IsSupportedType(elementType))
        {
            return RemoteTaskParameterKind.Primitive;
        }

        return isOutput
            && elementType.IsValueType
            && formatVersion >= RemoteTaskDescriptorFormat.OutputTypeVersion
                ? RemoteTaskParameterKind.OutputValueType
                : RemoteTaskParameterKind.Unsupported;
    }
}
