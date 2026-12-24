// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Evaluation;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.Evaluation;

[Trait("Category", "conditions")]
public class ConditionVersion_Tests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.4")]
    [InlineData(" \t+01\v. \n+2\f. -0 . 004\r\n")]
    [InlineData("2147483647.2147483647.2147483647.2147483647")]
    [InlineData("0000000000000000000000001.2")]
    [InlineData("1\0.2\0.3\0.4\0\0")]
    [InlineData("1 \t\0.2 \r\n\0")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1..2")]
    [InlineData("1.2.")]
    [InlineData("1.-1")]
    [InlineData("1.2147483648")]
    [InlineData("1.+ 2")]
    [InlineData("1.\u00a02")]
    [InlineData("1.\u0662")]
    [InlineData("1.2\0 ")]
    [InlineData("1.2\0x")]
    public void TryParseMatchesSystemVersion(string? value)
    {
        bool expectedSuccess = Version.TryParse(value, out Version? expected);
        ConditionVersion.TryParse(value, out ConditionVersion actual).ShouldBe(expectedSuccess);

        if (expected is not null)
        {
            actual.Major.ShouldBe(expected.Major);
            actual.Minor.ShouldBe(expected.Minor);
            actual.Build.ShouldBe(expected.Build);
            actual.Revision.ShouldBe(expected.Revision);
        }
    }

    [Theory]
    [InlineData("1.2", "2.0")]
    [InlineData("1.2.0", "1.3.0")]
    [InlineData("1.2.3", "1.2.4")]
    [InlineData("1.2.3.4", "1.2.3.5")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("1.2.3", "1.2.3.0")]
    [InlineData("1.2.2147483647", "1.2")]
    [InlineData("01.02.03", "1.2.3")]
    public void ComparisonsMatchSystemVersion(string left, string right)
    {
        ConditionVersion.TryParse(left, out ConditionVersion actualLeft).ShouldBeTrue();
        ConditionVersion.TryParse(right, out ConditionVersion actualRight).ShouldBeTrue();
        int expected = Math.Sign(Version.Parse(left).CompareTo(Version.Parse(right)));

        Math.Sign(actualLeft.CompareTo(actualRight)).ShouldBe(expected);
        Math.Sign(actualRight.CompareTo(actualLeft)).ShouldBe(-expected);
        (actualLeft == actualRight).ShouldBe(expected == 0);
        (actualLeft != actualRight).ShouldBe(expected != 0);
        (actualLeft < actualRight).ShouldBe(expected < 0);
        (actualLeft <= actualRight).ShouldBe(expected <= 0);
        (actualLeft > actualRight).ShouldBe(expected > 0);
        (actualLeft >= actualRight).ShouldBe(expected >= 0);
    }
}
