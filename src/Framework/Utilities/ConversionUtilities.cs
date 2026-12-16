// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Build.Framework;
using Microsoft.Build.Framework.Utilities;

namespace Microsoft.Build.Shared;

/// <summary>
///  Provides static helpers for converting MSBuild string values to booleans and numbers.
/// </summary>
internal static class ConversionUtilities
{
    private const NumberStyles DoubleParseStyles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;

    /// <summary>
    ///  Converts <paramref name="value"/> to a <see langword="bool"/> using MSBuild
    ///  boolean conventions (<c>true</c>/<c>false</c>, <c>on</c>/<c>off</c>, <c>yes</c>/<c>no</c>,
    ///  and <c>!</c>-negated forms).
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <returns>
    ///  The converted <see langword="bool"/> value.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///  <paramref name="value"/> is not a valid MSBuild boolean representation.
    /// </exception>
    internal static bool ConvertToBoolean(string? value)
    {
        return TryConvertToBoolean(value, out bool result)
            ? result
            : ThrowArgumentException(value);

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool ThrowArgumentException(string? value)
            => throw new ArgumentException(SR.FormatCannotConvertStringToBool(value));
    }

    /// <summary>
    ///  Converts <paramref name="value"/> to a <see langword="bool"/> using MSBuild
    ///  boolean conventions, optionally treating <see langword="null"/> or whitespace as
    ///  <see langword="false"/>.
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <param name="nullOrWhitespaceIsFalse">
    ///  <see langword="true"/> to return <see langword="false"/> when <paramref name="value"/>
    ///  is <see langword="null"/>, empty, or whitespace; otherwise, <see langword="false"/>.
    /// </param>
    /// <returns>
    ///  The converted <see langword="bool"/> value, or <see langword="false"/> when
    ///  <paramref name="nullOrWhitespaceIsFalse"/> is <see langword="true"/> and
    ///  <paramref name="value"/> is <see langword="null"/> or whitespace.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///  <paramref name="value"/> is not a valid MSBuild boolean representation and was not
    ///  handled by <paramref name="nullOrWhitespaceIsFalse"/>.
    /// </exception>
    internal static bool ConvertToBoolean(string? value, bool nullOrWhitespaceIsFalse)
        => (!nullOrWhitespaceIsFalse || !string.IsNullOrWhiteSpace(value))
        && ConvertToBoolean(value);

    /// <summary>
    ///  Attempts to convert <paramref name="value"/> to a <see langword="bool"/> using
    ///  MSBuild boolean conventions.
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <param name="result">
    ///  When this method returns, contains the converted boolean value if conversion succeeded;
    ///  otherwise, <see langword="false"/>.
    /// </param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="value"/> was converted successfully;
    ///  otherwise, <see langword="false"/>.
    /// </returns>
    internal static bool TryConvertToBoolean([NotNullWhen(true)] string? value, out bool result)
    {
        if (value.IsNullOrEmpty())
        {
            result = false;
            return false;
        }

        switch (value.Length)
        {
            case 2:
                if (string.Equals(value, "on", StringComparison.OrdinalIgnoreCase))
                {
                    result = true;
                    return true;
                }

                if (string.Equals(value, "no", StringComparison.OrdinalIgnoreCase))
                {
                    result = false;
                    return true;
                }

                break;

            case 3:
                if (string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "!no", StringComparison.OrdinalIgnoreCase))
                {
                    result = true;
                    return true;
                }

                if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "!on", StringComparison.OrdinalIgnoreCase))
                {
                    result = false;
                    return true;
                }

                break;

            case 4:
                if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "!off", StringComparison.OrdinalIgnoreCase))
                {
                    result = true;
                    return true;
                }

                if (string.Equals(value, "!yes", StringComparison.OrdinalIgnoreCase))
                {
                    result = false;
                    return true;
                }

                break;

            case 5:
                if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "!true", StringComparison.OrdinalIgnoreCase))
                {
                    result = false;
                    return true;
                }

                break;

            case 6:
                if (string.Equals(value, "!false", StringComparison.OrdinalIgnoreCase))
                {
                    result = true;
                    return true;
                }

                break;
        }

        result = false;
        return false;
    }

    /// <summary>
    ///  Determines whether <paramref name="value"/> represents a valid MSBuild boolean
    ///  <see langword="true"/> value (<c>true</c>, <c>on</c>, <c>yes</c>, <c>!false</c>, <c>!off</c>, or <c>!no</c>).
    /// </summary>
    /// <param name="value">The string to check.</param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="value"/> is a recognized case-insensitive
    ///  MSBuild boolean <see langword="true"/> value; otherwise, <see langword="false"/>.
    /// </returns>
    internal static bool IsTrue([NotNullWhen(true)] string? value)
        => !value.IsNullOrEmpty() && value.Length switch
        {
            2 => string.Equals(value, "on", StringComparison.OrdinalIgnoreCase),

            3 => string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
              || string.Equals(value, "!no", StringComparison.OrdinalIgnoreCase),

            4 => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
              || string.Equals(value, "!off", StringComparison.OrdinalIgnoreCase),

            6 => string.Equals(value, "!false", StringComparison.OrdinalIgnoreCase),

            _ => false,
        };

    /// <summary>
    ///  Determines whether <paramref name="value"/> represents a valid MSBuild boolean
    ///  <see langword="false"/> value (<c>false</c>, <c>off</c>, <c>no</c>, <c>!true</c>, <c>!on</c>, or <c>!yes</c>).
    /// </summary>
    /// <param name="value">The string to check.</param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="value"/> is a recognized case-insensitive
    ///  MSBuild boolean <see langword="false"/> value; otherwise, <see langword="false"/>.
    /// </returns>
    internal static bool IsFalse([NotNullWhen(true)] string? value)
        => !value.IsNullOrEmpty() && value.Length switch
        {
            2 => string.Equals(value, "no", StringComparison.OrdinalIgnoreCase),

            3 => string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)
              || string.Equals(value, "!on", StringComparison.OrdinalIgnoreCase),

            4 => string.Equals(value, "!yes", StringComparison.OrdinalIgnoreCase),

            5 => string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
              || string.Equals(value, "!true", StringComparison.OrdinalIgnoreCase),

            _ => false,
        };

    /// <summary>
    ///  Converts a decimal (such as <c>123.456</c>) or hexadecimal (such as <c>0xABC</c>)
    ///  string to a <see langword="double"/>.
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <returns>
    ///  The converted <see langword="double"/> value.
    /// </returns>
    /// <exception cref="InternalErrorException">
    ///  <paramref name="value"/> is not a valid finite decimal or hexadecimal number.
    /// </exception>
    internal static double ConvertToDouble(string? value)
        => TryConvertToDouble(value, out double result)
            ? result
            : Assumed.Unreachable<double>("Cannot numeric evaluate");

    /// <summary>
    ///  Attempts to convert a decimal (such as <c>123.456</c>) or hexadecimal (such as
    ///  <c>0xABC</c>) string to a <see langword="double"/>.
    /// </summary>
    /// <param name="value">The string to convert.</param>
    /// <param name="result">
    ///  When this method returns, contains the converted <see langword="double"/> value if
    ///  conversion succeeded; otherwise, <c>0</c>.
    /// </param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="value"/> was converted successfully;
    ///  otherwise, <see langword="false"/>.
    /// </returns>
    internal static bool TryConvertToDouble([NotNullWhen(true)] string? value, out double result)
    {
        if (value.IsNullOrEmpty())
        {
            result = 0;
            return false;
        }

        // A "0x"/"0X" prefix can never be a valid decimal number, so handle it exclusively as
        // hex (requiring at least one hex digit after the prefix) and never fall through to decimal.
        if (value.Length >= 2 && value[0] == '0' && value[1] is 'x' or 'X')
        {
            if (value.Length >= 3 && TryParseHexNumber(value, out int hexValue))
            {
                result = hexValue;
                return true;
            }

            result = 0;
            return false;
        }

        return TryParseDecimalNumber(value, out result);
    }

    /// <summary>
    ///  Attempts to parse a hexadecimal integer prefixed with <c>0x</c> or <c>0X</c>.
    /// </summary>
    /// <param name="value">A string of length at least 3 starting with <c>0x</c> or <c>0X</c>.</param>
    /// <param name="result">
    ///  When this method returns, contains the parsed 32-bit integer value if parsing succeeded;
    ///  otherwise, <c>0</c>.
    /// </param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="value"/> is a valid hexadecimal integer;
    ///  otherwise, <see langword="false"/>.
    /// </returns>
    private static bool TryParseHexNumber(string value, out int result)
    {
        // Parse directly after the "0x"/"0X" prefix to avoid allocating a substring on .NET Framework,
        // matching int.TryParse(..., NumberStyles.AllowHexSpecifier) semantics (no whitespace or signs).
        uint parsed = 0;
        for (int i = 2; i < value.Length; i++)
        {
            int digit = HexConverter.FromChar(value[i]);

            // If the top nibble is already non-zero, shifting left by 4 would overflow 32 bits.
            // Arbitrary leading zeros remain valid because parsed stays 0 until a non-zero digit appears.
            if (digit == 0xFF || (parsed & 0xF000_0000u) != 0)
            {
                result = 0;
                return false;
            }

            parsed = (parsed << 4) | (uint)digit;
        }

        // AllowHexSpecifier treats 0x80000000..0xFFFFFFFF as signed 32-bit two's-complement values.
        result = unchecked((int)parsed);
        return true;
    }

    /// <summary>
    ///  Attempts to parse a finite decimal number (such as <c>-123.456</c>).
    /// </summary>
    /// <param name="value">A non-null, non-empty string to parse.</param>
    /// <param name="result">
    ///  When this method returns, contains the parsed <see langword="double"/> value if parsing
    ///  succeeded; otherwise, <c>0</c>.
    /// </param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="value"/> is a valid finite decimal number;
    ///  otherwise, <see langword="false"/>.
    /// </returns>
    private static bool TryParseDecimalNumber(string value, out double result)
    {
        int index = 0;
        bool negative = false;
        char first = value[0];
        if (first is '+' or '-')
        {
            negative = first == '-';
            index = 1;
            if (index == value.Length)
            {
                result = 0;
                return false;
            }

            first = value[1];
        }

        // Fast check for leading decimal points (e.g. ".5", "-.5"): delegate to double.TryParse
        // only when followed by an ASCII digit, rejecting values like ".", ".cs", and ".NETCoreApp".
        if (first == '.')
        {
            if (index + 1 < value.Length && char.IsAsciiDigit(value[index + 1]))
            {
                return TryParseDouble(value, out result);
            }

            result = 0;
            return false;
        }

        // Fast path for signed/unsigned integers up to 9 ASCII digits (<= 999,999,999).
        // double.TryParse only accepts ASCII digits '0'..'9', and 9 digits fit in a signed 32-bit int
        // (native arithmetic on both x86 and x64) without overflow checks and convert losslessly to double.
        if (char.IsAsciiDigit(first))
        {
            // Longer digit-prefixed strings (including 10+-digit numbers and multi-part versions)
            // go straight to double.TryParse so rounding and overflow-to-infinity checks stay exact.
            if (value.Length - index > 9)
            {
                return TryParseDouble(value, out result);
            }

            int parsed = first - '0';
            for (int i = index + 1; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsAsciiDigit(c))
                {
                    parsed = (parsed * 10) + (c - '0');
                }
                else if (c == '.')
                {
                    return TryParseDouble(value, out result);
                }
                else
                {
                    // Any other character (e.g. whitespace, 'e', letters) cannot be a valid number
                    // under AllowDecimalPoint | AllowLeadingSign.
                    result = 0;
                    return false;
                }
            }

            // Cast to double before negating so "-0" preserves IEEE-754 negative zero (-0.0).
            result = negative ? -(double)parsed : parsed;
            return true;
        }

        // Preserve existing double.TryParse handling for "NaN". Everything else (such as "Debug",
        // "true", and "Infinity") is rejected without calling double.TryParse.
        if (first == 'N')
        {
            return TryParseDouble(value, out result);
        }

        result = 0;
        return false;

        static bool TryParseDouble(string value, out double result)
        {
            if (double.TryParse(value, DoubleParseStyles, NumberFormatInfo.InvariantInfo, out result) &&
                !double.IsInfinity(result))
            {
                return true;
            }

            result = 0;
            return false;
        }
    }
}
