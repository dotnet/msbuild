// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;

using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;

namespace Microsoft.Build.BackEnd
{
    /// <summary>
    /// Represents the configuration data needed to launch a node process.
    /// </summary>
    /// <param name="MSBuildLocation">The path to the executable to launch (e.g., MSBuild.exe or dotnet.exe).</param>
    /// <param name="CommandLineArgs">The command line arguments to pass to the executable.</param>
    /// <param name="EnvironmentOverrides">
    /// Optional environment variable overrides for the process.
    /// A non-null value sets or overrides that variable. A null value removes the variable
    /// from the child process environment - this is used to clear architecture-specific
    /// DOTNET_ROOT variants (e.g., DOTNET_ROOT_X64) that would otherwise take precedence
    /// over DOTNET_ROOT when launching an app host.
    /// </param>
    internal readonly record struct NodeLaunchData(
        string MSBuildLocation,
        string CommandLineArgs,
        IDictionary<string, string?>? EnvironmentOverrides = null)
    {
        internal static NodeLaunchData<WorkerNodeHandshake> ForWorker(
            bool nodeReuse,
            bool lowPriority)
        {
            WorkerNodeHandshake handshake = CommunicationsUtilities.GetWorkerNodeHandshake(nodeReuse, lowPriority);

            return new(
                msBuildLocation: null,
                commandLineArgs: GetWorkerCommandLineArgs(handshake),
                handshake,
                DotnetHostEnvironmentHelper.CreateDotnetRootEnvironmentOverrides());
        }

        internal static NodeLaunchData<TaskHostHandshake> ForNetTaskHostAppHost(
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

        internal static NodeLaunchData<TaskHostHandshake> ForNetTaskHostDll(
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

        internal static NodeLaunchData<TaskHostHandshake> ForFrameworkTaskHost(
            FrameworkTaskHostRequest request,
            string msBuildLocation)
        {
            TaskHostHandshake handshake = request.CreateHandshake();

            return new(
                msBuildLocation,
                GetTaskHostCommandLineArgs(handshake),
                handshake);
        }

        internal static NodeLaunchData<TaskHostHandshake> ForClr2TaskHost(
            Clr2TaskHostRequest request,
            string msBuildLocation,
            string toolsDirectory)
        {
            TaskHostHandshake handshake = request.CreateHandshake(toolsDirectory);
            return new(msBuildLocation, GetTaskHostCommandLineArgs(handshake), handshake);
        }

        private static string GetWorkerCommandLineArgs(WorkerNodeHandshake handshake)
            => $"/noautoresponse /nologo {GetNodeModeCommandLineArgument(handshake)} /nodeReuse:{handshake.NodeReuse.ToString().ToLowerInvariant()} /low:{handshake.LowPriority.ToString().ToLowerInvariant()}";

        private static string GetTaskHostCommandLineArgs(TaskHostHandshake handshake)
            => handshake switch
            {
                NetTaskHostHandshake or FrameworkTaskHostHandshake
#if !FEATURE_NET35_TASKHOST
                    or Clr2TaskHostHandshake
#endif
                    =>
                    $"/nologo {GetNodeModeCommandLineArgument(handshake)} /nodereuse:{handshake.NodeReuse} /low:{handshake.LowPriority} /parentpacketversion:{NodePacketTypeExtensions.PacketVersion} ",
#if FEATURE_NET35_TASKHOST
                Clr2TaskHostHandshake => string.Empty,
#endif
            };

        private static string GetNodeModeCommandLineArgument(ILaunchableNodeHandshake handshake)
            => handshake.ExpectedNodeMode is NodeMode nodeMode
                ? NodeModeHelper.ToCommandLineArgument(nodeMode)
                : string.Empty;
    }

    internal readonly record struct NodeLaunchData<THandshake>
        where THandshake : ILaunchableNodeHandshake
    {
        internal NodeLaunchData(
            string? msBuildLocation,
            string commandLineArgs,
            THandshake handshake,
            IDictionary<string, string?>? environmentOverrides = null)
        {
            MSBuildLocation = msBuildLocation;
            CommandLineArgs = commandLineArgs;
            Handshake = handshake;
            EnvironmentOverrides = environmentOverrides;
        }

        internal string? MSBuildLocation { get; }
        internal string CommandLineArgs { get; }
        internal THandshake Handshake { get; }
        internal NodeMode? ExpectedNodeMode => Handshake.ExpectedNodeMode;
        internal IDictionary<string, string?>? EnvironmentOverrides { get; }
    }

    internal interface INodeLauncher
    {
        /// <summary>
        /// Creates a new MSBuild process using the specified launch configuration.
        /// </summary>
        /// <param name="launchData">The configuration data for launching the node process.</param>
        /// <param name="nodeId">The unique identifier for the node being launched.</param>
        /// <returns>The started process.</returns>
        Process Start(NodeLaunchData launchData, int nodeId);
    }
}
