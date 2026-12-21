// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.Shared;

namespace Microsoft.Build.Tasks;

/// <summary>
/// Parses the <c>Include</c> and <c>Exclude</c> patterns of the tasks that extract archives, <see cref="Unzip"/> and <c>Untar</c>.
/// </summary>
internal static class ArchiveEntryPatterns
{
    /// <summary>
    /// Splits a ';'-separated <c>Include</c> or <c>Exclude</c> value into patterns that are normalized like the entry names that
    /// they're matched against. Empty patterns are removed.
    /// </summary>
    /// <param name="value">The value of the parameter.</param>
    /// <param name="prepare">An optional transformation to apply to each pattern before it's normalized.</param>
    /// <returns>The normalized patterns.</returns>
    internal static string[] Split(string value, Func<string, string>? prepare = null)
    {
        List<string> patterns = [];

        foreach (string pattern in value.Split(MSBuildConstants.SemicolonChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = FileMatcher.Normalize(prepare is null ? pattern : prepare(pattern));
            if (normalized.Length > 0)
            {
                patterns.Add(normalized);
            }
        }

        return [.. patterns];
    }
}
