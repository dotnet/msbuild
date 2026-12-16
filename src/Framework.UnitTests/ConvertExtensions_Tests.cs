// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class ConvertExtensions_Tests
{
    [Fact]
    public void ToHexString_EmptyArray_ReturnsEmptyString()
        => Convert.ToHexString(Array.Empty<byte>()).ShouldBe(string.Empty);

    [Fact]
    public void ToHexStringLower_EmptyArray_ReturnsEmptyString()
        => Convert.ToHexStringLower(Array.Empty<byte>()).ShouldBe(string.Empty);

    [Fact]
    public void ToHexString_EmptySpan_ReturnsEmptyString()
        => Convert.ToHexString(ReadOnlySpan<byte>.Empty).ShouldBe(string.Empty);

    [Fact]
    public void ToHexStringLower_EmptySpan_ReturnsEmptyString()
        => Convert.ToHexStringLower(ReadOnlySpan<byte>.Empty).ShouldBe(string.Empty);

    [Fact]
    public void ToHexString_ReturnsUppercaseHex()
    {
        byte[] data = [0x00, 0x0F, 0x10, 0x9A, 0xBC, 0xDE, 0xFF];
        Convert.ToHexString(data).ShouldBe("000F109ABCDEFF");
    }

    [Fact]
    public void ToHexStringLower_ReturnsLowercaseHex()
    {
        byte[] data = [0x00, 0x0F, 0x10, 0x9A, 0xBC, 0xDE, 0xFF];
        Convert.ToHexStringLower(data).ShouldBe("000f109abcdeff");
    }

    [Fact]
    public void ToHexString_Span_ReturnsUppercaseHex()
    {
        ReadOnlySpan<byte> data = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];
        Convert.ToHexString(data).ShouldBe("0123456789ABCDEF");
    }

    [Fact]
    public void ToHexStringLower_Span_ReturnsLowercaseHex()
    {
        ReadOnlySpan<byte> data = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];
        Convert.ToHexStringLower(data).ShouldBe("0123456789abcdef");
    }

    [Fact]
    public void ToHexString_OffsetAndLength_ReturnsExpectedSlice()
    {
        byte[] data = [0x01, 0x23, 0xAB, 0xCD, 0xEF];

        Convert.ToHexString(data, 1, 3).ShouldBe("23ABCD");
        Convert.ToHexStringLower(data, 1, 3).ShouldBe("23abcd");
        Convert.ToHexString(data, data.Length, 0).ShouldBe(string.Empty);
        Convert.ToHexStringLower(data, data.Length, 0).ShouldBe(string.Empty);
    }

    [Fact]
    public void ToHexString_AllByteValues_EncodesAllBytes()
    {
        byte[] data = new byte[256];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)i;
        }

        string upper = Convert.ToHexString(data);
        string lower = Convert.ToHexStringLower(data);
        string upperSpan = Convert.ToHexString(data.AsSpan());
        string lowerSpan = Convert.ToHexStringLower(data.AsSpan());

        upper.Length.ShouldBe(512);
        upper.ShouldStartWith("000102030405060708090A0B0C0D0E0F");
        upper.ShouldEndWith("F0F1F2F3F4F5F6F7F8F9FAFBFCFDFEFF");
        upperSpan.ShouldBe(upper);

        lower.ShouldBe(upper.ToLowerInvariant());
        lowerSpan.ShouldBe(lower);
    }

    [Fact]
    public void ToHexString_NullArray_ThrowsArgumentNullException()
    {
        _ = Should.Throw<ArgumentNullException>(() => Convert.ToHexString(null!));
        _ = Should.Throw<ArgumentNullException>(() => Convert.ToHexString(null!, 0, 0));
        _ = Should.Throw<ArgumentNullException>(() => Convert.ToHexStringLower(null!));
        _ = Should.Throw<ArgumentNullException>(() => Convert.ToHexStringLower(null!, 0, 0));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, -1)]
    [InlineData(2, 3)]
    [InlineData(5, 0)]
    public void ToHexString_InvalidRange_ThrowsArgumentOutOfRangeException(int offset, int length)
    {
        byte[] data = [0x01, 0x02, 0x03, 0x04];

        _ = Should.Throw<ArgumentOutOfRangeException>(() => Convert.ToHexString(data, offset, length));
        _ = Should.Throw<ArgumentOutOfRangeException>(() => Convert.ToHexStringLower(data, offset, length));
    }
}
