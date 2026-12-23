// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Shouldly;
using Xunit;

#nullable enable

namespace Microsoft.Build.UnitTests.BackEnd;

/// <summary>
/// Verifies that a long-lived <see cref="NodeProviderOutOfProcBase.NodeContext"/> does not keep an oversized
/// packet buffer after a large packet.
/// </summary>
public sealed class NodeContextPacketBuffer_Tests
{
    private const int LargePacketSize = PacketBufferRetention.MaxRetainedBufferSize + (1024 * 1024);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void ReadBufferIsReusedForLargePacketsAndTrimmedAfterASmallPacket()
    {
        byte[][] payloads =
        [
            CreatePayload(LargePacketSize, 1),
            CreatePayload(LargePacketSize - 1000, 2),
            CreatePayload(LargePacketSize, 3),
            CreatePayload(100, 4),
            CreatePayload(200, 5),
            CreatePayload(300, 6),
        ];

        using MemoryStream pipe = new(SerializePackets(payloads));
        using Process process = Process.GetCurrentProcess();
        using ManualResetEventSlim terminated = new();
        RecordingPacketFactory factory = new();
        NodeProviderOutOfProcBase.NodeContext context = new(
            1, process, pipe, factory, _ => terminated.Set(), NodePacketTypeExtensions.PacketVersion);

        // The pipe reaches its end after the last packet, which closes the connection.
        context.BeginAsyncPacketRead();
        terminated.Wait(Timeout).ShouldBeTrue();
        context.WaitForSendCompletion((int)Timeout.TotalMilliseconds).ShouldBeTrue();

        factory.Received.Count.ShouldBe(payloads.Length);
        for (int i = 0; i < payloads.Length; i++)
        {
            factory.Received[i].Payload.ShouldBe(payloads[i], $"packet {i}");
        }

        // Each observation shows the buffer state left by the previous packet.
        BufferObservation firstLarge = factory.Received[0].Buffer;
        ReferenceEquals(factory.Received[1].Buffer.Array, firstLarge.Array).ShouldBeTrue("consecutive large packets must reuse the buffer");
        ReferenceEquals(factory.Received[2].Buffer.Array, firstLarge.Array).ShouldBeTrue("consecutive large packets must reuse the buffer");
        ReferenceEquals(factory.Received[3].Buffer.Array, firstLarge.Array).ShouldBeTrue("the first small packet reads into the retained buffer");
        factory.Received[4].Buffer.Capacity.ShouldBeLessThanOrEqualTo(PacketBufferRetention.MaxRetainedBufferSize);
        ReferenceEquals(factory.Received[5].Buffer.Array, factory.Received[4].Buffer.Array).ShouldBeTrue("a trimmed buffer must be reused for small packets");
    }

    [Fact]
    public void WriteBufferIsReusedWithinABurstAndTrimmedWhenTheQueueIsEmpty()
    {
        byte[][] burst =
        [
            CreatePayload(100, 1),
            CreatePayload(LargePacketSize, 2),
            CreatePayload(200, 3),
            CreatePayload(LargePacketSize - 1000, 4),
            CreatePayload(300, 5),
        ];
        List<byte[]> sent = [.. burst];

        using RecordingPipe pipe = new();
        using Process process = Process.GetCurrentProcess();
        using ManualResetEventSlim terminated = new();
        using ManualResetEventSlim releaseGate = new();
        NodeProviderOutOfProcBase.NodeContext context = new(
            1, process, pipe, new RecordingPacketFactory(), _ => terminated.Set(), NodePacketTypeExtensions.PacketVersion);
        context.BeginAsyncPacketRead();

        List<BufferObservation> observations = [];
        int trimmedIndex = -1;
        try
        {
            // The first packet blocks the drain thread until the whole burst is queued, so the burst is one batch.
            context.SendData(new PayloadPacket(burst[0], observations, releaseGate));
            for (int i = 1; i < burst.Length; i++)
            {
                context.SendData(new PayloadPacket(burst[i], observations));
            }

            releaseGate.Set();
            pipe.WaitForLength(SerializePackets(sent).Length, Timeout).ShouldBeTrue();

            // Each observation shows the buffer state left by the previous packet.
            observations.Count.ShouldBe(burst.Length);
            BufferObservation large = observations[2];
            large.Capacity.ShouldBeGreaterThan(PacketBufferRetention.MaxRetainedBufferSize);
            ReferenceEquals(observations[3].Array, large.Array).ShouldBeTrue("a small packet between large packets in one burst must not trim the buffer");
            ReferenceEquals(observations[4].Array, large.Array).ShouldBeTrue("consecutive large packets in one burst must reuse the buffer");

            // The trim runs after the drain thread finds the queue empty. A probe sent before that joins the burst,
            // so send probes until one observes the trimmed buffer.
            for (int probe = 0; probe < 100 && trimmedIndex < 0; probe++)
            {
                byte[] payload = CreatePayload(50, 100 + probe);
                sent.Add(payload);
                context.SendData(new PayloadPacket(payload, observations));
                pipe.WaitForLength(SerializePackets(sent).Length, Timeout).ShouldBeTrue();

                if (observations[^1].Capacity <= PacketBufferRetention.MaxRetainedBufferSize)
                {
                    trimmedIndex = observations.Count - 1;
                }
            }

            trimmedIndex.ShouldBeGreaterThan(0, "the write buffer must be trimmed after the burst");

            byte[] last = CreatePayload(60, 1000);
            sent.Add(last);
            context.SendData(new PayloadPacket(last, observations));
            pipe.WaitForLength(SerializePackets(sent).Length, Timeout).ShouldBeTrue();
            ReferenceEquals(observations[^1].Array, observations[trimmedIndex].Array).ShouldBeTrue("a trimmed buffer must be reused for small packets");
        }
        finally
        {
            releaseGate.Set();
            pipe.CompleteRead();
            terminated.Wait(Timeout).ShouldBeTrue();
            context.WaitForSendCompletion((int)Timeout.TotalMilliseconds).ShouldBeTrue();
        }

        pipe.Written.ShouldBe(SerializePackets(sent));
    }

    private static byte[] CreatePayload(int length, int seed)
    {
        byte[] payload = new byte[length];
        new Random(seed).NextBytes(payload);
        return payload;
    }

    /// <summary>
    /// Produces the wire format that the node provider writes for a sequence of <see cref="PayloadPacket"/>.
    /// </summary>
    private static byte[] SerializePackets(IReadOnlyList<byte[]> payloads)
    {
        using MemoryStream wire = new();
        using MemoryStream body = new();
        ITranslator translator = BinaryTranslator.GetWriteTranslator(body);
        foreach (byte[] payload in payloads)
        {
            body.SetLength(0);
            byte[] value = payload;
            translator.Translate(ref value);
            translator.Writer.Flush();

            wire.WriteByte((byte)PayloadPacket.PacketType);
            int length = checked((int)body.Length);
            wire.WriteByte((byte)length);
            wire.WriteByte((byte)(length >> 8));
            wire.WriteByte((byte)(length >> 16));
            wire.WriteByte((byte)(length >> 24));
            body.WriteTo(wire);
        }

        return wire.ToArray();
    }

    private static BufferObservation Observe(Stream stream)
    {
        MemoryStream memoryStream = (MemoryStream)stream;
        return new BufferObservation(memoryStream.GetBuffer(), memoryStream.Capacity);
    }

    private sealed class BufferObservation(byte[] array, int capacity)
    {
        public byte[] Array { get; } = array;

        public int Capacity { get; } = capacity;
    }

    private sealed class PayloadPacket(byte[] payload, List<BufferObservation> observations, ManualResetEventSlim? gate = null) : INodePacket
    {
        public const NodePacketType PacketType = NodePacketType.LogMessage;

        public NodePacketType Type => PacketType;

        public void Translate(ITranslator translator)
        {
            observations.Add(Observe(translator.Writer.BaseStream));
            gate?.Wait(Timeout).ShouldBeTrue();
            byte[] value = payload;
            translator.Translate(ref value);
        }
    }

    private sealed class RecordingPacketFactory : INodePacketFactory
    {
        public List<(byte[] Payload, BufferObservation Buffer)> Received { get; } = [];

        public void DeserializeAndRoutePacket(int nodeId, NodePacketType packetType, ITranslator translator)
        {
            packetType.ShouldBe(PayloadPacket.PacketType);
            BufferObservation buffer = Observe(translator.Reader.BaseStream);
            byte[]? payload = null;
            translator.Translate(ref payload);
            Received.Add((payload!, buffer));
        }

        public void RoutePacket(int nodeId, INodePacket packet) => packet.ShouldBeOfType<NodeShutdown>();

        public INodePacket DeserializePacket(NodePacketType packetType, ITranslator translator) => throw new NotSupportedException();

        public void RegisterPacketHandler(NodePacketType packetType, NodePacketFactoryMethod factory, INodePacketHandler handler) => throw new NotSupportedException();

        public void UnregisterPacketHandler(NodePacketType packetType) => throw new NotSupportedException();
    }

    /// <summary>
    /// A pipe that records written bytes and returns end-of-stream to reads after <see cref="CompleteRead"/>.
    /// </summary>
    private sealed class RecordingPipe : MemoryStream
    {
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly object _writeLock = new();

        public byte[] Written
        {
            get
            {
                lock (_writeLock)
                {
                    return ToArray();
                }
            }
        }

        public void CompleteRead() => _read.TrySetResult(0);

        public bool WaitForLength(long length, TimeSpan timeout) => SpinWait.SpinUntil(
            () =>
            {
                lock (_writeLock)
                {
                    return Length >= length;
                }
            },
            timeout);

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_writeLock)
            {
                base.Write(buffer, offset, count);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _read.Task;

#if NET
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(_read.Task);
#endif

        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
        {
            Task<int> read = _read.Task;
            _ = read.ContinueWith(t => callback?.Invoke(t), TaskScheduler.Default);
            return read;
        }

        public override int EndRead(IAsyncResult asyncResult) => ((Task<int>)asyncResult).GetAwaiter().GetResult();
    }
}
