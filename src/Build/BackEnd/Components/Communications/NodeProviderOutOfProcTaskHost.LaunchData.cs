// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Internal;
using Microsoft.Build.Shared;

namespace Microsoft.Build.BackEnd;

/// <summary>
/// Launch recipes that create the handshake, node mode, and command line for each task-host request.
/// </summary>
internal partial class NodeProviderOutOfProcTaskHost
{
    internal static NodeLaunchData<TaskHostHandshake> CreateNetAppHostLaunchData(
        NetTaskHostRequest request,
        string msBuildLocation,
        string? toolsDirectory)
    {
        TaskHostHandshake handshake = request.CreateHandshake(toolsDirectory);

        return new(
            msBuildLocation,
            GetTaskHostCommandLineArgs(handshake),
            handshake,
            DotnetHostEnvironmentHelper.CreateDotnetRootEnvironmentOverrides(request.LaunchPaths.DotnetHostPath)
                ?? throw new NodeFailedToLaunchException(errorCode: null, ResourceUtilities.GetResourceString("DotnetHostPathNotSet")));
    }

    internal static NodeLaunchData<TaskHostHandshake> CreateNetDllLaunchData(
        NetTaskHostRequest request,
        string msBuildDllPath,
        string? toolsDirectory)
    {
        string? dotnetHostPath = request.LaunchPaths.DotnetHostPath;
#if RUNTIME_TYPE_NETCORE
        if (string.IsNullOrEmpty(dotnetHostPath))
        {
            dotnetHostPath = CurrentHost.GetCurrentHost();
        }
#endif

        TaskHostHandshake handshake = request.CreateHandshake(toolsDirectory);

        return new(
            dotnetHostPath,
            $"\"{msBuildDllPath}\" {GetTaskHostCommandLineArgs(handshake)}",
            handshake);
    }

    internal static NodeLaunchData<TaskHostHandshake> CreateFrameworkLaunchData(
        FrameworkTaskHostRequest request,
        string msBuildLocation)
    {
        TaskHostHandshake handshake = request.CreateHandshake();

        return new(
            msBuildLocation,
            GetTaskHostCommandLineArgs(handshake),
            handshake);
    }

    internal static NodeLaunchData<TaskHostHandshake> CreateClr2LaunchData(
        Clr2TaskHostRequest request,
        string msBuildLocation,
        string toolsDirectory)
    {
        TaskHostHandshake handshake = request.CreateHandshake(toolsDirectory);
        return new(msBuildLocation, GetTaskHostCommandLineArgs(handshake), handshake);
    }

    private static string GetTaskHostCommandLineArgs(TaskHostHandshake handshake)
        => handshake switch
        {
            NetTaskHostHandshake or FrameworkTaskHostHandshake
#if !FEATURE_NET35_TASKHOST
                or Clr2TaskHostHandshake
#endif
                =>
                $"/nologo {NodeLaunchData.GetNodeModeCommandLineArgument(handshake)} /nodereuse:{handshake.NodeReuse} /low:{handshake.LowPriority} /parentpacketversion:{NodePacketTypeExtensions.PacketVersion} ",
#if FEATURE_NET35_TASKHOST
            Clr2TaskHostHandshake => string.Empty,
#endif
        };
}
