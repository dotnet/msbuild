// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;

namespace Microsoft.Build.BackEnd;

/// <summary>
/// Bounds the memory that reusable node-communication packet buffers keep between packets.
/// </summary>
internal static class PacketBufferRetention
{
    /// <summary>
    /// Capacity of a packet buffer after it is trimmed.
    /// </summary>
    internal const int InitialBufferSize = 128 * 1024; // 128 KB

    /// <summary>
    /// Upper bound on the packet buffer capacity retained between packets.
    /// </summary>
    internal const int MaxRetainedBufferSize = 2 * 1024 * 1024; // 2 MB

    /// <summary>
    /// Releases an oversized packet buffer after a packet that fits within <see cref="MaxRetainedBufferSize"/>.
    /// </summary>
    /// <remarks>
    /// Consecutive large packets keep reusing the large buffer. The first small packet after them returns the
    /// buffer to <see cref="InitialBufferSize"/>, so a long-lived connection does not keep a large object heap
    /// array after one large packet. The stream instance stays the same, so translators bound to it stay valid.
    /// Call this only when no read, write, or deserialization uses the stream's buffer.
    /// </remarks>
    /// <param name="stream">An expandable packet buffer stream.</param>
    /// <param name="packetLength">The length of the packet that was just processed.</param>
    /// <returns><see langword="true"/> if the buffer was trimmed.</returns>
    internal static bool TrimAfterPacket(MemoryStream stream, int packetLength)
        => packetLength <= MaxRetainedBufferSize && TrimIfOversized(stream);

    /// <summary>
    /// Releases a packet buffer whose capacity is larger than <see cref="MaxRetainedBufferSize"/>.
    /// </summary>
    /// <remarks>
    /// Write loops call this when their packet queue is empty, so all packets in one burst reuse the large buffer.
    /// The stream instance stays the same, so translators bound to it stay valid.
    /// Call this only when no read, write, or serialization uses the stream's buffer.
    /// </remarks>
    /// <param name="stream">An expandable packet buffer stream.</param>
    /// <returns><see langword="true"/> if the buffer was trimmed.</returns>
    internal static bool TrimIfOversized(MemoryStream stream)
    {
        if (stream.Capacity <= MaxRetainedBufferSize)
        {
            return false;
        }

        stream.SetLength(0);
        stream.Capacity = InitialBufferSize;
        return true;
    }
}
