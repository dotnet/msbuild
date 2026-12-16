// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
#if !NET
using System.Text;
#endif
using Microsoft.Build.Framework;
using Microsoft.Build.Framework.Utilities;

#nullable disable

namespace Microsoft.Build.Shared
{
    /// <summary>
    /// This class contains only static methods, which are useful throughout many
    /// of the MSBuild classes and don't really belong in any specific class.
    /// </summary>
    internal static class ConversionUtilities
    {
        private const NumberStyles DoubleParseStyles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;

        /// <summary>
        ///  Converts <paramref name="parameterValue"/> to a <see langword="bool"/> using MSBuild
        ///  boolean conventions (<c>true</c>/<c>false</c>, <c>on</c>/<c>off</c>, <c>yes</c>/<c>no</c>,
        ///  and <c>!</c>-negated forms).
        /// </summary>
        /// <param name="parameterValue">The string to convert.</param>
        /// <returns>
        ///  The converted <see langword="bool"/> value.
        /// </returns>
        /// <exception cref="ArgumentException">
        ///  <paramref name="parameterValue"/> is not a valid MSBuild boolean representation.
        /// </exception>
        internal static bool ConvertStringToBool(string parameterValue)
        {
            return TryConvertStringToBool(parameterValue, out bool result)
                ? result
                : ThrowArgumentException(parameterValue);

            [DoesNotReturn]
            [MethodImpl(MethodImplOptions.NoInlining)]
            static bool ThrowArgumentException(string parameterValue)
                => throw new ArgumentException(SR.FormatCannotConvertStringToBool(parameterValue));
        }

        /// <summary>
        ///  Converts <paramref name="parameterValue"/> to a <see langword="bool"/> using MSBuild
        ///  boolean conventions, optionally treating <see langword="null"/> or whitespace as
        ///  <see langword="false"/>.
        /// </summary>
        /// <param name="parameterValue">The string to convert.</param>
        /// <param name="nullOrWhitespaceIsFalse">
        ///  <see langword="true"/> to return <see langword="false"/> when <paramref name="parameterValue"/>
        ///  is <see langword="null"/>, empty, or whitespace; otherwise, <see langword="false"/>.
        /// </param>
        /// <returns>
        ///  The converted <see langword="bool"/> value, or <see langword="false"/> when
        ///  <paramref name="nullOrWhitespaceIsFalse"/> is <see langword="true"/> and
        ///  <paramref name="parameterValue"/> is <see langword="null"/> or whitespace.
        /// </returns>
        /// <exception cref="ArgumentException">
        ///  <paramref name="parameterValue"/> is not a valid MSBuild boolean representation and was not
        ///  handled by <paramref name="nullOrWhitespaceIsFalse"/>.
        /// </exception>
        internal static bool ConvertStringToBool(string parameterValue, bool nullOrWhitespaceIsFalse)
            => (!nullOrWhitespaceIsFalse || !string.IsNullOrWhiteSpace(parameterValue))
            && ConvertStringToBool(parameterValue);

        /// <summary>
        ///  Attempts to convert <paramref name="parameterValue"/> to a <see langword="bool"/> using
        ///  MSBuild boolean conventions.
        /// </summary>
        /// <param name="parameterValue">The string to convert.</param>
        /// <param name="boolValue">
        ///  When this method returns, contains the converted boolean value if conversion succeeded;
        ///  otherwise, <see langword="false"/>.
        /// </param>
        /// <returns>
        ///  <see langword="true"/> if <paramref name="parameterValue"/> was converted successfully;
        ///  otherwise, <see langword="false"/>.
        /// </returns>
        internal static bool TryConvertStringToBool(string parameterValue, out bool boolValue)
        {
            if (parameterValue is null)
            {
                boolValue = false;
                return false;
            }

            switch (parameterValue.Length)
            {
                case 2:
                    if (string.Equals(parameterValue, "on", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = true;
                        return true;
                    }

                    if (string.Equals(parameterValue, "no", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = false;
                        return true;
                    }

                    break;

                case 3:
                    if (string.Equals(parameterValue, "yes", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parameterValue, "!no", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = true;
                        return true;
                    }

                    if (string.Equals(parameterValue, "off", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parameterValue, "!on", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = false;
                        return true;
                    }

                    break;

                case 4:
                    if (string.Equals(parameterValue, "true", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parameterValue, "!off", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = true;
                        return true;
                    }

                    if (string.Equals(parameterValue, "!yes", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = false;
                        return true;
                    }

                    break;

                case 5:
                    if (string.Equals(parameterValue, "false", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parameterValue, "!true", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = false;
                        return true;
                    }

                    break;

                case 6:
                    if (string.Equals(parameterValue, "!false", StringComparison.OrdinalIgnoreCase))
                    {
                        boolValue = true;
                        return true;
                    }

                    break;
            }

            boolValue = false;
            return false;
        }

        /// <summary>
        ///  Determines whether <paramref name="parameterValue"/> represents a valid MSBuild boolean
        ///  <see langword="true"/> value (<c>true</c>, <c>on</c>, <c>yes</c>, <c>!false</c>, <c>!off</c>, or <c>!no</c>).
        /// </summary>
        /// <param name="parameterValue">The string to check.</param>
        /// <returns>
        ///  <see langword="true"/> if <paramref name="parameterValue"/> is a recognized case-insensitive
        ///  MSBuild boolean <see langword="true"/> value; otherwise, <see langword="false"/>.
        /// </returns>
        internal static bool ValidBooleanTrue(string parameterValue)
            => parameterValue is not null && parameterValue.Length switch
            {
                2 => string.Equals(parameterValue, "on", StringComparison.OrdinalIgnoreCase),

                3 => string.Equals(parameterValue, "yes", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(parameterValue, "!no", StringComparison.OrdinalIgnoreCase),

                4 => string.Equals(parameterValue, "true", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(parameterValue, "!off", StringComparison.OrdinalIgnoreCase),

                6 => string.Equals(parameterValue, "!false", StringComparison.OrdinalIgnoreCase),

                _ => false,
            };

        /// <summary>
        ///  Determines whether <paramref name="parameterValue"/> represents a valid MSBuild boolean
        ///  <see langword="false"/> value (<c>false</c>, <c>off</c>, <c>no</c>, <c>!true</c>, <c>!on</c>, or <c>!yes</c>).
        /// </summary>
        /// <param name="parameterValue">The string to check.</param>
        /// <returns>
        ///  <see langword="true"/> if <paramref name="parameterValue"/> is a recognized case-insensitive
        ///  MSBuild boolean <see langword="false"/> value; otherwise, <see langword="false"/>.
        /// </returns>
        internal static bool ValidBooleanFalse(string parameterValue)
            => parameterValue is not null && parameterValue.Length switch
            {
                2 => string.Equals(parameterValue, "no", StringComparison.OrdinalIgnoreCase),

                3 => string.Equals(parameterValue, "off", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(parameterValue, "!on", StringComparison.OrdinalIgnoreCase),

                4 => string.Equals(parameterValue, "!yes", StringComparison.OrdinalIgnoreCase),

                5 => string.Equals(parameterValue, "false", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(parameterValue, "!true", StringComparison.OrdinalIgnoreCase),

                _ => false,
            };

        /// <summary>
        /// Returns a hex representation of a byte array.
        /// </summary>
        /// <param name="bytes">The bytes to convert</param>
        /// <returns>A string byte types formated as X2.</returns>
        internal static string ConvertByteArrayToHex(byte[] bytes)
        {
#if NET
            return Convert.ToHexString(bytes);
#else
            var sb = new StringBuilder();
            foreach (var b in bytes)
            {
                sb.AppendFormat("{0:X2}", b);
            }

            return sb.ToString();
#endif
        }

        /// <summary>
        ///  Converts a decimal (such as <c>123.456</c>) or hexadecimal (such as <c>0xABC</c>)
        ///  string to a <see langword="double"/>.
        /// </summary>
        /// <param name="number">The string to convert.</param>
        /// <returns>
        ///  The converted <see langword="double"/> value.
        /// </returns>
        /// <exception cref="InternalErrorException">
        ///  <paramref name="number"/> is not a valid finite decimal or hexadecimal number.
        /// </exception>
        internal static double ConvertDecimalOrHexToDouble(string number)
            => TryConvertDecimalOrHexToDouble(number, out double result)
                ? result
                : Assumed.Unreachable<double>("Cannot numeric evaluate");

        /// <summary>
        ///  Attempts to convert a decimal (such as <c>123.456</c>) or hexadecimal (such as
        ///  <c>0xABC</c>) string to a <see langword="double"/>.
        /// </summary>
        /// <param name="number">The string to convert.</param>
        /// <param name="doubleValue">
        ///  When this method returns, contains the converted <see langword="double"/> value if
        ///  conversion succeeded; otherwise, <c>0</c>.
        /// </param>
        /// <returns>
        ///  <see langword="true"/> if <paramref name="number"/> was converted successfully;
        ///  otherwise, <see langword="false"/>.
        /// </returns>
        internal static bool TryConvertDecimalOrHexToDouble(string number, out double doubleValue)
        {
            if (string.IsNullOrEmpty(number))
            {
                doubleValue = 0;
                return false;
            }

            // A "0x"/"0X" prefix can never be a valid decimal number, so handle it exclusively as
            // hex (requiring at least one hex digit after the prefix) and never fall through to decimal.
            if (number.Length >= 2 && number[0] == '0' && number[1] is 'x' or 'X')
            {
                if (number.Length >= 3 && ValidHexNumber(number, out int hexValue))
                {
                    doubleValue = hexValue;
                    return true;
                }

                doubleValue = 0;
                return false;
            }

            return ValidDecimalNumber(number, out doubleValue);
        }

        /// <summary>
        ///  Determines whether <paramref name="number"/> is a valid hexadecimal integer prefixed with
        ///  <c>0x</c> or <c>0X</c> and parses its value.
        /// </summary>
        /// <param name="number">A string of length at least 3 starting with <c>0x</c> or <c>0X</c>.</param>
        /// <param name="value">
        ///  When this method returns, contains the parsed 32-bit integer value if parsing succeeded;
        ///  otherwise, <c>0</c>.
        /// </param>
        /// <returns>
        ///  <see langword="true"/> if <paramref name="number"/> is a valid hexadecimal integer;
        ///  otherwise, <see langword="false"/>.
        /// </returns>
        private static bool ValidHexNumber(string number, out int value)
        {
            // Parse directly after the "0x"/"0X" prefix to avoid allocating a substring on .NET Framework,
            // matching int.TryParse(..., NumberStyles.AllowHexSpecifier) semantics (no whitespace or signs).
            uint result = 0;
            for (int i = 2; i < number.Length; i++)
            {
                int digit = HexConverter.FromChar(number[i]);

                // If the top nibble is already non-zero, shifting left by 4 would overflow 32 bits.
                // Arbitrary leading zeros remain valid because result stays 0 until a non-zero digit appears.
                if (digit == 0xFF || (result & 0xF000_0000u) != 0)
                {
                    value = 0;
                    return false;
                }

                result = (result << 4) | (uint)digit;
            }

            // AllowHexSpecifier treats 0x80000000..0xFFFFFFFF as signed 32-bit two's-complement values.
            value = unchecked((int)result);
            return true;
        }

        /// <summary>
        ///  Determines whether <paramref name="number"/> is a valid finite decimal number (such as
        ///  <c>-123.456</c>) and parses its value.
        /// </summary>
        /// <param name="number">A non-null, non-empty string to parse.</param>
        /// <param name="value">
        ///  When this method returns, contains the parsed <see langword="double"/> value if parsing
        ///  succeeded; otherwise, <c>0</c>.
        /// </param>
        /// <returns>
        ///  <see langword="true"/> if <paramref name="number"/> is a valid finite decimal number;
        ///  otherwise, <see langword="false"/>.
        /// </returns>
        private static bool ValidDecimalNumber(string number, out double value)
        {
            int index = 0;
            bool negative = false;
            char first = number[0];
            if (first is '+' or '-')
            {
                negative = first == '-';
                index = 1;
                if (index == number.Length)
                {
                    value = 0;
                    return false;
                }

                first = number[1];
            }

            // Fast check for leading decimal points (e.g. ".5", "-.5"): delegate to double.TryParse
            // only when followed by an ASCII digit, rejecting values like ".", ".cs", and ".NETCoreApp".
            if (first == '.')
            {
                if (index + 1 < number.Length && char.IsAsciiDigit(number[index + 1]))
                {
                    return TryParseDouble(number, out value);
                }

                value = 0;
                return false;
            }

            // Fast path for signed/unsigned integers up to 9 ASCII digits (<= 999,999,999).
            // double.TryParse only accepts ASCII digits '0'..'9', and 9 digits fit in a signed 32-bit int
            // (native arithmetic on both x86 and x64) without overflow checks and convert losslessly to double.
            if (char.IsAsciiDigit(first))
            {
                // Longer digit-prefixed strings (including 10+-digit numbers and multi-part versions)
                // go straight to double.TryParse so rounding and overflow-to-infinity checks stay exact.
                if (number.Length - index > 9)
                {
                    return TryParseDouble(number, out value);
                }

                int result = first - '0';
                for (int i = index + 1; i < number.Length; i++)
                {
                    char c = number[i];
                    if (char.IsAsciiDigit(c))
                    {
                        result = (result * 10) + (c - '0');
                    }
                    else if (c == '.')
                    {
                        return TryParseDouble(number, out value);
                    }
                    else
                    {
                        // Any other character (e.g. whitespace, 'e', letters) cannot be a valid number
                        // under AllowDecimalPoint | AllowLeadingSign.
                        value = 0;
                        return false;
                    }
                }

                // Cast to double before negating so "-0" preserves IEEE-754 negative zero (-0.0).
                value = negative ? -(double)result : result;
                return true;
            }

            // Preserve existing double.TryParse handling for "NaN". Everything else (such as "Debug",
            // "true", and "Infinity") is rejected without calling double.TryParse.
            if (first == 'N')
            {
                return TryParseDouble(number, out value);
            }

            value = 0;
            return false;

            static bool TryParseDouble(string number, out double value)
            {
                if (double.TryParse(number, DoubleParseStyles, NumberFormatInfo.InvariantInfo, out value) &&
                    !double.IsInfinity(value))
                {
                    return true;
                }

                value = 0;
                return false;
            }
        }
    }
}
