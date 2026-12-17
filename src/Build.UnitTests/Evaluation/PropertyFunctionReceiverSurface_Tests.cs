// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Internal;
using Shouldly;
using Xunit;
using static VerifyXunit.Verifier;

namespace Microsoft.Build.UnitTests.Evaluation;

/// <summary>
/// Lists the public instance members of each receiver type, marks whether a chained property function can
/// call each one, and compares the result with a reviewed snapshot for each runtime.
/// </summary>
/// <remarks>
/// <para>
/// MSBuild allows all members of some receiver types, so a runtime or SDK update can add callable members
/// without a change in MSBuild. A snapshot difference shows each added, removed, or changed member.
/// Review each difference before you accept the new snapshot. To reject a member, change
/// <see cref="PropertyFunctionReceiver"/> and generate the snapshot again.
/// </para>
/// <para>
/// .NET Framework and .NET expose different members, so each runtime has its own snapshot.
/// </para>
/// </remarks>
public class PropertyFunctionReceiverSurface_Tests
{
    private const BindingFlags InstanceMembers = BindingFlags.Public | BindingFlags.Instance;

    private static readonly Type[] s_memberFilteredReceiverTypes = [typeof(DirectoryInfo), typeof(FileInfo)];

    public PropertyFunctionReceiverSurface_Tests() => UseProjectRelativeDirectory("Snapshots");

    // Use stable names instead of Verify runtime-version suffixes, so a runtime update shows as a snapshot difference.
    [Fact]
    public Task PermittedReceiverSurface_MatchesReviewedSnapshot()
        => Verify(GenerateSurface())
#if NET
            .UseTextForParameters("DotNet");
#else
            .UseTextForParameters("NetFramework");
#endif

    [Fact]
    public void PermittedReceiverTypes_ArePreservedForTrimming()
    {
        MethodInfo initialize = typeof(AvailableStaticMethods).GetMethod("InitializeAvailableMethods", BindingFlags.NonPublic | BindingFlags.Static)!;
        HashSet<Type> rootedTypes = initialize.GetCustomAttributesData()
            .Where(attribute => attribute.AttributeType.Name == "DynamicDependencyAttribute")
            .SelectMany(attribute => attribute.ConstructorArguments)
            .Select(argument => argument.Value)
            .OfType<Type>()
            .ToHashSet();

        ReceiverTypes().Where(type => !rootedTypes.Contains(type)).ShouldBeEmpty();
    }

    [Fact]
    public void AvailableStaticMethodTypes_AreCoveredByReceiverPolicy()
    {
        MethodInfo initialize = typeof(AvailableStaticMethods).GetMethod("InitializeAvailableMethods", BindingFlags.NonPublic | BindingFlags.Static)!;
        initialize.Invoke(null, null);

        FieldInfo field = typeof(AvailableStaticMethods).GetField("s_availableStaticMethods", BindingFlags.NonPublic | BindingFlags.Static)!;
        var methods = (ConcurrentDictionary<string, Tuple<string, Type>>)field.GetValue(null)!;

        List<Type> uncovered = [];
        foreach (Tuple<string, Type> entry in methods.Values.Distinct())
        {
            Type? type = entry.Item2 ?? (entry.Item1 is not null ? Type.GetType(entry.Item1) : null);
            if (type is null || (type.IsAbstract && type.IsSealed) || type == typeof(Enum))
            {
                continue;
            }

            if (!PropertyFunctionReceiver.TryResolveLookupType(type, nameof(object.ToString), out _))
            {
                uncovered.Add(type);
            }
        }

        uncovered.ShouldBeEmpty();
    }

    private static IEnumerable<Type> ReceiverTypes()
        => PropertyFunctionReceiver.AllowedReceiverTypes.Concat(s_memberFilteredReceiverTypes);

    private static string GenerateSurface()
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Instance members of property-function receiver types, generated from PropertyFunctionReceiver.");
        builder.AppendLine("# '+' means that a chained property function can call the member. '-' means that it cannot.");
        builder.AppendLine("# A property line applies to access by property name. Accessor methods such as set_X are listed separately.");
        builder.AppendLine("# Primitive, enum, and array receivers are permitted by rule and are not listed.");

        Dictionary<Type, List<(Type Subtype, bool UsesReceiverType)>> subtypesByReceiverType = FindSubtypes();

        foreach (Type type in ReceiverTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            builder.AppendLine();
            builder.Append("## ").AppendLine(FormatType(type));

            if (subtypesByReceiverType.TryGetValue(type, out List<(Type Subtype, bool UsesReceiverType)>? subtypes))
            {
                foreach ((Type subtype, bool usesReceiverType) in subtypes.OrderBy(entry => entry.Subtype.FullName, StringComparer.Ordinal))
                {
                    builder.Append(usesReceiverType ? "lookup type for subtype: " : "rejected subtype: ")
                        .AppendLine(subtype.FullName);
                }
            }

            foreach (string line in DescribeMembers(type)
                .Distinct()
                .OrderBy(member => member.Name, StringComparer.Ordinal)
                .ThenBy(member => member.Line, StringComparer.Ordinal)
                .Select(member => member.Line))
            {
                builder.AppendLine(line);
            }
        }

        return builder.ToString();
    }

    private static IEnumerable<(string Name, string Line)> DescribeMembers(Type type)
    {
        foreach (FieldInfo field in type.GetFields(InstanceMembers))
        {
            yield return Describe(type, field.Name, $"field {FormatType(field.FieldType)} {field.Name}");
        }

        foreach (PropertyInfo property in type.GetProperties(InstanceMembers))
        {
            string parameters = property.GetIndexParameters() is { Length: > 0 } indexParameters
                ? $"[{FormatParameters(indexParameters)}]"
                : string.Empty;
            string accessors = (property.GetMethod?.IsPublic == true ? "get; " : string.Empty)
                + (property.SetMethod?.IsPublic == true ? "set; " : string.Empty);
            yield return Describe(type, property.Name, $"property {FormatType(property.PropertyType)} {property.Name}{parameters} {{ {accessors}}}");
        }

        // Accessor methods are listed too: a property function can call them by name, for example set_IsReadOnly(true).
        foreach (MethodInfo method in type.GetMethods(InstanceMembers))
        {
            string genericArguments = method.IsGenericMethodDefinition
                ? $"<{string.Join(", ", method.GetGenericArguments().Select(FormatType))}>"
                : string.Empty;
            yield return Describe(type, method.Name, $"method {FormatType(method.ReturnType)} {method.Name}{genericArguments}({FormatParameters(method.GetParameters())})");
        }
    }

    private static (string Name, string Line) Describe(Type type, string memberName, string signature)
    {
        bool allowed = !PropertyFunctionReceiver.IsAlwaysExcluded(memberName)
            && PropertyFunctionReceiver.TryResolveLookupType(type, memberName, out _);
        return (memberName, $"{(allowed ? '+' : '-')} {signature}");
    }

    /// <summary>
    /// Finds framework subtypes of each receiver type. The result lists subtypes that use the receiver type
    /// as their lookup type, and non-public subtypes that do not. Other public subtypes are checked as
    /// receiver types in their own right, so they are not listed.
    /// </summary>
    /// <remarks>
    /// Reference assemblies do not contain every implementation, so the list comes from the runtime.
    /// </remarks>
    private static Dictionary<Type, List<(Type Subtype, bool UsesReceiverType)>> FindSubtypes()
    {
        HashSet<Type> receiverTypes = [.. ReceiverTypes()];
        var result = new Dictionary<Type, List<(Type Subtype, bool UsesReceiverType)>>();
        foreach (Assembly assembly in receiverTypes.Select(type => type.Assembly).Distinct())
        {
            foreach (Type candidate in GetLoadableTypes(assembly))
            {
                if (candidate.IsInterface || candidate.ContainsGenericParameters || receiverTypes.Contains(candidate))
                {
                    continue;
                }

                Type? receiverType = candidate.BaseType;
                while (receiverType is not null && !receiverTypes.Contains(receiverType))
                {
                    receiverType = receiverType.BaseType;
                }

                if (receiverType is null)
                {
                    continue;
                }

                bool usesReceiverType = PropertyFunctionReceiver.TryResolveLookupType(candidate, nameof(object.ToString), out Type lookupType)
                    && lookupType == receiverType;
                if (!usesReceiverType && candidate.IsVisible)
                {
                    continue;
                }

                if (!result.TryGetValue(receiverType, out List<(Type Subtype, bool UsesReceiverType)>? subtypes))
                {
                    result[receiverType] = subtypes = [];
                }

                subtypes.Add((candidate, usesReceiverType));
            }
        }

        return result;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.OfType<Type>();
        }
    }

    private static string FormatParameters(ParameterInfo[] parameters)
        => string.Join(", ", parameters.Select(FormatParameter));

    private static string FormatParameter(ParameterInfo parameter)
    {
        Type type = parameter.ParameterType;
        if (!type.IsByRef)
        {
            return parameter.IsDefined(typeof(ParamArrayAttribute), false) ? $"params {FormatType(type)}" : FormatType(type);
        }

        string modifier = parameter.IsOut ? "out" : parameter.IsIn ? "in" : "ref";
        return $"{modifier} {FormatType(type.GetElementType()!)}";
    }

    private static string FormatType(Type type)
    {
        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        if (type.IsByRef)
        {
            return $"ref {FormatType(type.GetElementType()!)}";
        }

        if (type.IsArray)
        {
            return $"{FormatType(type.GetElementType()!)}[{new string(',', type.GetArrayRank() - 1)}]";
        }

        if (type.IsPointer)
        {
            return $"{FormatType(type.GetElementType()!)}*";
        }

        string name = type.IsNested ? $"{FormatType(type.DeclaringType!)}.{type.Name}" : $"{type.Namespace}.{type.Name}";
        if (!type.IsGenericType)
        {
            return name;
        }

        int arity = name.IndexOf('`');
        return $"{(arity < 0 ? name : name.Substring(0, arity))}<{string.Join(", ", type.GetGenericArguments().Select(FormatType))}>";
    }
}
