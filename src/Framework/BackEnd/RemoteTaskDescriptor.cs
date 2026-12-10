// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Microsoft.Build.BackEnd;

internal union RemoteTaskParameterKind(
    RemoteTaskParameterKind.String,
    RemoteTaskParameterKind.Primitive,
    RemoteTaskParameterKind.Enum,
    RemoteTaskParameterKind.Path,
    RemoteTaskParameterKind.TaskItem,
    RemoteTaskParameterKind.CustomItem,
    RemoteTaskParameterKind.Unsupported,
    RemoteTaskParameterKind.OutputValueType,
    RemoteTaskParameterKind.OutputTaskItem)
{
    internal readonly record struct String;

    internal sealed record Primitive
    {
        internal Primitive(TypeCode code)
        {
            if (code is not (TypeCode.Boolean or TypeCode.Char or TypeCode.Byte or TypeCode.SByte
                or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32
                or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double
                or TypeCode.Decimal or TypeCode.DateTime))
            {
                throw new InvalidDataException("The remote task parameter descriptor contains an invalid primitive type code.");
            }

            Code = code;
        }

        internal TypeCode Code { get; }
    }

    internal readonly record struct Enum;

    internal readonly record struct Path;

    internal readonly record struct TaskItem;

    internal readonly record struct CustomItem;

    internal readonly record struct Unsupported;

    internal readonly record struct OutputValueType;

    internal readonly record struct OutputTaskItem;
}

[Flags]
internal enum RemoteTaskParameterFlags
{
    None = 0,
    Vector = 1,
    Required = 2,
    Output = 4,
    ReadOnly = 8,
}

internal sealed class RemoteTaskParameterDescriptor : ITranslatable
{
    private enum WireKind
    {
        String = 0,
        Primitive = 1,
        Enum = 2,
        Path = 3,
        TaskItem = 4,
        CustomItem = 5,
        Unsupported = 6,
        OutputValueType = 7,
        OutputTaskItem = 8,
    }

    private const RemoteTaskParameterFlags AllFlags =
        RemoteTaskParameterFlags.Vector
        | RemoteTaskParameterFlags.Required
        | RemoteTaskParameterFlags.Output
        | RemoteTaskParameterFlags.ReadOnly;

    private string _name = string.Empty;
    private string _declaredTypeName = string.Empty;
    private RemoteTaskParameterKind _kind;
    private RemoteTaskParameterFlags _flags;

    public RemoteTaskParameterDescriptor()
    {
    }

    internal RemoteTaskParameterDescriptor(
        string name,
        string declaredTypeName,
        RemoteTaskParameterKind kind,
        RemoteTaskParameterFlags flags)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(declaredTypeName);

        _name = name;
        _declaredTypeName = declaredTypeName;
        _kind = kind;
        _flags = flags;
        Validate();
    }

    internal string Name => _name;

    internal string DeclaredTypeName => _declaredTypeName;

    internal RemoteTaskParameterKind Kind => _kind;

    internal RemoteTaskParameterFlags Flags => _flags;

    public void Translate(ITranslator translator)
    {
        WireKind kind = default;
        TypeCode primitiveTypeCode = TypeCode.Empty;
        if (translator.Mode == TranslationDirection.WriteToStream)
        {
            Validate();
            kind = _kind switch
            {
                RemoteTaskParameterKind.String => WireKind.String,
                RemoteTaskParameterKind.Primitive => WireKind.Primitive,
                RemoteTaskParameterKind.Enum => WireKind.Enum,
                RemoteTaskParameterKind.Path => WireKind.Path,
                RemoteTaskParameterKind.TaskItem => WireKind.TaskItem,
                RemoteTaskParameterKind.CustomItem => WireKind.CustomItem,
                RemoteTaskParameterKind.Unsupported => WireKind.Unsupported,
                RemoteTaskParameterKind.OutputValueType => WireKind.OutputValueType,
                RemoteTaskParameterKind.OutputTaskItem => WireKind.OutputTaskItem,
            };
        }

        translator.Translate(ref _name);
        translator.Translate(ref _declaredTypeName);
        translator.TranslateEnum(ref kind, (int)kind);
        translator.TranslateEnum(ref _flags, (int)_flags);

        if (kind == WireKind.Primitive)
        {
            if (translator.Mode == TranslationDirection.WriteToStream)
            {
                primitiveTypeCode = ((RemoteTaskParameterKind.Primitive)_kind.Value).Code;
            }

            translator.TranslateEnum(ref primitiveTypeCode, (int)primitiveTypeCode);
        }

        if (translator.Mode == TranslationDirection.ReadFromStream)
        {
            _kind = kind switch
            {
                WireKind.String => new RemoteTaskParameterKind.String(),
                WireKind.Primitive => new RemoteTaskParameterKind.Primitive(primitiveTypeCode),
                WireKind.Enum => new RemoteTaskParameterKind.Enum(),
                WireKind.Path => new RemoteTaskParameterKind.Path(),
                WireKind.TaskItem => new RemoteTaskParameterKind.TaskItem(),
                WireKind.CustomItem => new RemoteTaskParameterKind.CustomItem(),
                WireKind.Unsupported => new RemoteTaskParameterKind.Unsupported(),
                WireKind.OutputValueType => new RemoteTaskParameterKind.OutputValueType(),
                WireKind.OutputTaskItem => new RemoteTaskParameterKind.OutputTaskItem(),
                _ => throw new InvalidDataException("The remote task parameter descriptor contains an unsupported value."),
            };

            Validate();
        }
    }

    internal void Validate()
    {
        if (string.IsNullOrEmpty(_name)
            || string.IsNullOrEmpty(_declaredTypeName)
            || _kind.Value is null
            || (_flags & ~AllFlags) != 0)
        {
            throw new InvalidDataException("The remote task parameter descriptor contains an unsupported value.");
        }

        if ((_kind is RemoteTaskParameterKind.OutputValueType or RemoteTaskParameterKind.OutputTaskItem)
            && (_flags & RemoteTaskParameterFlags.Output) == 0)
        {
            throw new InvalidDataException("The remote task parameter descriptor contains an invalid output-only parameter kind.");
        }
    }
}

internal sealed class RemoteTaskDescriptor : ITranslatable
{
    private string _taskName = string.Empty;
    private string _taskTypeName = string.Empty;
    private string _assemblyPath = string.Empty;
    private string _moduleVersionId = string.Empty;
    private List<RemoteTaskParameterDescriptor> _parameters = [];

    public RemoteTaskDescriptor()
    {
    }

    internal RemoteTaskDescriptor(
        string taskName,
        string taskTypeName,
        string assemblyPath,
        string moduleVersionId,
        IEnumerable<RemoteTaskParameterDescriptor> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrEmpty(taskName);
        ArgumentException.ThrowIfNullOrEmpty(taskTypeName);
        ArgumentException.ThrowIfNullOrEmpty(assemblyPath);
        ArgumentException.ThrowIfNullOrEmpty(moduleVersionId);

        _taskName = taskName;
        _taskTypeName = taskTypeName;
        _assemblyPath = assemblyPath;
        _moduleVersionId = moduleVersionId;
        _parameters = new List<RemoteTaskParameterDescriptor>(parameters);
        Validate();
    }

    internal string TaskName => _taskName;

    internal string TaskTypeName => _taskTypeName;

    internal string AssemblyPath => _assemblyPath;

    internal string ModuleVersionId => _moduleVersionId;

    internal IReadOnlyList<RemoteTaskParameterDescriptor> Parameters => _parameters;

    public void Translate(ITranslator translator)
    {
        if (translator.Mode == TranslationDirection.WriteToStream)
        {
            Validate();
        }

        translator.Translate(ref _taskName);
        translator.Translate(ref _taskTypeName);
        translator.Translate(ref _assemblyPath);
        translator.Translate(ref _moduleVersionId);
        translator.Translate(
            ref _parameters,
            static (ITranslator t, ref RemoteTaskParameterDescriptor parameter) => t.Translate(ref parameter));
        Validate();
    }

    internal static RemoteTaskDescriptor FactoryForDeserialization(ITranslator translator)
        => TranslatableFactory.FactoryForDeserialization<RemoteTaskDescriptor>(translator);

    private void Validate()
    {
        if (string.IsNullOrEmpty(_taskName)
            || string.IsNullOrEmpty(_taskTypeName)
            || string.IsNullOrEmpty(_assemblyPath)
            || !Guid.TryParse(_moduleVersionId, out _)
            || _parameters is null)
        {
            throw new InvalidDataException("The remote task descriptor contains incomplete identity data.");
        }

        foreach (RemoteTaskParameterDescriptor parameter in _parameters)
        {
            if (parameter is null)
            {
                throw new InvalidDataException("The remote task descriptor contains a null parameter.");
            }

            parameter.Validate();
        }
    }
}
