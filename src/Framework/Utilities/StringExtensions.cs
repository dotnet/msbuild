// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Shared;

namespace Microsoft.Build.Utilities;

internal static class StringExtensions
{
    /// <summary>
    ///  Converts <paramref name="s"/> to a <see langword="bool"/> using MSBuild boolean conventions
    ///  (<c>true</c>/<c>false</c>, <c>on</c>/<c>off</c>, <c>yes</c>/<c>no</c>, and <c>!</c>-negated
    ///  forms), treating <see langword="null"/> or whitespace as <see langword="false"/>.
    /// </summary>
    /// <param name="s">The string to convert.</param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="s"/> represents a valid MSBuild boolean
    ///  <see langword="true"/> value; <see langword="false"/> if it represents <see langword="false"/>
    ///  or is <see langword="null"/> or whitespace.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///  <paramref name="s"/> is not <see langword="null"/>, whitespace, or a valid MSBuild boolean
    ///  representation.
    /// </exception>
    public static bool IsMSBuildTrueString(this string? s)
        => ConversionUtilities.ConvertToBoolean(s, nullOrWhitespaceIsFalse: true);

    /// <summary>
    ///  Determines whether <paramref name="s"/> evaluates to <see langword="false"/> using MSBuild
    ///  boolean conventions (<c>true</c>/<c>false</c>, <c>on</c>/<c>off</c>, <c>yes</c>/<c>no</c>,
    ///  and <c>!</c>-negated forms), treating <see langword="null"/> or whitespace as
    ///  <see langword="false"/>.
    /// </summary>
    /// <param name="s">The string to convert.</param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="s"/> represents a valid MSBuild boolean
    ///  <see langword="false"/> value or is <see langword="null"/> or whitespace; otherwise,
    ///  <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///  <paramref name="s"/> is not <see langword="null"/>, whitespace, or a valid MSBuild boolean
    ///  representation.
    /// </exception>
    public static bool IsMSBuildFalseString(this string? s)
        => !ConversionUtilities.ConvertToBoolean(s, nullOrWhitespaceIsFalse: true);
}
