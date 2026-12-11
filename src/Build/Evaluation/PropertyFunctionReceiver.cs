// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Microsoft.Build.Evaluation;

/// <summary>
/// Decides which instance property-function calls ("dotting in") are permitted under the restricted mode.
/// </summary>
/// <remarks>
/// <para>
/// Used when Change Wave 18.15 or the <c>RestrictPropertyFunctionReceivers</c> feature switch is enabled.
/// It limits dotting to a curated, bounded set of receiver types so the members reachable by
/// reflection are predictable and statically known, which keeps the property-function path trim compatible.
/// </para>
/// <para>
/// Common read-only navigation such as <c>$([System.IO.Directory]::GetParent(x).Parent.FullName)</c>
/// remains available; chains that would otherwise reach an open-ended type graph (for example
/// <c>$([System.IO.Directory]::GetParent(x).GetFiles().GetValue(0).OpenWrite())</c>) are not permitted.
/// </para>
/// </remarks>
internal static class PropertyFunctionReceiver
{
    /// <summary>
    /// Non-primitive receiver types whose entire public instance surface is permitted. Primitive types
    /// (the numeric types, <see cref="bool"/>, and <see cref="char"/>) are covered by
    /// <see cref="Type.IsPrimitive"/> in <see cref="IsAllowed"/> and are intentionally not listed here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These are the value-like and text-processing types that common function chains flow through
    /// (string and decimal operations, date math, globalization, regex results).
    /// </para>
    /// </remarks>
    // OSPlatform and the regex collections preserve existing ToString and match-indexing chains.
    // The collections expose no public methods to modify them; CopyTo writes to its destination array.
    private static readonly FrozenSet<Type> s_allowedReceivers = new[]
    {
        typeof(string), typeof(decimal),
        typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan),
        typeof(Guid), typeof(Version), typeof(CultureInfo),
        typeof(Uri), typeof(OSPlatform),
        typeof(Regex), typeof(Match), typeof(Group), typeof(Capture),
        typeof(MatchCollection), typeof(GroupCollection), typeof(CaptureCollection),
    }.ToFrozenSet();

    /// <summary>
    /// The members permitted on a <c>FileSystemInfo</c> (<c>DirectoryInfo</c> / <c>FileInfo</c>):
    /// read-only metadata and navigation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is an allowlist on purpose - enumeration (<c>GetFiles</c>, <c>EnumerateFiles</c>, ...), stream
    /// creation (<c>Open*</c>, <c>Create*</c>), and the members that change the file system (<c>Delete</c>,
    /// <c>MoveTo</c>, <c>CopyTo</c>, <c>Replace</c>, ...) are not listed, so the reachable surface stays
    /// bounded and predictable.
    /// </para>
    /// </remarks>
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
    /// The receiver types whose entire public instance surface is permitted.
    /// </summary>
    /// <remarks>
    /// Tests use this set to generate the reviewed API-surface snapshots and to check the trimming roots.
    /// </remarks>
    internal static FrozenSet<Type> AllowedReceiverTypes => s_allowedReceivers;

    /// <summary>
    /// Returns <see langword="true"/> for instance members that are rejected outside the
    /// <c>EnableAllPropertyFunctions</c> escape hatch, regardless of the receiver restriction.
    /// </summary>
    /// <remarks>
    /// <c>GetType</c> returns an open-ended <see cref="Type"/>, which would make the reachable member surface unpredictable.
    /// </remarks>
    internal static bool IsAlwaysExcluded(string methodName)
        => string.Equals("GetType", methodName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the type to bind instance members against under the restricted mode for a receiver of
    /// runtime type <paramref name="runtimeType"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Keep a directly supported receiver type. Otherwise, bind through the nearest public base type
    /// with its own receiver policy, without crossing an assembly boundary. This covers framework
    /// implementations such as sparse regex matches and string comparers without exposing members
    /// specific to their runtime types.
    /// </para>
    /// <para>
    /// The public contract still determines which members are permitted. Subtyping alone grants
    /// no access, and reflection roots are not a receiver policy.
    /// </para>
    /// </remarks>
    internal static Type GetBindingType(Type runtimeType)
    {
        if (runtimeType == typeof(string) || runtimeType.IsValueType || runtimeType.IsArray
            || IsFrameworkContract(runtimeType))
        {
            return runtimeType;
        }

        for (Type? baseType = runtimeType.BaseType; baseType is not null && baseType.Assembly == runtimeType.Assembly; baseType = baseType.BaseType)
        {
            if (baseType.IsVisible && IsFrameworkContract(baseType))
            {
                return baseType;
            }
        }

        return runtimeType;
    }

    // FileSystemInfo uses its own restricted member policy on the concrete FileInfo/DirectoryInfo types.
    private static bool IsFrameworkContract(Type type) => type == typeof(StringComparer) || s_allowedReceivers.Contains(type);

    /// <summary>
    /// Returns <see langword="true"/> if an instance member named <paramref name="methodName"/> may
    /// be invoked on a receiver of type <paramref name="receiverType"/> under the restricted mode.
    /// </summary>
    internal static bool IsAllowed(Type receiverType, string methodName)
    {
        // Primitives (the numeric types, bool, char), enums, and arrays are permitted in full. These
        // are single flag reads, so they run before the set lookup. Array element access
        // (Array.GetValue) and enum members return values whose runtime type is re-checked at the next
        // chain hop, so every receiver in the chain is validated.
        if (receiverType.IsPrimitive || receiverType.IsEnum || receiverType.IsArray)
        {
            return true;
        }

        // Other value/text types whose entire public instance surface is permitted (string, decimal,
        // date/time, globalization, regex results).
        if (s_allowedReceivers.Contains(receiverType))
        {
            return true;
        }

        if (receiverType == typeof(StringComparer))
        {
            return string.Equals(methodName, nameof(StringComparer.Compare), StringComparison.OrdinalIgnoreCase)
                || string.Equals(methodName, nameof(StringComparer.Equals), StringComparison.OrdinalIgnoreCase)
                || string.Equals(methodName, nameof(StringComparer.GetHashCode), StringComparison.OrdinalIgnoreCase);
        }

        // FileSystemInfo (DirectoryInfo / FileInfo): read-only navigation/metadata members only.
        // The file/directory static functions are registered against the real System.IO types (see
        // Constants.InitializeAvailableMethods), so receivers reached by dotting in (GetParent, Parent,
        // Directory, Root, ...) are always System.IO.*; the Microsoft.IO.Redist variants never surface.
        if (typeof(System.IO.FileSystemInfo).IsAssignableFrom(receiverType))
        {
            return s_fileSystemInfoMembers.Contains(methodName);
        }

        return false;
    }
}
