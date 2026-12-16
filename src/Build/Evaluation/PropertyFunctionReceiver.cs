// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Microsoft.Build.Evaluation;

/// <summary>
/// Decides which instance members a chained property function can call when the receiver restriction is active.
/// </summary>
/// <remarks>
/// <para>
/// Terms:
/// <list type="bullet">
/// <item><description><b>Receiver</b>: the value that a chained member is called on, such as the
/// <c>DirectoryInfo</c> in <c>$([System.IO.Directory]::GetParent(x).FullName)</c>.</description></item>
/// <item><description><b>Allowed receiver type</b>: a type whose public instance members can be called,
/// except for members such as <c>GetType</c> that require the escape hatch.</description></item>
/// <item><description><b>Lookup type</b>: the type that MSBuild searches for the member.</description></item>
/// <item><description><b>Receiver restriction</b>: active when Change Wave 18.15 or the
/// <c>RestrictPropertyFunctionReceivers</c> feature switch is enabled, and the
/// <c>EnableAllPropertyFunctions</c> escape hatch is not.</description></item>
/// </list>
/// </para>
/// <para>
/// The restriction keeps the set of members reachable by reflection small and known, so trimmed hosts can preserve them.
/// It is not a security sandbox.
/// </para>
/// </remarks>
internal static class PropertyFunctionReceiver
{
    // These types keep common chains working, including comparer calls and regex match indexing.
    // UriBuilder setters change only the builder. The regex collections are read-only, but CopyTo
    // writes to the caller's array.
    private static readonly FrozenSet<Type> s_allowedReceivers = new[]
    {
        typeof(string), typeof(decimal), typeof(StringComparer),
        typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan),
        typeof(Guid), typeof(Version), typeof(CultureInfo),
        typeof(Uri), typeof(UriBuilder), typeof(OSPlatform), typeof(System.OperatingSystem),
        typeof(Regex), typeof(Match), typeof(Group), typeof(Capture),
        typeof(MatchCollection), typeof(GroupCollection), typeof(CaptureCollection),
    }.ToFrozenSet();

    // Use a member allowlist for FileInfo and DirectoryInfo. This keeps navigation such as
    // Directory.GetParent(path).Parent.FullName available without allowing GetFiles, OpenWrite, or Delete.
    private static readonly FrozenSet<string> s_fileSystemInfoMembers = new[]
    {
        "FullName", "Name", "Exists", "Extension", "Length", "DirectoryName",
        "IsReadOnly", "LinkTarget", "ToString",
        "Parent", "Root", "Directory",
        "Attributes",
        "CreationTime", "CreationTimeUtc",
        "LastAccessTime", "LastAccessTimeUtc",
        "LastWriteTime", "LastWriteTimeUtc",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The allowed receiver types. Tests compare their members with snapshots and check that each type
    /// has a <c>DynamicDependency</c> annotation in <c>AvailableStaticMethods</c> to preserve its members.
    /// </summary>
    internal static FrozenSet<Type> AllowedReceiverTypes => s_allowedReceivers;

    /// <summary>
    /// Returns <see langword="true"/> for members that only the <c>EnableAllPropertyFunctions</c> escape hatch allows.
    /// </summary>
    /// <remarks>
    /// <c>GetType</c> is an entry point to reflection. Allowing chains through <see cref="Type"/>
    /// would make the set of reachable members hard to bound.
    /// </remarks>
    internal static bool IsAlwaysExcluded(string methodName)
        => string.Equals("GetType", methodName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the lookup type for a receiver: the first allowed receiver type in the inheritance chain of
    /// <paramref name="runtimeType"/>, or <paramref name="runtimeType"/> if no type in the chain is allowed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The search starts with <paramref name="runtimeType"/> and stops at the boundary of its assembly.
    /// For example, a sparse regex match uses <see cref="Match"/>, and
    /// <c>StringComparer.OrdinalIgnoreCase</c> uses <see cref="StringComparer"/>.
    /// Lookup on a base type hides members declared only on the subtype. A virtual call can still run
    /// the receiver's override. Staying in the same assembly prevents a subtype from another assembly
    /// from gaining access through an allowed base type.
    /// </para>
    /// <para>
    /// The visibility of <paramref name="runtimeType"/> does not matter. Every allowed receiver type is public.
    /// Selecting a lookup type does not grant access. <see cref="IsAllowed"/> still checks the member.
    /// </para>
    /// </remarks>
    internal static Type GetLookupType(Type runtimeType)
    {
        Assembly runtimeAssembly = runtimeType.Assembly;
        for (Type? type = runtimeType; type is not null && type.Assembly == runtimeAssembly; type = type.BaseType)
        {
            if (s_allowedReceivers.Contains(type))
            {
                return type;
            }
        }

        return runtimeType;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the receiver restriction allows a member named
    /// <paramref name="methodName"/> on the lookup type <paramref name="receiverType"/>.
    /// </summary>
    internal static bool IsAllowed(Type receiverType, string methodName)
    {
        // Type flags cover primitives, enums, and arrays without individual allowlist entries.
        // Array.GetValue can return any object. MSBuild checks its type before the next call in the chain.
        if (receiverType.IsPrimitive || receiverType.IsEnum || receiverType.IsArray)
        {
            return true;
        }

        if (s_allowedReceivers.Contains(receiverType))
        {
            return true;
        }

        // Property functions such as Directory.GetParent return System.IO types, not their
        // Microsoft.IO.Redist equivalents, so this check only needs to cover System.IO.FileSystemInfo.
        if (typeof(System.IO.FileSystemInfo).IsAssignableFrom(receiverType))
        {
            return s_fileSystemInfoMembers.Contains(methodName);
        }

        return false;
    }
}
