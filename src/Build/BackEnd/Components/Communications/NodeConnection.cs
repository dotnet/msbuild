// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.IO.Pipes;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;

namespace Microsoft.Build.BackEnd;

internal union NodeConnectionResult(NodeConnectionResult.Connected, NodeConnectionResult.Failed)
{
    internal sealed class Connected
    {
        internal Connected(Stream stream, byte negotiatedPacketVersion)
        {
            ArgumentNullException.ThrowIfNull(stream);
            Stream = stream;
            NegotiatedPacketVersion = negotiatedPacketVersion;
        }

        internal Stream Stream { get; }
        internal byte NegotiatedPacketVersion { get; }
    }

    internal sealed class Failed
    {
        internal Failed(HandshakeStatus status, string errorMessage)
        {
            Assumed.True(status is not HandshakeStatus.Success, "A failed connection cannot have a successful handshake status.");
            ArgumentNullException.ThrowIfNull(errorMessage);
            Status = status;
            ErrorMessage = errorMessage;
        }

        internal HandshakeStatus Status { get; }
        internal string ErrorMessage { get; }
    }
}

internal static class NodeConnection
{
    /// <summary>
    /// Attempts to connect to the specified process.
    /// </summary>
    internal static NodeConnectionResult TryConnectToProcess<THandshake>(int nodeProcessId, int timeout, THandshake handshake)
        where THandshake : INodeHandshake
    {
        // Try and connect to the process.
        string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(nodeProcessId);

#pragma warning disable SA1111, SA1009 // Closing parenthesis should be on line of last parameter
        NamedPipeClientStream nodeStream = new NamedPipeClientStream(
            serverName: ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous
#if FEATURE_PIPEOPTIONS_CURRENTUSERONLY
            | PipeOptions.CurrentUserOnly
#endif
        );
#pragma warning restore SA1111, SA1009 // Closing parenthesis should be on line of last parameter
        CommunicationsUtilities.Trace($"Attempting connect to PID {nodeProcessId} with pipe {pipeName} with timeout {timeout} ms");

        try
        {
            NodeConnectionResult result = TryConnectToPipeStream(nodeStream, pipeName, handshake, timeout);
            if (result is NodeConnectionResult.Failed failed)
            {
                CommunicationsUtilities.Trace($"Failed to connect to pipe {pipeName}. {failed.ErrorMessage.TrimEnd()}");
                nodeStream.Dispose();
            }

            return result;
        }
        catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
        {
            // Can be:
            // UnauthorizedAccessException -- Couldn't connect, might not be a node.
            // IOException -- Couldn't connect, already in use.
            // TimeoutException -- Couldn't connect, might not be a node.
            // InvalidOperationException – Couldn’t connect, probably a different build
            CommunicationsUtilities.Trace($"Failed to connect to pipe {pipeName}. {e.Message.TrimEnd()}");

            // If we don't close any stream, we might hang up the child
            nodeStream.Dispose();

            return new NodeConnectionResult.Failed(HandshakeStatus.Undefined, e.Message);
        }
    }

    /// <summary>
    /// Connect to named pipe stream and ensure validate handshake and security.
    /// </summary>
    /// <remarks>
    /// Reused by MSBuild server client <see cref="Microsoft.Build.Server.MSBuildClient"/>.
    /// </remarks>
    internal static NodeConnectionResult TryConnectToPipeStream<THandshake>(NamedPipeClientStream nodeStream, string pipeName, THandshake handshake, int timeout)
        where THandshake : INodeHandshake
    {
        nodeStream.Connect(timeout);

#if !FEATURE_PIPEOPTIONS_CURRENTUSERONLY
        if (NativeMethodsShared.IsWindows)
        {
            // Verify that the owner of the pipe is us.  This prevents a security hole where a remote node has
            // been faked up with ACLs that would let us attach to it.  It could then issue fake build requests back to
            // us, potentially causing us to execute builds that do harmful or unexpected things.  The pipe owner can
            // only be set to the user's own SID by a normal, unprivileged process.  The conditions where a faked up
            // remote node could set the owner to something else would also let it change owners on other objects, so
            // this would be a security flaw upstream of us.
            NodeProviderOutOfProcBase.ValidateRemotePipeSecurityOnWindows(nodeStream);
        }
#endif

        HandshakeComponents handshakeComponents = handshake.RetrieveHandshakeComponents();
        foreach (var component in handshakeComponents.EnumerateComponents())
        {
            CommunicationsUtilities.Trace($"Writing handshake part {component.Key} ({component.Value}) to pipe {pipeName}");
            nodeStream.WriteIntForHandshake(component.Value);
        }

        // This indicates that we have finished all the parts of our handshake; hopefully the endpoint has as well.
        nodeStream.WriteEndOfHandshakeSignal();

        CommunicationsUtilities.Trace($"Reading handshake from pipe {pipeName}");

        if (nodeStream.TryReadEndOfHandshakeSignal(
            true,
#if NETCOREAPP2_1_OR_GREATER
            timeout,
#endif
            out HandshakeResult innerResult))
        {
            // We got a connection.
            CommunicationsUtilities.Trace($"Successfully connected to pipe {pipeName}...!");
            return new NodeConnectionResult.Connected(nodeStream, innerResult.NegotiatedPacketVersion);
        }
        else
        {
            return new NodeConnectionResult.Failed(innerResult.Status, innerResult.ErrorMessage ?? string.Empty);
        }
    }
}
