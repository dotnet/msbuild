// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
#if !NET
using System.Text;
#endif

#nullable disable

namespace Microsoft.Build.Shared
{
    /// <summary>
    /// This class contains only static methods, which are useful throughout many
    /// of the MSBuild classes and don't really belong in any specific class.
    /// </summary>
    internal static class ConversionUtilities
    {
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
        /// Converts a string like "123.456" into a double. Leading sign is allowed.
        /// </summary>
        internal static double ConvertDecimalToDouble(string number)
        {
            return Double.Parse(number, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture.NumberFormat);
        }

        /// <summary>
        /// Converts a hex string like "0xABC" into a double.
        /// </summary>
        internal static double ConvertHexToDouble(string number)
        {
            return (double)Int32.Parse(
#if NET
                number.AsSpan(2),
#else
                number.Substring(2),
#endif
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture.NumberFormat);
        }

        /// <summary>
        /// Converts a string like "123.456" or "0xABC" into a double.
        /// Tries decimal conversion first.
        /// </summary>
        internal static double ConvertDecimalOrHexToDouble(string number)
        {
            if (TryConvertDecimalOrHexToDouble(number, out double result))
            {
                return result;
            }

            return Assumed.Unreachable<double>("Cannot numeric evaluate");
        }

        internal static bool TryConvertDecimalOrHexToDouble(string number, out double doubleValue)
        {
            if (ConversionUtilities.ValidDecimalNumber(number, out doubleValue))
            {
                return true;
            }
            else if (ConversionUtilities.ValidHexNumber(number, out int hexValue))
            {
                doubleValue = (double)hexValue;
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// Returns true if the string is a valid hex number, like "0xABC"
        /// </summary>
        private static bool ValidHexNumber(string number, out int value)
        {
            bool canConvert = false;
            value = 0;
            if (number.Length >= 3 && number[0] is '0' && number[1] is 'x' or 'X')
            {
                canConvert = Int32.TryParse(
#if NET
                    number.AsSpan(2),
#else
                    number.Substring(2),
#endif
                    NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture.NumberFormat, out value);
            }
            return canConvert;
        }

        /// <summary>
        /// Returns true if the string is a valid decimal number, like "-123.456"
        /// </summary>
        private static bool ValidDecimalNumber(string number, out double value)
        {
            return Double.TryParse(number, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture.NumberFormat, out value) && !double.IsInfinity(value);
        }

        /// <summary>
        /// Returns true if the string is a valid decimal or hex number
        /// </summary>
        internal static bool ValidDecimalOrHexNumber(string number)
        {
            return ValidDecimalNumber(number, out _) || ValidHexNumber(number, out _);
        }
    }
}
