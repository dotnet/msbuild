// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !NET
using System.Runtime.InteropServices;
using Microsoft.Build;

namespace System;

internal static class ConvertExtensions
{
    private const string UpperHexAlphabet = "0123456789ABCDEF";
    private const string LowerHexAlphabet = "0123456789abcdef";

    extension(Convert)
    {
        /// <summary>
        ///  Converts an array of 8-bit unsigned integers to its equivalent string representation
        ///  that is encoded with uppercase hex characters.
        /// </summary>
        /// <param name="inArray">An array of 8-bit unsigned integers.</param>
        /// <returns>
        ///  The string representation in hex of the elements in <paramref name="inArray"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="inArray"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="inArray"/> is too large to be encoded.</exception>
        public static string ToHexString(byte[] inArray)
        {
            ArgumentNullException.ThrowIfNull(inArray);
            return ToHexStringCore(inArray, 0, inArray.Length, UpperHexAlphabet);
        }

        /// <summary>
        ///  Converts a subset of an array of 8-bit unsigned integers to its equivalent string
        ///  representation that is encoded with uppercase hex characters. Parameters specify the
        ///  subset as an offset in the input array and the number of elements in the array to convert.
        /// </summary>
        /// <param name="inArray">An array of 8-bit unsigned integers.</param>
        /// <param name="offset">An offset in <paramref name="inArray"/>.</param>
        /// <param name="length">The number of elements of <paramref name="inArray"/> to convert.</param>
        /// <returns>
        ///  The string representation in hex of <paramref name="length"/> elements of
        ///  <paramref name="inArray"/>, starting at position <paramref name="offset"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="inArray"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> or <paramref name="length"/> is negative.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///  <paramref name="offset"/> plus <paramref name="length"/> is greater than the length of <paramref name="inArray"/>.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="inArray"/> is too large to be encoded.</exception>
        public static string ToHexString(byte[] inArray, int offset, int length)
        {
            ArgumentNullException.ThrowIfNull(inArray);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, inArray.Length - length);

            return ToHexStringCore(inArray, offset, length, UpperHexAlphabet);
        }

        /// <summary>
        ///  Converts a span of 8-bit unsigned integers to its equivalent string representation
        ///  that is encoded with uppercase hex characters.
        /// </summary>
        /// <param name="bytes">A span of 8-bit unsigned integers.</param>
        /// <returns>
        ///  The string representation in hex of the elements in <paramref name="bytes"/>.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is too large to be encoded.</exception>
        public static string ToHexString(ReadOnlySpan<byte> bytes)
            => ToHexStringCore(bytes, UpperHexAlphabet);

        /// <summary>
        ///  Converts an array of 8-bit unsigned integers to its equivalent string representation
        ///  that is encoded with lowercase hex characters.
        /// </summary>
        /// <param name="inArray">An array of 8-bit unsigned integers.</param>
        /// <returns>
        ///  The string representation in hex of the elements in <paramref name="inArray"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="inArray"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="inArray"/> is too large to be encoded.</exception>
        public static string ToHexStringLower(byte[] inArray)
        {
            ArgumentNullException.ThrowIfNull(inArray);
            return ToHexStringCore(inArray, 0, inArray.Length, LowerHexAlphabet);
        }

        /// <summary>
        ///  Converts a subset of an array of 8-bit unsigned integers to its equivalent string
        ///  representation that is encoded with lowercase hex characters. Parameters specify the
        ///  subset as an offset in the input array and the number of elements in the array to convert.
        /// </summary>
        /// <param name="inArray">An array of 8-bit unsigned integers.</param>
        /// <param name="offset">An offset in <paramref name="inArray"/>.</param>
        /// <param name="length">The number of elements of <paramref name="inArray"/> to convert.</param>
        /// <returns>
        ///  The string representation in hex of <paramref name="length"/> elements of
        ///  <paramref name="inArray"/>, starting at position <paramref name="offset"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="inArray"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> or <paramref name="length"/> is negative.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///  <paramref name="offset"/> plus <paramref name="length"/> is greater than the length of <paramref name="inArray"/>.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="inArray"/> is too large to be encoded.</exception>
        public static string ToHexStringLower(byte[] inArray, int offset, int length)
        {
            ArgumentNullException.ThrowIfNull(inArray);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, inArray.Length - length);

            return ToHexStringCore(inArray, offset, length, LowerHexAlphabet);
        }

        /// <summary>
        ///  Converts a span of 8-bit unsigned integers to its equivalent string representation
        ///  that is encoded with lowercase hex characters.
        /// </summary>
        /// <param name="bytes">A span of 8-bit unsigned integers.</param>
        /// <returns>
        ///  The string representation in hex of the elements in <paramref name="bytes"/>.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is too large to be encoded.</exception>
        public static string ToHexStringLower(ReadOnlySpan<byte> bytes)
            => ToHexStringCore(bytes, LowerHexAlphabet);
    }

    private static unsafe string ToHexStringCore(byte[] inArray, int offset, int length, string hexAlphabet)
    {
        if (length == 0)
        {
            return string.Empty;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, int.MaxValue / 2);

        fixed (byte* source = &inArray[offset])
        {
            return EncodeToHexString(source, length, hexAlphabet);
        }
    }

    private static unsafe string ToHexStringCore(ReadOnlySpan<byte> bytes, string hexAlphabet)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes.Length, int.MaxValue / 2);

        fixed (byte* source = &MemoryMarshal.GetReference(bytes))
        {
            return EncodeToHexString(source, bytes.Length, hexAlphabet);
        }
    }

    private static unsafe string EncodeToHexString(byte* source, int length, string hexAlphabet)
    {
        string result = string.FastAllocateString(length * 2);

        fixed (char* destination = result, alphabet = hexAlphabet)
        {
            char* dest = destination;
            for (int i = 0; i < length; i++)
            {
                byte b = source[i];
                *dest++ = alphabet[b >> 4];
                *dest++ = alphabet[b & 0xF];
            }
        }

        return result;
    }
}
#endif
