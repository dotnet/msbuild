// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Build.Tasks;

/// <summary>
/// A write-only stream that compresses data in the gzip format on multiple threads.
/// </summary>
/// <remarks>
/// Like pigz, it splits the data into blocks, compresses them independently and joins the results to a single gzip member, which
/// every gzip reader supports. The blocks have a fixed size, so the output doesn't depend on the number of threads or on how the
/// data is written.
/// </remarks>
internal sealed class ParallelGZipStream : Stream
{
    /// <summary>
    /// The number of bytes that are compressed together. Compression can only refer to earlier data in the same block, which makes
    /// the output 0.1 to 0.2% larger with this size.
    /// </summary>
    internal const int BlockSize = 1024 * 1024;

    /// <summary>
    /// The size of the gzip header, which <see cref="GZipEncoder"/> writes without any optional fields.
    /// </summary>
    private const int HeaderSize = 10;

    /// <summary>
    /// The size of the gzip trailer: the CRC-32 checksum and the length of the uncompressed data.
    /// </summary>
    private const int TrailerSize = 8;

    /// <summary>
    /// The maximum number of blocks that wait to be compressed or written. It's higher than the number of threads, so that all of
    /// them stay busy while the oldest block is still being compressed. The upper limit bounds the memory use to about 80 MB.
    /// </summary>
    private static readonly int s_maxPendingBlocks = Math.Min(Environment.ProcessorCount * 2, 32);

    private readonly Stream _destination;

    private readonly int _quality;

    /// <summary>
    /// The blocks that are compressed in the background, in the order of the data.
    /// </summary>
    private readonly Queue<Block> _pendingBlocks = new();

    /// <summary>
    /// The block that is being filled.
    /// </summary>
    private Block _currentBlock;

    /// <summary>
    /// The CRC-32 checksum of the blocks that were written to <see cref="_destination"/>.
    /// </summary>
    private uint _checksum;

    /// <summary>
    /// The uncompressed length of the blocks that were written to <see cref="_destination"/>.
    /// </summary>
    private long _length;

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ParallelGZipStream"/> class.
    /// </summary>
    /// <param name="destination">The stream to write the compressed data to. It's left open.</param>
    /// <param name="compressionLevel">The compression level.</param>
    internal ParallelGZipStream(Stream destination, CompressionLevel compressionLevel)
    {
        _destination = destination;

        // The same zlib levels that GZipStream uses.
        _quality = compressionLevel switch
        {
            CompressionLevel.NoCompression => 0,
            CompressionLevel.Fastest => 1,
            CompressionLevel.SmallestSize => 9,
            _ => 6,
        };

        _currentBlock = new Block(_quality);
    }

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => !_disposed;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (!buffer.IsEmpty)
        {
            // Only pass on a full block once there is more data, because the last block is compressed differently.
            if (_currentBlock.InputLength == BlockSize)
            {
                CompressCurrentBlockInBackground();
            }

            int count = Math.Min(buffer.Length, BlockSize - _currentBlock.InputLength);
            buffer.Slice(0, count).CopyTo(_currentBlock.Input.AsSpan(_currentBlock.InputLength));
            _currentBlock.InputLength += count;
            buffer = buffer.Slice(count);
        }
    }

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Does nothing: a block is only compressed when it's full, so that the output doesn't depend on when the stream is flushed.
    /// </summary>
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;

            try
            {
                _currentBlock.Compress(isLastBlock: true);

                while (_pendingBlocks.Count > 0)
                {
                    WriteOldestPendingBlock().Dispose();
                }

                WriteBlock(_currentBlock);

                Span<byte> trailer = stackalloc byte[TrailerSize];
                BinaryPrimitives.WriteUInt32LittleEndian(trailer, _checksum);
                BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(sizeof(uint)), unchecked((uint)_length));
                _destination.Write(trailer);
            }
            finally
            {
                _currentBlock.Dispose();

                // There are only blocks left if something failed. Don't keep compressing them in the background.
                foreach (Block block in _pendingBlocks)
                {
                    block.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    private void CompressCurrentBlockInBackground()
    {
        // Reuse the buffers and the encoder of the oldest block when the limit is reached. This has to come first: if writing that
        // block fails, Dispose still compresses the current one, which must not be in use on another thread at the same time.
        Block nextBlock = _pendingBlocks.Count + 1 < s_maxPendingBlocks ? new Block(_quality) : WriteOldestPendingBlock();
        nextBlock.InputLength = 0;

        Block block = _currentBlock;
        block.Compression = Task.Run(() => block.Compress(isLastBlock: false));
        _pendingBlocks.Enqueue(block);

        _currentBlock = nextBlock;
    }

    private Block WriteOldestPendingBlock()
    {
        // Only remove the block once it's written, so that Dispose still cleans it up if that fails.
        Block block = _pendingBlocks.Peek();
        block.Compression.GetAwaiter().GetResult();
        WriteBlock(block);

        return _pendingBlocks.Dequeue();
    }

    private void WriteBlock(Block block)
    {
        // Every block was compressed as a gzip member of its own. Only keep the header of the first one.
        int start = _length == 0 ? 0 : HeaderSize;
        _destination.Write(block.Output, start, block.OutputLength - start);

        _checksum = CombineChecksums(_checksum, block.Checksum, block.InputLength);
        _length += block.InputLength;
    }

    /// <summary>
    /// Gets the CRC-32 checksum of two joined pieces of data from their checksums, like <c>crc32_combine</c> in zlib.
    /// </summary>
    /// <remarks>
    /// The checksum is the remainder of a division of polynomials, so the checksum of the first piece is multiplied by x to the
    /// power of the number of bits that follow it.
    /// </remarks>
    private static uint CombineChecksums(uint first, uint second, int secondLength)
    {
        // Polynomials are stored with the coefficient of x^0 in the highest bit.
        const uint One = 1u << 31;
        const uint X = 1u << 30;

        uint shift = One;
        uint power = X;
        for (long bits = secondLength * 8L; bits != 0; bits >>= 1)
        {
            if ((bits & 1) != 0)
            {
                shift = Multiply(shift, power);
            }

            power = Multiply(power, power);
        }

        return Multiply(first, shift) ^ second;

        static uint Multiply(uint left, uint right)
        {
            const uint Crc32Polynomial = 0xEDB88320;

            uint product = 0;
            for (; left != 0; left <<= 1)
            {
                if ((left & One) != 0)
                {
                    product ^= right;
                }

                right = (right & 1) != 0 ? (right >> 1) ^ Crc32Polynomial : right >> 1;
            }

            return product;
        }
    }

    /// <summary>
    /// A block of the data and its compressed form.
    /// </summary>
    private sealed class Block(int quality) : IDisposable
    {
        /// <summary>
        /// The maximum size of a compressed block, including the empty deflate block that <see cref="GZipEncoder.Flush"/> adds.
        /// </summary>
        private static readonly int s_maxOutputLength = (int)GZipEncoder.GetMaxCompressedLength(BlockSize) + 16;

        private readonly GZipEncoder _encoder = new(quality);

        internal byte[] Input { get; } = GC.AllocateUninitializedArray<byte>(BlockSize);

        internal int InputLength { get; set; }

        /// <summary>
        /// Gets the compressed data. It starts with a gzip header.
        /// </summary>
        internal byte[] Output { get; } = GC.AllocateUninitializedArray<byte>(s_maxOutputLength);

        internal int OutputLength { get; private set; }

        /// <summary>
        /// Gets the CRC-32 checksum of the uncompressed data.
        /// </summary>
        internal uint Checksum { get; private set; }

        /// <summary>
        /// Gets or sets the background work that compresses the block.
        /// </summary>
        internal Task Compression { get; set; } = Task.CompletedTask;

        public void Dispose()
        {
            // The block can still be in use on another thread if something failed.
            Compression.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            _encoder.Dispose();
        }

        internal void Compress(bool isLastBlock)
        {
            // Creating an encoder for every block can be slow on Windows: https://github.com/dotnet/runtime/issues/134700
            _encoder.Reset();

            Span<byte> output = Output;
            int length = 0;

            if (!isLastBlock)
            {
                // Flushing ends the block on a byte boundary without marking it as the last one, so that another block can follow.
                length += Validate(_encoder.Compress(Input.AsSpan(0, InputLength), output, out _, out int compressedLength, isFinalBlock: false), compressedLength);
                length += Validate(_encoder.Flush(output.Slice(length), out int flushedLength), flushedLength);
            }

            // Also finish the gzip member of a block that isn't the last one, because its trailer contains the checksum.
            ReadOnlySpan<byte> remainingInput = isLastBlock ? Input.AsSpan(0, InputLength) : [];
            int endLength = length + Validate(_encoder.Compress(remainingInput, output.Slice(length), out _, out int finalLength, isFinalBlock: true), finalLength);

            OutputLength = isLastBlock ? endLength - TrailerSize : length;
            Checksum = BinaryPrimitives.ReadUInt32LittleEndian(output.Slice(endLength - TrailerSize));

            static int Validate(OperationStatus status, int length)
                => status == OperationStatus.Done ? length : throw new InvalidOperationException($"{nameof(GZipEncoder)} returned '{status}'.");
        }
    }
}
