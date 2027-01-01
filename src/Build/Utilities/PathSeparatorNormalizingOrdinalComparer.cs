// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;

namespace Microsoft.Build.Internal;

/// <summary>
/// Compares paths ordinally (case-sensitively, by UTF-16 code unit), except that <c>'\'</c> sorts immediately
/// after <c>'/'</c>: both separators order the same way against every other character, and <c>'/'</c> sorts
/// before <c>'\'</c>. Because no character lies between <c>'/'</c> (U+002F) and <c>'0'</c> (U+0030), this is a
/// total order. Sorting paths with this comparer gives the same order on every OS, regardless of the directory
/// separator the file system reports.
/// </summary>
internal sealed class PathSeparatorNormalizingOrdinalComparer : IComparer<string?>
{
    public static readonly PathSeparatorNormalizingOrdinalComparer Instance = new();

    private PathSeparatorNormalizingOrdinalComparer()
    {
    }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        int length = x.Length < y.Length ? x.Length : y.Length;
        for (int i = 0; i < length; i++)
        {
            char cx = x[i];
            char cy = y[i];
            if (cx != cy)
            {
                if (cx == '\\')
                {
                    if (cy == '/')
                    {
                        return 1;
                    }

                    cx = '/';
                }
                else if (cy == '\\')
                {
                    if (cx == '/')
                    {
                        return -1;
                    }

                    cy = '/';
                }

                return cx - cy;
            }
        }

        return x.Length - y.Length;
    }
}
