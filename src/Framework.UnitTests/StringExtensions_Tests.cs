// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class StringExtensions_Tests
{
#if !NET
    [Theory]
    [InlineData("a", "a", "x", StringComparison.CurrentCulture, "x")]
    [InlineData("ab", "ab", "x", StringComparison.CurrentCulture, "x")]
    [InlineData("ab", "ab", "xyz", StringComparison.CurrentCulture, "xyz")]
    [InlineData("ab12", "ab", "x", StringComparison.CurrentCulture, "x12")]
    [InlineData("ab12", "ab", "xyz", StringComparison.CurrentCulture, "xyz12")]
    [InlineData("a12", "a", "xyz", StringComparison.CurrentCulture, "xyz12")]
    [InlineData("12ab", "ab", "x", StringComparison.CurrentCulture, "12x")]
    [InlineData("12ab", "ab", "xyz", StringComparison.CurrentCulture, "12xyz")]
    [InlineData("12a", "a", "xyz", StringComparison.CurrentCulture, "12xyz")]
    [InlineData("12ab345ab56", "ab", "x", StringComparison.CurrentCulture, "12x345x56")]
    [InlineData("12ab345ab56", "ab", "xyz", StringComparison.CurrentCulture, "12xyz345xyz56")]
    [InlineData("ab", "ab", null, StringComparison.CurrentCulture, "")]
    [InlineData("ab12", "ab", null, StringComparison.CurrentCulture, "12")]
    [InlineData("a12", "a", null, StringComparison.CurrentCulture, "12")]
    [InlineData("12ab", "ab", null, StringComparison.CurrentCulture, "12")]
    [InlineData("12ab345ab56", "ab", null, StringComparison.CurrentCulture, "1234556")]
    [InlineData("12ab345ab56", "ab", "", StringComparison.CurrentCulture, "1234556")]
    [InlineData("aaa", "aa", "x", StringComparison.CurrentCulture, "xa")]
    [InlineData("aaa", "aa", "a", StringComparison.CurrentCulture, "aa")]
    [InlineData("a", "a", "a", StringComparison.CurrentCulture, "a")]
    [InlineData("ab", "ab", "ab", StringComparison.CurrentCulture, "ab")]
    [InlineData("abab", "ab", "", StringComparison.CurrentCulture, "")]
    [InlineData("abab", "ab", "x", StringComparison.CurrentCulture, "xx")]
    [InlineData("1abab2", "ab", "x", StringComparison.CurrentCulture, "1xx2")]
    [InlineData("12ab34", "ab", "abc", StringComparison.CurrentCulture, "12abc34")]
    [InlineData("", "ab", "abc", StringComparison.CurrentCulture, "")]
    [InlineData("abc", "x", "y", StringComparison.CurrentCulture, "abc")]
    [InlineData("", "x", "y", StringComparison.CurrentCulture, "")]
    [InlineData(@"$(MsBuildExtensionsPath)\build.props", "$(MSBuildExtensionsPath)", @"c:\build", StringComparison.OrdinalIgnoreCase, @"c:\build\build.props")]
    public void ReplaceWithStringComparerTest(string value, string oldValue, string? newValue, StringComparison stringComparison, string expected)
        => value.Replace(oldValue, newValue, stringComparison).ShouldBe(expected);

    [Theory]
    [InlineData(null, "ab", "x", StringComparison.CurrentCulture, typeof(ArgumentNullException))]
    [InlineData("ab", null, "x", StringComparison.CurrentCulture, typeof(ArgumentNullException))]
    [InlineData("ab", "", "x", StringComparison.CurrentCulture, typeof(ArgumentException))]
    public void ReplaceWithStringComparerExceptionCases(string? value, string? oldValue, string? newValue, StringComparison stringComparison, Type exceptionType)
        => Should.Throw(() => value!.Replace(oldValue!, newValue, stringComparison), exceptionType);
#endif

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("on")]
    [InlineData("yes")]
    [InlineData("!false")]
    [InlineData("!off")]
    [InlineData("!no")]
    public void IsMSBuildTrueAndFalseString_ValidTrueValues(string value)
    {
        value.IsMSBuildTrueString().ShouldBeTrue();
        value.IsMSBuildFalseString().ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("false")]
    [InlineData("FALSE")]
    [InlineData("off")]
    [InlineData("no")]
    [InlineData("!true")]
    [InlineData("!on")]
    [InlineData("!yes")]
    public void IsMSBuildTrueAndFalseString_FalseAndNullOrWhitespaceValues(string? value)
    {
        value.IsMSBuildTrueString().ShouldBeFalse();
        value.IsMSBuildFalseString().ShouldBeTrue();
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("1")]
    [InlineData("0")]
    public void IsMSBuildTrueAndFalseString_InvalidValues_ThrowArgumentException(string value)
    {
        _ = Should.Throw<ArgumentException>(() => value.IsMSBuildTrueString());
        _ = Should.Throw<ArgumentException>(() => value.IsMSBuildFalseString());
    }
}
