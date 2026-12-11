// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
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
/// Generates the instance API surface that the property-function receiver policy permits and compares it
/// with a reviewed snapshot for each runtime.
/// </summary>
/// <remarks>
/// <para>
/// The policy permits some receiver types in full, so a runtime or SDK update can add callable members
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

    private static readonly Type[] s_memberFilteredReceiverTypes = [typeof(DirectoryInfo), typeof(FileInfo), typeof(StringComparer)];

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

        PolicyTypes().Where(type => !rootedTypes.Contains(type)).ShouldBeEmpty();
    }

    private static IEnumerable<Type> PolicyTypes()
        => PropertyFunctionReceiver.AllowedReceiverTypes.Concat(s_memberFilteredReceiverTypes);

    private static string GenerateSurface()
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Instance members of property-function receiver types, generated from PropertyFunctionReceiver.");
        builder.AppendLine("# '+' means that a chained property function can call the member. '-' means that the policy rejects it.");
        builder.AppendLine("# A property line applies to access by property name. Accessor methods such as set_X are listed separately.");
        builder.AppendLine("# Primitive, enum, and array receivers are permitted by rule and are not listed.");

        Dictionary<Type, List<(Type Subtype, bool Bound)>> subtypesByContract = FindSubtypes();

        foreach (Type type in PolicyTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            builder.AppendLine();
            builder.Append("## ").AppendLine(FormatType(type));

            if (subtypesByContract.TryGetValue(type, out List<(Type Subtype, bool Bound)>? subtypes))
            {
                foreach ((Type subtype, bool bound) in subtypes.OrderBy(entry => entry.Subtype.FullName, StringComparer.Ordinal))
                {
                    builder.Append(bound ? "bound" : "rejected")
                        .Append(subtype.IsVisible ? " public subtype: " : " non-public subtype: ")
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
        bool allowed = !PropertyFunctionReceiver.IsAlwaysExcluded(memberName) && PropertyFunctionReceiver.IsAllowed(type, memberName);
        return (memberName, $"{(allowed ? '+' : '-')} {signature}");
    }

    /// <summary>
    /// Finds the framework implementations of each policy type that bind through that type, and reports
    /// any rejected non-public subtypes for review.
    /// </summary>
    /// <remarks>
    /// Reference assemblies do not contain every implementation, so the list comes from the runtime.
    /// </remarks>
    private static Dictionary<Type, List<(Type Subtype, bool Bound)>> FindSubtypes()
    {
        HashSet<Type> policyTypes = [.. PolicyTypes()];
        var result = new Dictionary<Type, List<(Type Subtype, bool Bound)>>();
        foreach (Assembly assembly in policyTypes.Select(type => type.Assembly).Distinct())
        {
            foreach (Type candidate in GetLoadableTypes(assembly))
            {
                if (candidate.IsInterface || candidate.ContainsGenericParameters || policyTypes.Contains(candidate))
                {
                    continue;
                }

                Type? policyType = candidate.BaseType;
                while (policyType is not null && !policyTypes.Contains(policyType))
                {
                    policyType = policyType.BaseType;
                }

                if (policyType is null)
                {
                    continue;
                }

                Type bindingType = PropertyFunctionReceiver.GetBindingType(candidate);
                bool bound = bindingType != candidate;
                if (!bound && candidate.IsVisible)
                {
                    continue;
                }

                Type contract = bound ? bindingType : policyType;
                if (!result.TryGetValue(contract, out List<(Type Subtype, bool Bound)>? subtypes))
                {
                    result[contract] = subtypes = [];
                }

                subtypes.Add((candidate, bound));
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
