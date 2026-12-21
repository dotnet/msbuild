// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;

namespace Microsoft.Build.Tasks.Deployment.ManifestUtilities;

/// <summary>
///  Provides boolean string conversion helpers for deployment manifest values.
/// </summary>
internal static class ConvertUtil
{
    /// <summary>
    ///  Converts <paramref name="value"/> to a <see langword="bool"/>, returning <see langword="false"/>
    ///  when <paramref name="value"/> is <see langword="null"/>, empty, or not a valid boolean string.
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <returns>
    ///  The converted <see langword="bool"/> value, or <see langword="false"/> if conversion fails.
    /// </returns>
    public static bool ToBoolean(string? value)
        => ToBoolean(value, false);

    /// <summary>
    ///  Converts <paramref name="value"/> to a <see langword="bool"/>, returning
    ///  <paramref name="defaultValue"/> when <paramref name="value"/> is <see langword="null"/>,
    ///  empty, or not a valid boolean string.
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <param name="defaultValue">The value to return if <paramref name="value"/> cannot be converted.</param>
    /// <returns>
    ///  The converted <see langword="bool"/> value, or <paramref name="defaultValue"/> if conversion fails.
    /// </returns>
    public static bool ToBoolean(string? value, bool defaultValue)
    {
        if (!string.IsNullOrEmpty(value))
        {
            if (bool.TryParse(value, out bool result))
            {
                return result;
            }

            Debug.Fail($"Invalid value '{value}' for {nameof(Boolean)}, returning {defaultValue}");
        }

        return defaultValue;
    }
}
