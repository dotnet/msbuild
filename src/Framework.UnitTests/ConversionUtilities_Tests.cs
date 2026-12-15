// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class ConversionUtilities_Tests
{
    public static TheoryData<string> ValidTrueValues =>
    [
        "true",
        "TRUE",
        "True",
        "on",
        "ON",
        "On",
        "yes",
        "YES",
        "Yes",
        "!false",
        "!FALSE",
        "!False",
        "!off",
        "!OFF",
        "!Off",
        "!no",
        "!NO",
        "!No",
    ];

    public static TheoryData<string> ValidFalseValues =>
    [
        "false",
        "FALSE",
        "False",
        "off",
        "OFF",
        "Off",
        "no",
        "NO",
        "No",
        "!true",
        "!TRUE",
        "!True",
        "!on",
        "!ON",
        "!On",
        "!yes",
        "!YES",
        "!Yes",
    ];

    public static TheoryData<string?> InvalidBooleanValues =>
    [
        (string?)null,
        "",
        " ",
        "\t",
        "0",
        "1",
        "a",
        "ok",
        "!!",
        "foo",
        "x64",
        "!ok",
        "nope",
        "!not",
        " true",
        "true ",
        "Debug",
        "!fals",
        "AnyCPU",
        " false",
        "false ",
        "!true!",
        "!false!",
        "truefalse",
    ];

    [Theory]
    [MemberData(nameof(ValidTrueValues))]
    public void ValidBooleanTrue_ReturnsTrue_ForValidTrueValues(string value)
        => ConversionUtilities.ValidBooleanTrue(value).ShouldBeTrue();

    [Theory]
    [MemberData(nameof(ValidFalseValues))]
    [MemberData(nameof(InvalidBooleanValues))]
    public void ValidBooleanTrue_ReturnsFalse_ForFalseAndInvalidValues(string? value)
        => ConversionUtilities.ValidBooleanTrue(value).ShouldBeFalse();

    [Theory]
    [MemberData(nameof(ValidFalseValues))]
    public void ValidBooleanFalse_ReturnsTrue_ForValidFalseValues(string value)
        => ConversionUtilities.ValidBooleanFalse(value).ShouldBeTrue();

    [Theory]
    [MemberData(nameof(ValidTrueValues))]
    [MemberData(nameof(InvalidBooleanValues))]
    public void ValidBooleanFalse_ReturnsFalse_ForTrueAndInvalidValues(string? value)
        => ConversionUtilities.ValidBooleanFalse(value).ShouldBeFalse();

    [Theory]
    [MemberData(nameof(ValidTrueValues))]
    public void TryConvertStringToBool_ReturnsTrueAndTrueValue_ForValidTrueValues(string value)
    {
        ConversionUtilities.TryConvertStringToBool(value, out bool result).ShouldBeTrue();
        result.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(ValidFalseValues))]
    public void TryConvertStringToBool_ReturnsTrueAndFalseValue_ForValidFalseValues(string value)
    {
        ConversionUtilities.TryConvertStringToBool(value, out bool result).ShouldBeTrue();
        result.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(InvalidBooleanValues))]
    public void TryConvertStringToBool_ReturnsFalseAndFalseValue_ForInvalidValues(string? value)
    {
        ConversionUtilities.TryConvertStringToBool(value, out bool result).ShouldBeFalse();
        result.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(ValidTrueValues))]
    public void ConvertStringToBool_ReturnsTrue_ForValidTrueValues(string value)
        => ConversionUtilities.ConvertStringToBool(value).ShouldBeTrue();

    [Theory]
    [MemberData(nameof(ValidFalseValues))]
    public void ConvertStringToBool_ReturnsFalse_ForValidFalseValues(string value)
        => ConversionUtilities.ConvertStringToBool(value).ShouldBeFalse();

    [Theory]
    [MemberData(nameof(InvalidBooleanValues))]
    public void ConvertStringToBool_ThrowsArgumentException_ForInvalidValues(string? value)
        => Should.Throw<ArgumentException>(() => ConversionUtilities.ConvertStringToBool(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\r\n")]
    public void ConvertStringToBool_NullOrWhitespaceIsFalse_ReturnsFalse(string? value)
        => ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: true).ShouldBeFalse();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\r\n")]
    public void ConvertStringToBool_NullOrWhitespaceIsNotFalse_ThrowsArgumentException(string? value)
        => Should.Throw<ArgumentException>(() => ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: false));

    [Theory]
    [MemberData(nameof(ValidTrueValues))]
    public void ConvertStringToBool_WithNullOrWhitespaceFlag_ReturnsTrue_ForValidTrueValues(string value)
    {
        ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: true).ShouldBeTrue();
        ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: false).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(ValidFalseValues))]
    public void ConvertStringToBool_WithNullOrWhitespaceFlag_ReturnsFalse_ForValidFalseValues(string value)
    {
        ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: true).ShouldBeFalse();
        ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: false).ShouldBeFalse();
    }

    [Theory]
    [InlineData("foo")]
    [InlineData(" true ")]
    [InlineData("1")]
    public void ConvertStringToBool_NullOrWhitespaceIsFalse_StillThrowsForNonWhitespaceInvalidValues(string value)
        => Should.Throw<ArgumentException>(() => ConversionUtilities.ConvertStringToBool(value, nullOrWhitespaceIsFalse: true));

    [Fact]
    public void ConvertByteArrayToHex_EmptyArray_ReturnsEmptyString()
        => ConversionUtilities.ConvertByteArrayToHex([]).ShouldBe(string.Empty);

    [Fact]
    public void ConvertByteArrayToHex_ReturnsUppercaseHex()
        => ConversionUtilities.ConvertByteArrayToHex([0x00, 0x0F, 0x10, 0xAB, 0xFF]).ShouldBe("000F10ABFF");

    [Theory]
    [InlineData("0", 0d)]
    [InlineData("123", 123d)]
    [InlineData("-123.456", -123.456d)]
    [InlineData("+42.5", 42.5d)]
    [InlineData(".5", 0.5d)]
    public void ConvertDecimalToDouble_ReturnsExpectedValue(string input, double expected)
        => ConversionUtilities.ConvertDecimalToDouble(input).ShouldBe(expected);

    [Theory]
    [InlineData("0x0", 0d)]
    [InlineData("0xABC", (double)0xABC)]
    [InlineData("0Xabc", (double)0xABC)]
    [InlineData("0x7FFFFFFF", (double)int.MaxValue)]
    public void ConvertHexToDouble_ReturnsExpectedValue(string input, double expected)
        => ConversionUtilities.ConvertHexToDouble(input).ShouldBe(expected);

    [Theory]
    [InlineData("0", 0d)]
    [InlineData("123.456", 123.456d)]
    [InlineData("-42.5", -42.5d)]
    [InlineData("+10", 10d)]
    [InlineData("0x0", 0d)]
    [InlineData("0xABC", (double)0xABC)]
    [InlineData("0X1a2B", (double)0x1A2B)]
    public void TryConvertAndConvertDecimalOrHexToDouble_ReturnsExpectedValue_ForValidNumbers(string input, double expected)
    {
        ConversionUtilities.ValidDecimalOrHexNumber(input).ShouldBeTrue();
        ConversionUtilities.TryConvertDecimalOrHexToDouble(input, out double result).ShouldBeTrue();
        result.ShouldBe(expected);
        ConversionUtilities.ConvertDecimalOrHexToDouble(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0x")]
    [InlineData("0xGG")]
    [InlineData("1e5")]
    [InlineData(" 123 ")]
    [InlineData("-0x10")]
    public void TryConvertDecimalOrHexToDouble_ReturnsFalse_ForInvalidNumbers(string input)
    {
        ConversionUtilities.ValidDecimalOrHexNumber(input).ShouldBeFalse();
        ConversionUtilities.TryConvertDecimalOrHexToDouble(input, out double result).ShouldBeFalse();
        result.ShouldBe(0d);

        _ = Should.Throw<InternalErrorException>(() => ConversionUtilities.ConvertDecimalOrHexToDouble(input));
    }
}
