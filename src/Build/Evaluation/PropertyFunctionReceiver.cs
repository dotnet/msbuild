// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Frozen;
using System.Globalization;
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
    /// Decides whether the receiver restriction allows calling <paramref name="methodName"/> on a receiver
    /// of runtime type <paramref name="runtimeType"/>, and selects the <paramref name="lookupType"/> MSBuild
    /// searches for the member.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Callers must check <see cref="IsAlwaysExcluded"/> first, because always-excluded members such as
    /// <c>GetType</c> remain blocked even when the receiver restriction is disabled.
    /// </para>
    /// <para>
    /// When <paramref name="runtimeType"/> is a subtype of an allowed receiver type (for example, a sparse
    /// regex match or <c>StringComparer.OrdinalIgnoreCase</c>), <paramref name="lookupType"/> is the most-derived
    /// allowed base type (<see cref="Match"/> or <see cref="StringComparer"/>). Every allowed receiver type is
    /// public and preserved for trimming; lookup on the base type hides members declared only on the subtype,
    /// while virtual calls still invoke the receiver's override.
    /// </para>
    /// </remarks>
    internal static bool TryResolveLookupType(Type runtimeType, string methodName, out Type lookupType)
    {
        // Fast path for the most common chained receivers. Primitive, enum, and array receivers are
        // allowed without individual allowlist entries; Array.GetValue can return any object, whose
        // type MSBuild checks before the next call in the chain.
        if (runtimeType == typeof(string) || runtimeType.IsPrimitive || runtimeType.IsEnum || runtimeType.IsArray)
        {
            lookupType = runtimeType;
            return true;
        }

        if (s_allowedReceivers.Contains(runtimeType))
        {
            lookupType = runtimeType;
            return true;
        }

        // Value types inherit only ValueType -> object, neither of which is in the allowlist.
        if (!runtimeType.IsValueType)
        {
            // Property functions such as Directory.GetParent return System.IO types, not their
            // Microsoft.IO.Redist equivalents, so this check only needs to cover System.IO.FileSystemInfo.
            if (typeof(System.IO.FileSystemInfo).IsAssignableFrom(runtimeType))
            {
                lookupType = runtimeType;
                return s_fileSystemInfoMembers.Contains(methodName);
            }

            // Walk BaseType to find the most-derived allowed ancestor (for example, MatchSparse -> Match
            // rather than Group or Capture, and OrdinalIgnoreCaseComparer -> StringComparer).
            for (Type? baseType = runtimeType.BaseType; baseType is not null && baseType != typeof(object); baseType = baseType.BaseType)
            {
                if (s_allowedReceivers.Contains(baseType))
                {
                    lookupType = baseType;
                    return true;
                }
            }
        }

        lookupType = runtimeType;
        return false;
    }
}
