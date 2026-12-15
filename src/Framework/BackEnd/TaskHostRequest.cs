// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.Build.Internal;

/// <summary>
/// A runtime-specific request, before the task host's installation identity is resolved.
/// </summary>
/// <remarks>
/// Union declarations do not generate equality members. Task-host node keys compare requests,
/// so explicit equality avoids reflection-based <see cref="System.ValueType.Equals(object)"/>
/// and boxing the union for each comparison.
/// </remarks>
internal union TaskHostRequest(
    NetTaskHostRequest,
    FrameworkTaskHostRequest,
    Clr2TaskHostRequest) : System.IEquatable<TaskHostRequest>
{
    public bool Equals(TaskHostRequest other) => this switch
    {
        NetTaskHostRequest request => other is NetTaskHostRequest otherRequest && request.Equals(otherRequest),
        FrameworkTaskHostRequest request => other is FrameworkTaskHostRequest otherRequest && request.Equals(otherRequest),
        Clr2TaskHostRequest request => other is Clr2TaskHostRequest otherRequest && request.Equals(otherRequest),
        _ => other.Value is null,
    };

    public override bool Equals(object? obj) => obj is TaskHostRequest other && Equals(other);

    public override int GetHashCode() => this switch
    {
        NetTaskHostRequest request => request.GetHashCode(),
        FrameworkTaskHostRequest request => request.GetHashCode(),
        Clr2TaskHostRequest request => request.GetHashCode(),
        _ => 0,
    };

    internal TaskHostHandshakeOptions Options => this switch
    {
        NetTaskHostRequest request => request.Options,
        FrameworkTaskHostRequest request => request.Options,
        Clr2TaskHostRequest request => request.Options,
    };

    internal TaskHostArchitecture Architecture => Options.Architecture;
    internal bool NodeReuse => Options.NodeReuse;

    internal HandshakeOptions HandshakeOptions => this switch
    {
        NetTaskHostRequest request => request.HandshakeOptions,
        FrameworkTaskHostRequest request => request.HandshakeOptions,
        Clr2TaskHostRequest request => request.HandshakeOptions,
    };

    internal TaskHostLaunchPaths LaunchPaths => this switch
    {
        NetTaskHostRequest request => request.LaunchPaths,
        FrameworkTaskHostRequest request => request.LaunchPaths,
        Clr2TaskHostRequest request => request.LaunchPaths,
    };
}

/// <summary>
/// A request for a .NET Framework task host (the <c>clr4</c> or <c>clr2</c> runtime), which is
/// located in an MSBuild or Visual Studio installation rather than in a .NET SDK.
/// </summary>
internal union ClrTaskHostRequest(
    FrameworkTaskHostRequest,
    Clr2TaskHostRequest)
{
    internal TaskHostArchitecture Architecture => this switch
    {
        FrameworkTaskHostRequest request => request.Options.Architecture,
        Clr2TaskHostRequest request => request.Options.Architecture,
    };

    internal HandshakeOptions HandshakeOptions => this switch
    {
        FrameworkTaskHostRequest request => request.HandshakeOptions,
        Clr2TaskHostRequest request => request.HandshakeOptions,
    };
}

// Both paths affect reuse decisions, even when a Framework host does not use them to launch.
internal readonly record struct TaskHostLaunchPaths(string? MSBuildAssemblyPath = null, string? DotnetHostPath = null);

internal readonly record struct NetTaskHostRequest(TaskHostHandshakeOptions Options, TaskHostLaunchPaths LaunchPaths = default)
{
    internal HandshakeOptions HandshakeOptions => Options.ToWireOptions() | HandshakeOptions.TaskHost | HandshakeOptions.NET;

    internal NetTaskHostHandshake CreateHandshake(string? toolsDirectory = null) => new(Options, toolsDirectory);
}

internal readonly record struct FrameworkTaskHostRequest(TaskHostHandshakeOptions Options, TaskHostLaunchPaths LaunchPaths = default)
{
    internal HandshakeOptions HandshakeOptions => Options.ToWireOptions() | HandshakeOptions.TaskHost;

    internal FrameworkTaskHostHandshake CreateHandshake() => new(Options);
}

internal readonly record struct Clr2TaskHostRequest(TaskHostHandshakeOptions Options, TaskHostLaunchPaths LaunchPaths = default)
{
    internal HandshakeOptions HandshakeOptions => Options.ToWireOptions() | HandshakeOptions.TaskHost | HandshakeOptions.CLR2;

    internal Clr2TaskHostHandshake CreateHandshake(string toolsDirectory) => new(Options, toolsDirectory);
}
