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
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

#nullable enable

namespace Microsoft.Build.UnitTests.BackEnd;

public sealed class TaskHostLifetimeProtocol_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void CompletionActionRequiresNegotiatedSupport(byte version)
    {
        using MemoryStream stream = new();
        ITranslator writer = BinaryTranslator.GetWriteTranslator(stream);
        writer.NegotiatedPacketVersion = version;
        new NodeBuildComplete(true, NodeBuildCompleteAction.ReuseWithConnection).Translate(writer);
        stream.Position = 0;
        ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.CreateSharedBuffer());
        reader.NegotiatedPacketVersion = version;

        NodeBuildComplete packet = NodeBuildComplete.FactoryForDeserialization(reader);
        packet.PrepareForReuse.ShouldBeTrue();
        packet.Action.ShouldBe(version >= 6 ? NodeBuildCompleteAction.ReuseWithConnection : NodeBuildCompleteAction.Legacy);
        stream.Position.ShouldBe(stream.Length);
    }

    [Fact]
    public void OldParentCompletionIsNotAnOwnershipRequest()
    {
        using MemoryStream stream = new([1]);
        ITranslator reader = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.CreateSharedBuffer());
        reader.NegotiatedPacketVersion = 5;

        NodeBuildComplete packet = NodeBuildComplete.FactoryForDeserialization(reader);
        packet.PrepareForReuse.ShouldBeTrue();
        packet.Action.ShouldBe(NodeBuildCompleteAction.Legacy);
    }

    [Theory]
    [InlineData(5, false, false)]
    [InlineData(6, true, false)]
    [InlineData(7, true, false)]
    [InlineData(5, false, true)]
    [InlineData(6, true, true)]
    public void FrameworkCompletionUsesVersionedLifetimeActions(byte version, bool extended, bool clr2)
    {
        TaskHostHandshake handshake = clr2
            ? new Clr2TaskHostHandshake(new(), BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot)
            : new FrameworkTaskHostHandshake();
        NodePacketTypeExtensions.TryCreateExtendedHeaderType(
            handshake, NodePacketType.NodeBuildComplete, out byte rawType, version).ShouldBe(extended);
        NodePacketTypeExtensions.HasExtendedHeader(rawType).ShouldBe(extended);
        NodePacketTypeExtensions.TryCreateExtendedHeaderType(
            handshake, NodePacketType.TaskHostConfiguration, out _, version).ShouldBeFalse(
                "Framework task configuration keeps its AppDomain-compatible format");
    }

    [Fact]
    public void NetTaskHostAlwaysUsesExtendedPacketHeaders()
    {
        TaskHostHandshake handshake = new NetTaskHostHandshake();
        NodePacketTypeExtensions.TryCreateExtendedHeaderType(
            handshake, NodePacketType.TaskHostConfiguration, out byte rawType).ShouldBeTrue();
        NodePacketTypeExtensions.HasExtendedHeader(rawType).ShouldBeTrue();
        NodePacketTypeExtensions.GetNodePacketType(rawType).ShouldBe(NodePacketType.TaskHostConfiguration);
    }

    [Fact]
    public void WorkerHandshakeDoesNotUseExtendedPacketHeaders()
    {
        WorkerNodeHandshake handshake = new();
        NodePacketTypeExtensions.TryCreateExtendedHeaderType(
            handshake, NodePacketType.NodeBuildComplete, out byte rawType, NodePacketTypeExtensions.PacketVersion).ShouldBeFalse();
        NodePacketTypeExtensions.HasExtendedHeader(rawType).ShouldBeFalse();
    }

    [Fact]
    public void Clr2TaskHostKeepsItsNegotiatedVersionForPacketsWithoutExtendedHeaders()
    {
        TaskHostHandshake clr2 = new Clr2TaskHostHandshake(new(), BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot);
        TaskHostHandshake framework = new FrameworkTaskHostHandshake();
        TaskHostHandshake net = new NetTaskHostHandshake();
        NodePacketTypeExtensions.GetPacketVersionWithoutExtendedHeader(clr2).ShouldBeNull();
        NodePacketTypeExtensions.GetPacketVersionWithoutExtendedHeader(framework).ShouldBe((byte)0);
        NodePacketTypeExtensions.GetPacketVersionWithoutExtendedHeader(net).ShouldBe((byte)0);
        NodePacketTypeExtensions.GetPacketVersionWithoutExtendedHeader(new WorkerNodeHandshake()).ShouldBe((byte)0);
    }

    [Fact]
    public void ConsoleForwardingRequiresANewerProtocolThanOwnership()
    {
        NodePacketTypeExtensions.TaskHostOwnershipMinVersion.ShouldBe((byte)6);
        NodePacketTypeExtensions.ConsoleOutputForwardingMinVersion.ShouldBe((byte)7);
        NodePacketTypeExtensions.GetNegotiatedPacketVersion(6)
            .ShouldBeLessThan(NodePacketTypeExtensions.ConsoleOutputForwardingMinVersion);
        NodePacketTypeExtensions.GetNegotiatedPacketVersion(7)
            .ShouldBe(NodePacketTypeExtensions.ConsoleOutputForwardingMinVersion);
        ((byte)new TaskHostConsoleConfiguration().Type).ShouldBe((byte)0x26);
        ((byte)new ConsoleWritePacket(string.Empty, ConsoleOutput.Standard).Type).ShouldBe((byte)0x3E);
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(7, true)]
    public void Clr4ConsoleConfigurationCarriesItsNegotiatedVersion(byte version, bool extended)
    {
        TaskHostHandshake handshake = new FrameworkTaskHostHandshake();
        NodePacketTypeExtensions.TryCreateExtendedHeaderType(
            handshake, NodePacketType.TaskHostConsoleConfiguration, out byte rawType, version).ShouldBe(extended);
        NodePacketTypeExtensions.HasExtendedHeader(rawType).ShouldBe(extended);
        NodePacketTypeExtensions.GetNodePacketType(rawType).ShouldBe(NodePacketType.TaskHostConsoleConfiguration);
        NodePacketTypeExtensions.TryCreateExtendedHeaderType(
            handshake, NodePacketType.TaskHostConfiguration, out _, version).ShouldBeFalse();
    }

    [Fact]
    public void ClosingAnIdleConnectionStopsItsSender()
    {
        using Process process = Process.GetCurrentProcess();
        using MemoryStream pipe = new();
        using ManualResetEventSlim terminated = new();
        NodePacketFactory factory = new();
        factory.RegisterPacketHandler(NodePacketType.NodeShutdown, NodeShutdown.FactoryForDeserialization, new ShutdownHandler());
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, NodePacketTypeExtensions.PacketVersion), factory, _ => terminated.Set(),
            new NetTaskHostHandshake(new(NodeReuse: true)), connectionPersistsAcrossBuilds: true);

        context.BeginAsyncPacketRead();

        terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        context.WaitForSendCompletion(10_000).ShouldBeTrue("a closed idle connection must not retain its sender thread");
    }

    [Fact]
    public void ShutdownRequestKeepsPipeOpenUntilAcknowledgment()
    {
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ManualResetEventSlim terminated = new();
        using MemoryStream response = new();
        using BinaryWriter writer = new(response);
        writer.Write((byte)NodePacketType.NodeShutdown);
        writer.Write(0);
        new NodeShutdown(NodeShutdownReason.Requested).Translate(BinaryTranslator.GetWriteTranslator(response));
        response.Position = 1;
        writer.Write(checked((int)response.Length - 5));

        NodeProviderOutOfProcBase.NodeContext<WorkerNodeHandshake> context = NodeProviderOutOfProcBase.RequestNodeShutdown(
            process, new(pipe, NodePacketTypeExtensions.PacketVersion), _ => terminated.Set(), new());

        try
        {
            pipe.PacketWritten.Wait(10_000).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
            pipe.CanRead.ShouldBeTrue("sending the request must not close the pipe before the node can acknowledge it");
            terminated.IsSet.ShouldBeFalse();
        }
        finally
        {
            pipe.CompleteRead(response.ToArray());
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
        }

        pipe.CanRead.ShouldBeFalse("the shutdown acknowledgment must close the connection");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalNotificationCannotBeLostByHandlerAttachment(bool attachBeforeFailure)
    {
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ManualResetEventSlim terminated = new();
        NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, NodePacketTypeExtensions.PacketVersion), provider,
            id => { provider.NodeContextTerminated(id); terminated.Set(); },
            new FrameworkTaskHostHandshake(new(NodeReuse: true)),
            connectionPersistsAcrossBuilds: true);
        TaskHostNodeKey key = new(new FrameworkTaskHostRequest(new(NodeReuse: true)), 1);
        RecordingHandler outer = new();
        RecordingHandler nested = new();
        provider.NodeContextCreated(context, key);

        try
        {
            if (attachBeforeFailure)
            {
                provider.TryAttachTaskHandler(context, outer).ShouldBeTrue();
                provider.TryAttachTaskHandler(context, nested).ShouldBeTrue();
                provider.DisconnectFromHost(context, new RecordingHandler());
            }

            provider.PacketReceived(1, new NodeShutdown(NodeShutdownReason.ConnectionFailed));

            provider.TryAttachTaskHandler(context, new RecordingHandler()).ShouldBeFalse(
                "a terminal notification published before attachment must prevent successful acquisition");
            outer.ShutdownCount.ShouldBe(attachBeforeFailure ? 1 : 0);
            nested.ShutdownCount.ShouldBe(attachBeforeFailure ? 1 : 0);
            provider.TaskHandlerRegistrationCount.ShouldBe(0);
        }
        finally
        {
            pipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void UnsupportedParameterConversionDoesNotAttachOrConfigure(byte negotiatedPacketVersion)
    {
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ManualResetEventSlim terminated = new();
        NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());
        NetTaskHostRequest request = new(TaskHostHandshakeOptions.None);
        TaskHostNodeKey key = new(
            request,
            1,
            launchIdentity: new TaskHostLaunchIdentity("host", string.Empty, string.Empty));
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, negotiatedPacketVersion), provider,
            id => { provider.NodeContextTerminated(id); terminated.Set(); },
            request.CreateHandshake(),
            connectionPersistsAcrossBuilds: true);
        provider.NodeContextCreated(context, key);
        provider.TryAttachTaskHandler(context, new RecordingHandler()).ShouldBeTrue();

        try
        {
            provider.AcquireAndSetUpHost(
                request,
                1,
                false,
                provider,
                new RecordingHandler(),
                configuration: null,
                requiresParameterConversion: true,
                out bool parameterConversionUnsupported,
                out _,
                out bool wasNewlyCreated,
                out NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> connection).ShouldBeFalse();

            parameterConversionUnsupported.ShouldBeTrue();
            wasNewlyCreated.ShouldBeFalse();
            connection.ShouldBeNull();
            provider.TaskHandlerRegistrationCount.ShouldBe(1);
            pipe.PacketWritten.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            pipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReusedConnectionWaitsForCleanupOrFailure(bool failConnection)
    {
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ManualResetEventSlim terminated = new();
        NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, NodePacketTypeExtensions.PacketVersion), provider,
            id => { provider.NodeContextTerminated(id); terminated.Set(); },
            new FrameworkTaskHostHandshake(new(NodeReuse: true)),
            connectionPersistsAcrossBuilds: true);
        TaskHostNodeKey key = new(new FrameworkTaskHostRequest(new(NodeReuse: true)), 1);
        provider.NodeContextCreated(context, key);
        Task shutdown = Task.Run(() => provider.ShutdownConnectedNodes(enableReuse: true));

        try
        {
            pipe.PacketWritten.Wait(10_000).ShouldBeTrue();
            shutdown.Wait(100).ShouldBeFalse("sending the reset is not proof that disposal finished");

            if (failConnection)
            {
                pipe.CompleteRead();
            }
            else
            {
                provider.PacketReceived(1, new NodeBuildComplete(true, NodeBuildCompleteAction.ReuseWithConnection));
            }

            shutdown.Wait(10_000).ShouldBeTrue();
            provider.ConnectedNodes.ContainsKey(key).ShouldBe(!failConnection);
        }
        finally
        {
            pipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            shutdown.Wait(10_000).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredConnectionCannotAffectItsReplacement(bool previouslyReused)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
        ChangeWaves.ResetStateForTests();
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ControlledReadStream replacementPipe = new();
        using ManualResetEventSlim terminated = new();
        using ManualResetEventSlim replacementTerminated = new();
        NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());
        TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(TaskHostParameters.Empty, nodeReuse: previouslyReused);
        TaskHostHandshake handshake = CreateHandshake(request);
        TaskHostNodeKey key = new(request, 1);
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, NodePacketTypeExtensions.PacketVersion), provider,
            id => { provider.NodeContextTerminated(id); terminated.Set(); }, handshake, previouslyReused);
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> replacement = new(
            2, process, new(replacementPipe, NodePacketTypeExtensions.PacketVersion), provider,
            id => { provider.NodeContextTerminated(id); replacementTerminated.Set(); }, handshake, previouslyReused);
        provider.NodeContextCreated(context, key);
        RecordingHandler retiringHandler = new();
        RecordingHandler replacementHandler = new();
        provider.TryAttachTaskHandler(context, retiringHandler).ShouldBeTrue();
        Task shutdown = Task.Run(() => provider.ShutdownConnectedNodes(enableReuse: false));
        bool replacementReadStarted = false;

        try
        {
            shutdown.Wait(10_000).ShouldBeTrue("retirement must not wait for the child's disposal");
            pipe.PacketWritten.Wait(10_000).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
            provider.ConnectedNodes.ShouldBeEmpty();
            provider.TryAttachTaskHandler(context, new RecordingHandler()).ShouldBeFalse();
            provider.TryReactivateTaskHandler(context, retiringHandler).ShouldBeFalse();
            provider.TaskHandlerRegistrationCount.ShouldBe(1, "an aborted task must still receive its connection's terminal notification");
            retiringHandler.ShutdownCount.ShouldBe(0);

            provider.NodeContextCreated(replacement, key);
            replacementReadStarted = true;
            provider.TryAttachTaskHandler(replacement, replacementHandler).ShouldBeTrue();
            provider.TryReactivateTaskHandler(context, retiringHandler).ShouldBeFalse();
            provider.PacketReceived(1, new NodeBuildComplete(true, NodeBuildCompleteAction.ReuseWithConnection));
            provider.PacketReceived(1, new NodeShutdown(NodeShutdownReason.Requested));
            pipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            provider.NodeContextTerminated(1);
            retiringHandler.ShutdownCount.ShouldBe(1);
            replacementHandler.ShutdownCount.ShouldBe(0);
            provider.ConnectedNodes[key].ShouldBeSameAs(replacement);
        }
        finally
        {
            if (!replacementReadStarted)
            {
                replacement.BeginAsyncPacketRead();
            }
            pipe.CompleteRead();
            replacementPipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            replacementTerminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
            replacement.WaitForSendCompletion(10_000).ShouldBeTrue();
        }
    }

    [Fact]
    public void ReactivationFollowsNodeOwnershipInsteadOfDispatchOrder()
    {
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ManualResetEventSlim terminated = new();
        var provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(
            BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, NodePacketTypeExtensions.PacketVersion), provider,
            id => { provider.NodeContextTerminated(id); terminated.Set(); },
            new FrameworkTaskHostHandshake());
        provider.NodeContextCreated(context, new TaskHostNodeKey(new FrameworkTaskHostRequest(TaskHostHandshakeOptions.None), 1));
        PacketRecordingHandler first = new();
        PacketRecordingHandler middle = new();
        PacketRecordingHandler last = new();
        try
        {
            provider.TryAttachTaskHandler(context, first).ShouldBeTrue();
            provider.TryAttachTaskHandler(context, middle).ShouldBeTrue();
            provider.TryAttachTaskHandler(context, last).ShouldBeTrue();
            INodePacket packet = new TaskHostCoresRequest(1, false);
            provider.PacketReceived(1, packet);
            last.Packets.ShouldHaveSingleItem().ShouldBeSameAs(packet);

            provider.TryReactivateTaskHandler(context, first).ShouldBeTrue();
            provider.PacketReceived(1, packet);
            first.Packets.ShouldHaveSingleItem().ShouldBeSameAs(packet);
            middle.Packets.ShouldBeEmpty();
            last.Packets.Count.ShouldBe(1);

            provider.DisconnectFromHost(context, middle);
            provider.TryReactivateTaskHandler(context, middle).ShouldBeFalse();
            provider.PacketReceived(1, packet);
            first.Packets.Count.ShouldBe(2);
            provider.DisconnectFromHost(context, first);
            provider.PacketReceived(1, packet);
            last.Packets.Count.ShouldBe(2);

            provider.PacketReceived(1, new NodeShutdown(NodeShutdownReason.ConnectionFailed));
            last.Packets[^1].Type.ShouldBe(NodePacketType.NodeShutdown);
            provider.TryReactivateTaskHandler(context, last).ShouldBeFalse();
            provider.TaskHandlerRegistrationCount.ShouldBe(0);
        }
        finally
        {
            pipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
        }
    }

    [Fact]
    public void LogMessageAfterTaskHandlerIsDetachedIsDropped()
    {
        NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(
            BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());

        provider.PacketReceived(
            1,
            new LogMessagePacket(new KeyValuePair<int, BuildEventArgs>(
                1,
                new BuildMessageEventArgs("late message", null, "LateLogger", MessageImportance.Low))));
        provider.TaskHandlerRegistrationCount.ShouldBe(0);
    }

    private sealed class PacketRecordingHandler : INodePacketHandler
    {
        internal List<INodePacket> Packets { get; } = [];
        public void PacketReceived(int node, INodePacket packet) => Packets.Add(packet);
    }

    [Fact]
    public void OlderTaskHostStillWaitsForShutdown()
    {
        using Process process = Process.GetCurrentProcess();
        using ControlledReadStream pipe = new();
        using ManualResetEventSlim terminated = new();
        NodeProviderOutOfProcTaskHost provider = (NodeProviderOutOfProcTaskHost)NodeProviderOutOfProcTaskHost.CreateComponent(BuildComponentType.OutOfProcTaskHostNodeProvider);
        provider.InitializeComponent(new MockHost());
        TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(TaskHostParameters.Empty, nodeReuse: false);
        NodeProviderOutOfProcBase.NodeContext<TaskHostHandshake> context = new(
            1, process, new(pipe, 5), provider, id => { provider.NodeContextTerminated(id); terminated.Set(); }, CreateHandshake(request));
        provider.NodeContextCreated(context, new TaskHostNodeKey(request, 1));
        Task shutdown = Task.Run(() => provider.ShutdownConnectedNodes(enableReuse: false));

        try
        {
            pipe.PacketWritten.Wait(10_000).ShouldBeTrue();
            shutdown.Wait(100).ShouldBeFalse();
        }
        finally
        {
            pipe.CompleteRead();
            terminated.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            shutdown.Wait(10_000).ShouldBeTrue();
            context.WaitForSendCompletion(10_000).ShouldBeTrue();
        }
    }

    private static TaskHostHandshake CreateHandshake(TaskHostRequest request) => request switch
    {
        NetTaskHostRequest net => net.CreateHandshake(),
        FrameworkTaskHostRequest framework => framework.CreateHandshake(),
        Clr2TaskHostRequest clr2 => clr2.CreateHandshake(BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot),
    };

    private sealed class RecordingHandler : INodePacketHandler
    {
        public int ShutdownCount { get; private set; }
        public void PacketReceived(int node, INodePacket packet)
        {
            packet.Type.ShouldBe(NodePacketType.NodeShutdown);
            ShutdownCount++;
        }
    }

    private sealed class ControlledReadStream : MemoryStream
    {
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _packetWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? _response;
        private int _responsePosition;
        public Task PacketWritten => _packetWritten.Task;
        public void CompleteRead(byte[]? response = null)
        {
            _response = response;
            _read.TrySetResult(0);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            _packetWritten.TrySetResult(true);
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await _read.Task.ConfigureAwait(false);
            return ReadResponse(buffer.AsSpan(offset, count));
        }
#if NET
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _read.Task.ConfigureAwait(false);
            return ReadResponse(buffer.Span);
        }
#endif
        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
        {
            Task<int> read = ReadAsync(buffer, offset, count, CancellationToken.None);
            _ = read.ContinueWith(t => callback?.Invoke(t), TaskScheduler.Default);
            return read;
        }
        public override int EndRead(IAsyncResult asyncResult) => ((Task<int>)asyncResult).GetAwaiter().GetResult();

        private int ReadResponse(Span<byte> buffer)
        {
            ReadOnlySpan<byte> remaining = _response.AsSpan(_responsePosition);
            int count = Math.Min(buffer.Length, remaining.Length);
            remaining[..count].CopyTo(buffer);
            _responsePosition += count;
            return count;
        }
    }

    private sealed class ShutdownHandler : INodePacketHandler
    {
        public void PacketReceived(int node, INodePacket packet)
        {
            packet.Type.ShouldBe(NodePacketType.NodeShutdown);
        }
    }
}
