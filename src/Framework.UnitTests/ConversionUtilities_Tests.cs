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
    [InlineData("+0", 0d)]
    [InlineData("-42", -42d)]
    [InlineData("00042", 42d)]
    [InlineData("123.456", 123.456d)]
    [InlineData("-42.5", -42.5d)]
    [InlineData("+10", 10d)]
    [InlineData("999999999", 999999999d)]
    [InlineData("-999999999", -999999999d)]
    [InlineData("1000000000", 1000000000d)]
    [InlineData("-1000000000", -1000000000d)]
    [InlineData("000000000042", 42d)]
    [InlineData(".5", 0.5d)]
    [InlineData("+.5", 0.5d)]
    [InlineData("-.5", -0.5d)]
    [InlineData("123.", 123d)]
    [InlineData("0x0", 0d)]
    [InlineData("0xABC", (double)0xABC)]
    [InlineData("0X1a2B", (double)0x1A2B)]
    [InlineData("0x01234567", (double)0x01234567)]
    [InlineData("0x89ABCDEF", (double)unchecked((int)0x89ABCDEF))]
    [InlineData("0x89abcdef", (double)unchecked((int)0x89ABCDEF))]
    [InlineData("0x7FFFFFFF", (double)int.MaxValue)]
    [InlineData("0x80000000", (double)int.MinValue)]
    [InlineData("0xFFFFFFFF", -1d)]
    [InlineData("0x000000000004", 4d)]
    [InlineData("0x00000000FFFFFFFF", -1d)]
    [InlineData("0x000000000000", 0d)]
    public void TryConvertAndConvertDecimalOrHexToDouble_ReturnsExpectedValue_ForValidNumbers(string input, double expected)
    {
        ConversionUtilities.TryConvertDecimalOrHexToDouble(input, out double result).ShouldBeTrue();
        result.ShouldBe(expected);
        ConversionUtilities.ConvertDecimalOrHexToDouble(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("+")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("+.")]
    [InlineData("-.")]
    [InlineData(".cs")]
    [InlineData(".NETCoreApp")]
    [InlineData("..5")]
    [InlineData("abc")]
    [InlineData("64bit")]
    [InlineData("1.2.3")]
    [InlineData("10.0.22621.0")]
    [InlineData("123 ")]
    [InlineData("1,000")]
    [InlineData("123-456")]
    [InlineData("\u0661\u0662")]
    [InlineData("\uFF11\uFF12")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("+Infinity")]
    [InlineData("NotANumber")]
    [InlineData("0x")]
    [InlineData("0X")]
    [InlineData("0xGG")]
    [InlineData("0x100000000")]
    [InlineData("0x1FFFFFFFF")]
    [InlineData("0x0000000100000000")]
    [InlineData("0x 1")]
    [InlineData("0x1 ")]
    [InlineData("0x+1")]
    [InlineData("0x-1")]
    [InlineData("0x/")]
    [InlineData("0x:")]
    [InlineData("0x@")]
    [InlineData("0xG")]
    [InlineData("0x`")]
    [InlineData("0xg")]
    [InlineData("0x\u0100")]
    [InlineData("1e5")]
    [InlineData(" 123 ")]
    [InlineData("-0x10")]
    [InlineData("+0x10")]
    public void TryConvertDecimalOrHexToDouble_ReturnsFalse_ForInvalidNumbers(string? input)
    {
        ConversionUtilities.TryConvertDecimalOrHexToDouble(input, out double result).ShouldBeFalse();
        result.ShouldBe(0d);

        _ = Should.Throw<InternalErrorException>(() => ConversionUtilities.ConvertDecimalOrHexToDouble(input));
    }

    [Fact]
    public void TryConvertDecimalOrHexToDouble_NegativeZero_PreservesSignBit()
    {
        ConversionUtilities.TryConvertDecimalOrHexToDouble("-0", out double result).ShouldBeTrue();
        BitConverter.DoubleToInt64Bits(result).ShouldBe(BitConverter.DoubleToInt64Bits(-0.0d));
        BitConverter.DoubleToInt64Bits(ConversionUtilities.ConvertDecimalOrHexToDouble("-0")).ShouldBe(BitConverter.DoubleToInt64Bits(-0.0d));
    }

    [Fact]
    public void TryConvertDecimalOrHexToDouble_NaN_ReturnsNaN()
    {
        ConversionUtilities.TryConvertDecimalOrHexToDouble("NaN", out double result).ShouldBeTrue();
        double.IsNaN(result).ShouldBeTrue();
        double.IsNaN(ConversionUtilities.ConvertDecimalOrHexToDouble("NaN")).ShouldBeTrue();
    }

    [Fact]
    public void TryConvertDecimalOrHexToDouble_OverflowToInfinity_ReturnsFalseAndZero()
    {
        string overflow = "1" + new string('0', 400);

        ConversionUtilities.TryConvertDecimalOrHexToDouble(overflow, out double result).ShouldBeFalse();
        result.ShouldBe(0d);

        _ = Should.Throw<InternalErrorException>(() => ConversionUtilities.ConvertDecimalOrHexToDouble(overflow));
    }
}
