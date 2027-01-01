// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Linq;
using Microsoft.Build.Internal;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class PathSeparatorNormalizingOrdinalComparer_Tests
{
    private static readonly PathSeparatorNormalizingOrdinalComparer s_comparer = PathSeparatorNormalizingOrdinalComparer.Instance;

    /// <summary>
    /// A path compares as equal to an identical copy of itself, including paths that mix both separators.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("a/b.cs")]
    [InlineData("a\\b.cs")]
    [InlineData("a\\b/c.cs")]
    public void IdenticalPathsAreEqual(string path)
    {
        s_comparer.Compare(path, new string(path.ToCharArray())).ShouldBe(0);
    }

    /// <summary>
    /// The first path sorts before the second. The pairs cover case-sensitive ordering
    /// (uppercase before lowercase, and case variants not being equal), both separators sorting
    /// after '-' and '.' but before digits and letters, '/' sorting immediately before '\',
    /// '_' sorting between uppercase and lowercase letters, prefixes sorting first, and null sorting before any string.
    /// </summary>
    [Theory]
    [InlineData("A.cs", "a.cs")]
    [InlineData("Z.cs", "a.cs")]
    [InlineData("Sub2/r.cs", "sub/p.cs")]
    [InlineData("Z.cs", "_x.cs")]
    [InlineData("_x.cs", "a.cs")]
    [InlineData("a-b.cs", "a.cs")]
    [InlineData("a.cs", "a/z.cs")]
    [InlineData("a.cs", "a\\z.cs")]
    [InlineData("a/z.cs", "a0.cs")]
    [InlineData("a\\z.cs", "a0.cs")]
    [InlineData("a/z.cs", "ab.cs")]
    [InlineData("a\\z.cs", "ab.cs")]
    [InlineData("sub/p.cs", "sub2/r.cs")]
    [InlineData("sub\\p.cs", "sub2\\r.cs")]
    [InlineData("/", "\\")]
    [InlineData("a/b.cs", "a\\b.cs")]
    [InlineData("a/c.cs", "a\\b.cs")]
    [InlineData("a/b\\c.cs", "a\\b/c.cs")]
    [InlineData("a/b", "a/c")]
    [InlineData("a\\b", "a\\c")]
    [InlineData("a", "a/b")]
    [InlineData("a", "a\\b")]
    [InlineData("", "a")]
    [InlineData(null, "")]
    public void FirstPathSortsBeforeSecond(string? smaller, string? larger)
    {
        s_comparer.Compare(smaller, larger).ShouldBeLessThan(0);
        s_comparer.Compare(larger, smaller).ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// The same set of relative paths, reported with '\' on Windows and with '/' on Unix,
    /// sorts into the same order, regardless of the order the paths were enumerated in.
    /// </summary>
    [Fact]
    public void SortOrderIsIndependentOfSeparatorAndInputOrder()
    {
        string[] unixPaths = ["sub/p.cs", "a.cs", "Z.cs", "a/z.cs", "_x.cs", "Sub2/r.cs", "ab.cs", "a0.cs", "a-b.cs", "sub/deep/q.cs", "a/A0.cs"];
        string[] windowsPaths = unixPaths.Reverse().Select(path => path.Replace('/', '\\')).ToArray();

        Array.Sort(unixPaths, s_comparer);
        Array.Sort(windowsPaths, s_comparer);

        string[] expected = ["Sub2/r.cs", "Z.cs", "_x.cs", "a-b.cs", "a.cs", "a/A0.cs", "a/z.cs", "a0.cs", "ab.cs", "sub/deep/q.cs", "sub/p.cs"];
        unixPaths.ShouldBe(expected);
        windowsPaths.Select(path => path.Replace('\\', '/')).ShouldBe(expected);
    }

    /// <summary>
    /// On a file system where '\' is a legal file name character, a file named "a\b" and a file "b" in directory
    /// "a" do not compare as equal, so they sort into the same order regardless of enumeration order.
    /// </summary>
    [Fact]
    public void BackslashInFileNameSortsAfterDirectorySeparator()
    {
        string[] paths = ["a\\b", "a/b", "a\\a", "a/c"];
        string[] reversed = paths.Reverse().ToArray();

        Array.Sort(paths, s_comparer);
        Array.Sort(reversed, s_comparer);

        string[] expected = ["a/b", "a/c", "a\\a", "a\\b"];
        paths.ShouldBe(expected);
        reversed.ShouldBe(expected);
    }
}
