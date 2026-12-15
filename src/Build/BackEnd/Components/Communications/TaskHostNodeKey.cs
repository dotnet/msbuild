// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Internal;

namespace Microsoft.Build.BackEnd;

internal readonly record struct TaskHostLaunchIdentity(
    string ExecutablePath,
    string CommandLineArgs,
    string? DotnetHostPath);

/// <summary>
/// Represents a unique key for identifying task host nodes.
/// Combines the typed task-host request, scheduled node ID, console forwarding, and resolved launch identity.
/// The scheduled node ID is -1 in traditional multi-process builds.
/// </summary>
internal readonly record struct TaskHostNodeKey
{
    internal TaskHostNodeKey(TaskHostRequest request, int nodeId, bool forwardConsoleOutput = false, TaskHostLaunchIdentity? launchIdentity = null)
    {
        Request = WithoutLaunchPaths(request);
        NodeId = nodeId;
        ForwardConsoleOutput = forwardConsoleOutput;
        LaunchIdentity = launchIdentity;
    }

    /// <summary>
    /// Returns a copy of <paramref name="request"/> that keeps only its kind and wire options.
    /// </summary>
    /// <remarks>
    /// Requested launch paths are inputs to path resolution, not part of node identity.
    /// The resolved executable is tracked by <see cref="LaunchIdentity"/>, so retaining the
    /// requested paths would make otherwise-equal keys differ and prevent task-host reuse.
    /// </remarks>
    private static TaskHostRequest WithoutLaunchPaths(TaskHostRequest request)
        => request switch
        {
            NetTaskHostRequest netRequest => new NetTaskHostRequest(netRequest.Options),
            FrameworkTaskHostRequest frameworkRequest => new FrameworkTaskHostRequest(frameworkRequest.Options),
            Clr2TaskHostRequest clr2Request => new Clr2TaskHostRequest(clr2Request.Options),
        };

    internal TaskHostRequest Request { get; }
    internal int NodeId { get; }
    internal bool ForwardConsoleOutput { get; }
    internal TaskHostLaunchIdentity? LaunchIdentity { get; init; }
}
