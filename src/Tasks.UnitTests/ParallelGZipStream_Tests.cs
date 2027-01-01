// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// ParallelGZipStream is only used by the tar tasks, which are only available on .NET (not .NET Framework).
#if NET

using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Tasks.UnitTests;

public class ParallelGZipStream_Tests
{
    /// <summary>
    /// Covers lengths around the block size, and more blocks than the stream keeps in memory.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(ParallelGZipStream.BlockSize)]
    [InlineData(ParallelGZipStream.BlockSize + 1)]
    [InlineData((40 * ParallelGZipStream.BlockSize) + 12345)]
    public void WritesASingleValidGZipMember(int length)
    {
        byte[] data = CreateCompressibleData(length);

        byte[] compressed = Compress(data, writeSize: 100_000);

        // Unlike GZipStream, the decoder stops at the end of the first member. It validates the checksum and the length.
        byte[] decompressed = new byte[length + 1];
        using GZipDecoder decoder = new();
        decoder.Decompress(compressed, decompressed, out int bytesConsumed, out int bytesWritten).ShouldBe(OperationStatus.Done);

        bytesConsumed.ShouldBe(compressed.Length);
        bytesWritten.ShouldBe(length);
        decompressed.AsSpan(0, bytesWritten).SequenceEqual(data).ShouldBeTrue();
    }

    [Fact]
    public void OutputDoesNotDependOnHowTheDataIsWritten()
    {
        byte[] data = CreateCompressibleData((3 * ParallelGZipStream.BlockSize) + 1);

        byte[] compressed = Compress(data, writeSize: data.Length);

        Compress(data, writeSize: 1_000).AsSpan().SequenceEqual(compressed).ShouldBeTrue();
    }

    /// <summary>
    /// When writing fails, an encoder must not be in use on two threads at the same time, because that crashes the process.
    /// </summary>
    [Fact]
    public void CanBeDisposedAfterWritingFailed()
    {
        byte[] data = CreateCompressibleData(40 * ParallelGZipStream.BlockSize);
        using FailingStream destination = new();

        Should.Throw<IOException>(() =>
        {
            using ParallelGZipStream stream = new(destination, CompressionLevel.Optimal);
            stream.Write(data);
        });
    }

    private static byte[] Compress(byte[] data, int writeSize)
    {
        using MemoryStream destination = new();

        using (ParallelGZipStream stream = new(destination, CompressionLevel.Fastest))
        {
            for (int offset = 0; offset < data.Length; offset += writeSize)
            {
                stream.Write(data, offset, Math.Min(writeSize, data.Length - offset));
            }
        }

        return destination.ToArray();
    }

    private static byte[] CreateCompressibleData(int length)
    {
        byte[] data = new byte[length];
        new Random(0).NextBytes(data);

        for (int i = 0; i < data.Length; i++)
        {
            data[i] &= 0xF;
        }

        return data;
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException();

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException();
    }
}

#endif
