// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests.BackEnd
{
    /// <summary>
    /// Tests for <see cref="CommunicationsUtilities.GetTaskHostRequest"/> covering the worker
    /// node side of NET task host launches: the worker node must suppress its own architecture
    /// bit on the wire so already-shipped SDK TaskHost nodes (whose <c>IsAllowedBitnessMismatch</c>
    /// tolerates "worker node sent no arch bit") accept the connection regardless of either
    /// process arch.
    /// </summary>
    public sealed class CommunicationsUtilities_Tests
    {
        [Theory]
        [InlineData(XMakeAttributes.MSBuildArchitectureValues.x64)]
        [InlineData(XMakeAttributes.MSBuildArchitectureValues.arm64)]
        [InlineData(XMakeAttributes.MSBuildArchitectureValues.x86)]
        public void NetTaskHostRequest_SuppressesParentArchBit(string workerArchitecture)
        {
            var parameters = new TaskHostParameters(
                runtime: XMakeAttributes.MSBuildRuntimeValues.net,
                architecture: workerArchitecture);

            TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(parameters);
            (request is NetTaskHostRequest).ShouldBeTrue();
            HandshakeOptions options = request.HandshakeOptions;

            options.HasFlag(HandshakeOptions.NET).ShouldBeTrue();
            options.HasFlag(HandshakeOptions.X64).ShouldBeFalse();
            options.HasFlag(HandshakeOptions.Arm64).ShouldBeFalse();
        }

        [Fact]
        public void FrameworkTaskHostRequest_KeepsX64ArchBit()
        {
            var parameters = new TaskHostParameters(
                runtime: XMakeAttributes.MSBuildRuntimeValues.clr4,
                architecture: XMakeAttributes.MSBuildArchitectureValues.x64);

            TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(parameters);
            (request is FrameworkTaskHostRequest).ShouldBeTrue();
            HandshakeOptions options = request.HandshakeOptions;

            options.HasFlag(HandshakeOptions.X64).ShouldBeTrue();
        }

        [Fact]
        public void FrameworkTaskHostRequest_KeepsArm64ArchBit()
        {
            var parameters = new TaskHostParameters(
                runtime: XMakeAttributes.MSBuildRuntimeValues.clr4,
                architecture: XMakeAttributes.MSBuildArchitectureValues.arm64);

            HandshakeOptions options = CommunicationsUtilities.GetTaskHostRequest(parameters).HandshakeOptions;

            options.HasFlag(HandshakeOptions.Arm64).ShouldBeTrue();
        }

        [Theory]
        [InlineData("x86", (int)TaskHostArchitecture.X86, 0)]
        [InlineData("x64", (int)TaskHostArchitecture.X64, (int)HandshakeOptions.X64)]
        [InlineData("ARM64", (int)TaskHostArchitecture.Arm64, (int)HandshakeOptions.Arm64)]
        [InlineData("unknown", (int)TaskHostArchitecture.Unspecified, 0)]
        public void FrameworkTaskHostRequest_EncodesOneArchitecture(string architecture, int expectedArchitecture, int expectedWireBits)
        {
            FrameworkTaskHostRequest request = CommunicationsUtilities.GetFrameworkTaskHostRequest(architecture);

            request.Options.Architecture.ShouldBe((TaskHostArchitecture)expectedArchitecture);
            (request.HandshakeOptions & (HandshakeOptions.X64 | HandshakeOptions.Arm64)).ShouldBe((HandshakeOptions)expectedWireBits);
        }

        [Fact]
        public void TaskHostOptions_ExcludeLaunchPriorityFromWireFlags()
        {
            TaskHostHandshakeOptions options = new(
                TaskHostArchitecture.Arm64,
                NodeReuse: true,
                LowPriority: true,
                Administrator: true,
                SidecarTaskHost: true);

            options.ToWireOptions().ShouldBe(
                HandshakeOptions.Arm64 | HandshakeOptions.NodeReuse
                | HandshakeOptions.Administrator | HandshakeOptions.SidecarTaskHost);
            options.LowPriority.ShouldBeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TaskHostHandshake_KeepsChildArchBit(bool net)
        {
            HandshakeOptions options = net
                ? CommunicationsUtilities.GetCurrentNetTaskHostHandshake().HandshakeOptions
                : CommunicationsUtilities.GetCurrentFrameworkTaskHostHandshake().HandshakeOptions;
            options.HasFlag(HandshakeOptions.TaskHost).ShouldBeTrue();
            options.HasFlag(HandshakeOptions.NET).ShouldBe(net);
            options.HasFlag(HandshakeOptions.CLR2).ShouldBeFalse();

            string currentArch = XMakeAttributes.GetCurrentMSBuildArchitecture();
            if (currentArch.Equals(XMakeAttributes.MSBuildArchitectureValues.x64, System.StringComparison.OrdinalIgnoreCase))
            {
                options.HasFlag(HandshakeOptions.X64).ShouldBeTrue();
            }
            else if (currentArch.Equals(XMakeAttributes.MSBuildArchitectureValues.arm64, System.StringComparison.OrdinalIgnoreCase))
            {
                options.HasFlag(HandshakeOptions.Arm64).ShouldBeTrue();
            }
            else
            {
                // x86 or unknown: no arch bit is expected on the TaskHost node side either.
                options.HasFlag(HandshakeOptions.X64).ShouldBeFalse();
                options.HasFlag(HandshakeOptions.Arm64).ShouldBeFalse();
            }
        }

        public enum HandshakeFactory
        {
            Worker,
            Server,
            Rar,
            CurrentNetTaskHost,
            CurrentFrameworkTaskHost,
            TaskHostRequest,
        }

        public static TheoryData<HandshakeFactory, string?, string?, bool, bool> ProductionHandshakeFactories
        {
            get
            {
                TheoryData<HandshakeFactory, string?, string?, bool, bool> data = new()
                {
                    { HandshakeFactory.Rar, null, null, false, false },
                };

                foreach (bool nodeReuse in (bool[])[false, true])
                {
                    foreach (bool lowPriority in (bool[])[false, true])
                    {
                        data.Add(HandshakeFactory.Worker, null, null, nodeReuse, lowPriority);
                        data.Add(HandshakeFactory.Server, null, null, nodeReuse, lowPriority);
                        data.Add(HandshakeFactory.CurrentNetTaskHost, null, null, nodeReuse, lowPriority);
                        data.Add(HandshakeFactory.CurrentFrameworkTaskHost, null, null, nodeReuse, lowPriority);

                        // No runtime means the current runtime, as a task-host child computes its own handshake.
                        data.Add(HandshakeFactory.TaskHostRequest, null, null, nodeReuse, lowPriority);
                        foreach (string runtime in (string[])[XMakeAttributes.MSBuildRuntimeValues.net, XMakeAttributes.MSBuildRuntimeValues.clr4, XMakeAttributes.MSBuildRuntimeValues.clr2])
                        {
                            foreach (string architecture in (string[])[XMakeAttributes.MSBuildArchitectureValues.x86, XMakeAttributes.MSBuildArchitectureValues.x64, XMakeAttributes.MSBuildArchitectureValues.arm64])
                            {
                                data.Add(HandshakeFactory.TaskHostRequest, runtime, architecture, nodeReuse, lowPriority);
                            }
                        }
                    }
                }

                return data;
            }
        }

        /// <summary>
        /// Pins the exact option bits that each production factory sends on the wire.
        /// </summary>
        /// <remarks>
        /// Already-deployed peers compare these bits, so a stray bit breaks connections even when this
        /// repository's parent and child change together. The expected values use literal bit values and
        /// compute architecture and elevation independently of the code under test.
        /// </remarks>
        [Theory]
        [MemberData(nameof(ProductionHandshakeFactories))]
        public void ProductionHandshakeFactories_SendShippedWireOptions(
            HandshakeFactory factory, string? runtime, string? architecture, bool nodeReuse, bool lowPriority)
        {
            const int TaskHost = 1, Clr2 = 2, X64 = 4, NodeReuse = 8, LowPriority = 16, Administrator = 32, Net = 64, Arm64 = 128;

            int processArchitecture = ArchitectureBits(RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => XMakeAttributes.MSBuildArchitectureValues.x64,
                Architecture.Arm64 => XMakeAttributes.MSBuildArchitectureValues.arm64,
                _ => XMakeAttributes.MSBuildArchitectureValues.x86,
            });
            int administrator = IsAdministrator() ? Administrator : 0;
            int reuse = nodeReuse ? NodeReuse : 0;
            int priority = lowPriority ? LowPriority : 0;

            (INodeHandshake Handshake, int Expected) result = factory switch
            {
                HandshakeFactory.Worker => (CommunicationsUtilities.GetWorkerNodeHandshake(nodeReuse, lowPriority),
                    processArchitecture | reuse | priority | administrator),
                HandshakeFactory.Server => (CommunicationsUtilities.GetServerNodeHandshake(nodeReuse: nodeReuse, lowPriority: lowPriority),
                    processArchitecture | reuse | priority | administrator),
                HandshakeFactory.Rar => (CommunicationsUtilities.GetRarNodeHandshake(), 0),

                // Existing task hosts do not report launch priority.
                HandshakeFactory.CurrentNetTaskHost => (CommunicationsUtilities.GetCurrentNetTaskHostHandshake(nodeReuse, lowPriority),
                    TaskHost | Net | processArchitecture | reuse | administrator),
                HandshakeFactory.CurrentFrameworkTaskHost => (CommunicationsUtilities.GetCurrentFrameworkTaskHostHandshake(nodeReuse, lowPriority),
                    TaskHost | processArchitecture | reuse | administrator),
                HandshakeFactory.TaskHostRequest => CreateRequestHandshake(),
                _ => throw new ArgumentOutOfRangeException(nameof(factory)),
            };

            result.Handshake.HandshakeOptions.ShouldBe((HandshakeOptions)result.Expected);
            result.Handshake.RetrieveHandshakeComponents().Options.ShouldBe(
                CommunicationsUtilities.AvoidEndOfHandshakeSignal(result.Expected | (CommunicationsUtilities.handshakeVersion << 24)));

            (INodeHandshake, int) CreateRequestHandshake()
            {
                TaskHostParameters parameters = runtime is null ? TaskHostParameters.Empty : new(runtime, architecture);
                TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(parameters, nodeReuse, lowPriority);
                int expectedRequest = runtime switch
                {
#if NET
                    // A .NET child keeps its architecture bit so already-deployed parents can connect.
                    null => TaskHost | Net | processArchitecture | reuse | administrator,
#else
                    null => TaskHost | processArchitecture | reuse | administrator,
#endif

                    // The parent cannot know the SDK task host's architecture.
                    XMakeAttributes.MSBuildRuntimeValues.net => TaskHost | Net | reuse | administrator,
                    XMakeAttributes.MSBuildRuntimeValues.clr4 => TaskHost | ArchitectureBits(architecture) | reuse | administrator,

                    // CLR2 task hosts do not support node reuse.
                    XMakeAttributes.MSBuildRuntimeValues.clr2 => TaskHost | Clr2 | ArchitectureBits(architecture) | administrator,
                    _ => throw new ArgumentOutOfRangeException(nameof(runtime)),
                };

                request.HandshakeOptions.ShouldBe((HandshakeOptions)expectedRequest);
                INodeHandshake requestHandshake = request switch
                {
                    NetTaskHostRequest netRequest => netRequest.CreateHandshake(),
                    FrameworkTaskHostRequest frameworkRequest => frameworkRequest.CreateHandshake(),
                    Clr2TaskHostRequest clr2Request => clr2Request.CreateHandshake(BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot),
                };

                return (requestHandshake, expectedRequest);
            }

            static int ArchitectureBits(string? value) => value switch
            {
                XMakeAttributes.MSBuildArchitectureValues.x64 => X64,
                XMakeAttributes.MSBuildArchitectureValues.arm64 => Arm64,
                _ => 0,
            };
        }

        private static bool IsAdministrator()
        {
#if NET
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
#endif
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        [Theory]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.net, true)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr4, true)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr2, false)]
        public void TaskHostRequest_PreservesPriorityAndRuntimeReusePolicy(string runtime, bool reuseExpected)
        {
            TaskHostParameters parameters = new(runtime: runtime, architecture: XMakeAttributes.MSBuildArchitectureValues.arm64);
            TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(
                parameters, nodeReuse: true, lowPriority: true);

            request.HandshakeOptions.HasFlag(HandshakeOptions.TaskHost).ShouldBeTrue();
            request.HandshakeOptions.HasFlag(HandshakeOptions.NodeReuse).ShouldBe(reuseExpected);
            request.Options.LowPriority.ShouldBeTrue();
            request.HandshakeOptions.HasFlag(HandshakeOptions.LowPriority).ShouldBeFalse();
            request.HandshakeOptions.HasFlag(HandshakeOptions.NET).ShouldBe(runtime == XMakeAttributes.MSBuildRuntimeValues.net);
            request.HandshakeOptions.HasFlag(HandshakeOptions.CLR2).ShouldBe(runtime == XMakeAttributes.MSBuildRuntimeValues.clr2);
            request.HandshakeOptions.HasFlag(HandshakeOptions.Arm64).ShouldBe(runtime != XMakeAttributes.MSBuildRuntimeValues.net);
        }

        [Theory]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.net)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr4)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr2)]
        [InlineData(null)]
        public void TaskHostRequest_PreservesExplicitLaunchPaths(string? runtime)
        {
            TaskHostParameters parameters = new(
                runtime: runtime,
                architecture: runtime is null ? null : XMakeAttributes.MSBuildArchitectureValues.x64,
                dotnetHostPath: "dotnet-host",
                msBuildAssemblyPath: "msbuild-directory");

            TaskHostRequest request = CommunicationsUtilities.GetTaskHostRequest(parameters);

            request.LaunchPaths.MSBuildAssemblyPath.ShouldBe("msbuild-directory");
            request.LaunchPaths.DotnetHostPath.ShouldBe("dotnet-host");
        }

        [Fact]
        public void TaskHostRequests_CreateTypedHandshakesWithExpectedInstallationIdentity()
        {
            string toolsDirectory = Path.Combine(Path.GetTempPath(), "resolved-task-host");
            string currentToolsDirectory = BuildEnvironmentHelper.Instance.MSBuildToolsDirectoryRoot;
            Version fileVersion = new(typeof(IBuildEngine).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version);
            NetTaskHostRequest netRequest = CommunicationsUtilities.GetNetTaskHostRequest(nodeReuse: true);
            FrameworkTaskHostRequest frameworkRequest = CommunicationsUtilities.GetFrameworkTaskHostRequest(
                XMakeAttributes.MSBuildArchitectureValues.x64, nodeReuse: true);
            Clr2TaskHostRequest clr2Request = CommunicationsUtilities.GetClr2TaskHostRequest(
                XMakeAttributes.MSBuildArchitectureValues.x64);

            NetTaskHostHandshake net = netRequest.CreateHandshake(toolsDirectory);
            FrameworkTaskHostHandshake framework = frameworkRequest.CreateHandshake();
            Clr2TaskHostHandshake clr2 = clr2Request.CreateHandshake(toolsDirectory);

            net.HandshakeOptions.ShouldBe(netRequest.HandshakeOptions);
            framework.HandshakeOptions.ShouldBe(frameworkRequest.HandshakeOptions);
            clr2.HandshakeOptions.ShouldBe(clr2Request.HandshakeOptions);
            net.HandshakeOptions.HasFlag(HandshakeOptions.X64).ShouldBeFalse();
            clr2.HandshakeOptions.HasFlag(HandshakeOptions.NodeReuse).ShouldBeFalse();
            AssertIdentity(net.RetrieveHandshakeComponents(), toolsDirectory, new Version(99, 99, 99, 99));
            AssertIdentity(framework.RetrieveHandshakeComponents(), currentToolsDirectory, fileVersion);
            AssertIdentity(clr2.RetrieveHandshakeComponents(), toolsDirectory, fileVersion);

            void AssertIdentity(HandshakeComponents components, string directory, Version version)
            {
                int expectedSalt = CommunicationsUtilities.GetHashCode(
                    (Environment.GetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT") ?? string.Empty) + directory);
                components.Salt.ShouldBe(CommunicationsUtilities.AvoidEndOfHandshakeSignal(expectedSalt));
                components.FileVersionMajor.ShouldBe(version.Major);
                components.FileVersionMinor.ShouldBe(version.Minor);
                components.FileVersionBuild.ShouldBe(version.Build);
                components.FileVersionPrivate.ShouldBe(version.Revision);
            }
        }

        [Fact]
        public void NodeFactories_PreserveWorkerServerAndRarOptions()
        {
            WorkerNodeHandshake worker = CommunicationsUtilities.GetWorkerNodeHandshake(nodeReuse: true, lowPriority: true);
            ServerNodeHandshake server = CommunicationsUtilities.GetServerNodeHandshake("instance", nodeReuse: true, lowPriority: true);
            ServerNodeHandshake otherServer = CommunicationsUtilities.GetServerNodeHandshake("other-instance", nodeReuse: true, lowPriority: true);
            ServerNodeHandshake rar = CommunicationsUtilities.GetRarNodeHandshake();

            worker.HandshakeOptions.HasFlag(HandshakeOptions.NodeReuse).ShouldBeTrue();
            worker.HandshakeOptions.HasFlag(HandshakeOptions.LowPriority).ShouldBeTrue();
            (worker.HandshakeOptions & (HandshakeOptions.TaskHost | HandshakeOptions.NET | HandshakeOptions.CLR2)).ShouldBe(HandshakeOptions.None);
            server.HandshakeOptions.ShouldBe(worker.HandshakeOptions);
            server.RetrieveHandshakeComponents().SessionId.ShouldBe(0);
            server.ComputeHash().ShouldNotBe(otherServer.ComputeHash());
            rar.HandshakeOptions.ShouldBe(HandshakeOptions.None);
        }
    }
}
