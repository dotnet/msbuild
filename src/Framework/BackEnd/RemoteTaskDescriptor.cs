// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Microsoft.Build.BackEnd;

internal static class RemoteTaskDescriptorFormat
{
    internal const byte MinimumVersion = 1;
    internal const byte PrimitiveTypeCodeVersion = 2;
    internal const byte OutputTypeVersion = 3;
    internal const byte CurrentVersion = OutputTypeVersion;

    internal static byte NegotiateVersion(byte peerMinimumVersion, byte peerMaximumVersion)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(peerMinimumVersion, peerMaximumVersion);

        byte version = Math.Min(CurrentVersion, peerMaximumVersion);
        if (version < Math.Max(MinimumVersion, peerMinimumVersion))
        {
            throw new NotSupportedException("The peer does not support a compatible remote task descriptor format.");
        }

        return version;
    }

    internal static void ValidateVersion(byte version)
    {
        if (version < MinimumVersion || version > CurrentVersion)
        {
            throw new NotSupportedException($"Remote task descriptor format version {version} is not supported.");
        }
    }
}

internal enum RemoteTaskParameterKind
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
    private const RemoteTaskParameterFlags AllFlags =
        RemoteTaskParameterFlags.Vector
        | RemoteTaskParameterFlags.Required
        | RemoteTaskParameterFlags.Output
        | RemoteTaskParameterFlags.ReadOnly;

    private string _name = string.Empty;
    private string _declaredTypeName = string.Empty;
    private RemoteTaskParameterKind _kind;
    private RemoteTaskParameterFlags _flags;
    private byte _formatVersion = RemoteTaskDescriptorFormat.CurrentVersion;
    private TypeCode _primitiveTypeCode;

    public RemoteTaskParameterDescriptor()
    {
    }

    internal RemoteTaskParameterDescriptor(
        string name,
        string declaredTypeName,
        RemoteTaskParameterKind kind,
        RemoteTaskParameterFlags flags,
        byte formatVersion = RemoteTaskDescriptorFormat.CurrentVersion,
        TypeCode primitiveTypeCode = TypeCode.Empty)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(declaredTypeName);

        _name = name;
        _declaredTypeName = declaredTypeName;
        _kind = kind;
        _flags = flags;
        _formatVersion = formatVersion;
        _primitiveTypeCode = primitiveTypeCode;
        Validate();
    }

    internal byte FormatVersion => _formatVersion;

    internal string Name => _name;

    internal string DeclaredTypeName => _declaredTypeName;

    internal RemoteTaskParameterKind Kind => _kind;

    internal RemoteTaskParameterFlags Flags => _flags;

    internal TypeCode PrimitiveTypeCode => _primitiveTypeCode;

    public void Translate(ITranslator translator)
    {
        if (translator.Mode == TranslationDirection.WriteToStream)
        {
            Validate();
        }

        translator.Translate(ref _formatVersion);
        RemoteTaskDescriptorFormat.ValidateVersion(_formatVersion);
        translator.Translate(ref _name);
        translator.Translate(ref _declaredTypeName);
        translator.TranslateEnum(ref _kind, (int)_kind);
        translator.TranslateEnum(ref _flags, (int)_flags);
        if (_formatVersion >= RemoteTaskDescriptorFormat.PrimitiveTypeCodeVersion)
        {
            translator.TranslateEnum(ref _primitiveTypeCode, (int)_primitiveTypeCode);
        }
        else if (translator.Mode == TranslationDirection.ReadFromStream)
        {
            _primitiveTypeCode = TypeCode.Empty;
        }
        Validate();
    }

    internal void Validate()
    {
        RemoteTaskDescriptorFormat.ValidateVersion(_formatVersion);

        if (string.IsNullOrEmpty(_name)
            || string.IsNullOrEmpty(_declaredTypeName)
            || !Enum.IsDefined(typeof(RemoteTaskParameterKind), _kind)
            || (_flags & ~AllFlags) != 0)
        {
            throw new InvalidDataException("The remote task parameter descriptor contains an unsupported value.");
        }

        if ((_kind is RemoteTaskParameterKind.OutputValueType or RemoteTaskParameterKind.OutputTaskItem)
            && (_formatVersion < RemoteTaskDescriptorFormat.OutputTypeVersion
                || (_flags & RemoteTaskParameterFlags.Output) == 0))
        {
            throw new InvalidDataException("The remote task parameter descriptor contains an invalid output-only parameter kind.");
        }

        bool hasPrimitiveTypeCode = _formatVersion >= RemoteTaskDescriptorFormat.PrimitiveTypeCodeVersion
            && _kind == RemoteTaskParameterKind.Primitive;
        if (hasPrimitiveTypeCode
                ? !IsSupportedPrimitiveTypeCode(_primitiveTypeCode)
                : _primitiveTypeCode != TypeCode.Empty)
        {
            throw new InvalidDataException("The remote task parameter descriptor contains an invalid primitive type code.");
        }
    }

    private static bool IsSupportedPrimitiveTypeCode(TypeCode typeCode)
        => typeCode is TypeCode.Boolean
            or TypeCode.Char
            or TypeCode.Byte
            or TypeCode.SByte
            or TypeCode.Int16
            or TypeCode.UInt16
            or TypeCode.Int32
            or TypeCode.UInt32
            or TypeCode.Int64
            or TypeCode.UInt64
            or TypeCode.Single
            or TypeCode.Double
            or TypeCode.Decimal
            or TypeCode.DateTime;
}

internal sealed class RemoteTaskDescriptor : ITranslatable
{
    private string _taskName = string.Empty;
    private string _taskTypeName = string.Empty;
    private string _assemblyPath = string.Empty;
    private string _moduleVersionId = string.Empty;
    private List<RemoteTaskParameterDescriptor> _parameters = [];
    private byte _formatVersion = RemoteTaskDescriptorFormat.CurrentVersion;

    public RemoteTaskDescriptor()
    {
    }

    internal RemoteTaskDescriptor(
        string taskName,
        string taskTypeName,
        string assemblyPath,
        string moduleVersionId,
        IEnumerable<RemoteTaskParameterDescriptor> parameters,
        byte formatVersion = RemoteTaskDescriptorFormat.CurrentVersion)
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
        _formatVersion = formatVersion;
        Validate();
    }

    internal byte FormatVersion => _formatVersion;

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

        translator.Translate(ref _formatVersion);
        RemoteTaskDescriptorFormat.ValidateVersion(_formatVersion);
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
        RemoteTaskDescriptorFormat.ValidateVersion(_formatVersion);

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

            if (parameter.FormatVersion != _formatVersion)
            {
                throw new InvalidDataException("The remote task descriptor contains a parameter with a different format version.");
            }
        }
    }
}
