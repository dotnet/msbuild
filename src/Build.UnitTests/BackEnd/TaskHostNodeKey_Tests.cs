// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests.BackEnd
{
    /// <summary>
    /// Tests for TaskHostNodeKey record struct functionality.
    /// </summary>
    public class TaskHostNodeKey_Tests
    {
        private static readonly NetTaskHostRequest s_netRequest = new(TaskHostHandshakeOptions.None);
        private static readonly FrameworkTaskHostRequest s_frameworkRequest = new(new(TaskHostArchitecture.X64));

        [Fact]
        public void TaskHostNodeKey_Equality_SameValues_AreEqual()
        {
            TaskHostLaunchIdentity launchIdentity = new("msbuild", "arguments", "dotnet");
            var key1 = new TaskHostNodeKey(s_netRequest, 1, launchIdentity: launchIdentity);
            var key2 = new TaskHostNodeKey(s_netRequest, 1, launchIdentity: launchIdentity);

            key1.ShouldBe(key2);
            (key1 == key2).ShouldBeTrue();
            key1.GetHashCode().ShouldBe(key2.GetHashCode());
        }

        [Fact]
        public void TaskHostNodeKey_Equality_DifferentNodeId_AreNotEqual()
        {
            var key1 = new TaskHostNodeKey(s_netRequest, 1);
            var key2 = new TaskHostNodeKey(s_netRequest, 2);

            key1.ShouldNotBe(key2);
            (key1 != key2).ShouldBeTrue();
        }

        [Fact]
        public void TaskHostNodeKey_Equality_DifferentRequestKinds_AreNotEqual()
        {
            var key1 = new TaskHostNodeKey(s_netRequest, 1);
            var key2 = new TaskHostNodeKey(s_frameworkRequest, 1);

            key1.ShouldNotBe(key2);
            (key1 != key2).ShouldBeTrue();
        }

        [Fact]
        public void TaskHostNodeKey_Equality_DifferentRequestKindsWithSameOptions_AreNotEqual()
        {
            TaskHostHandshakeOptions options = new(TaskHostArchitecture.X64, NodeReuse: true);
            TaskHostNodeKey net = new(new NetTaskHostRequest(options), 1);
            TaskHostNodeKey framework = new(new FrameworkTaskHostRequest(options), 1);
            TaskHostNodeKey clr2 = new(new Clr2TaskHostRequest(options), 1);

            net.ShouldNotBe(framework);
            framework.ShouldNotBe(clr2);
            clr2.ShouldNotBe(net);
        }

        [Theory]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr4)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr2)]
        public void TaskHostNodeKey_Equality_DifferentArchitectures_AreNotEqual(string runtime)
        {
            TaskHostNodeKey x64 = new(CommunicationsUtilities.GetTaskHostRequest(new(runtime, XMakeAttributes.MSBuildArchitectureValues.x64)), 1);
            TaskHostNodeKey arm64 = new(CommunicationsUtilities.GetTaskHostRequest(new(runtime, XMakeAttributes.MSBuildArchitectureValues.arm64)), 1);
            TaskHostNodeKey x86 = new(CommunicationsUtilities.GetTaskHostRequest(new(runtime, XMakeAttributes.MSBuildArchitectureValues.x86)), 1);

            x64.ShouldNotBe(arm64);
            arm64.ShouldNotBe(x86);
            x86.ShouldNotBe(x64);
        }

        [Theory]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.net)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr4)]
        public void TaskHostNodeKey_Equality_DifferentNodeReuse_AreNotEqual(string runtime)
        {
            TaskHostParameters parameters = new(runtime, XMakeAttributes.MSBuildArchitectureValues.x64);
            TaskHostNodeKey reusable = new(CommunicationsUtilities.GetTaskHostRequest(parameters, nodeReuse: true), 1);
            TaskHostNodeKey singleUse = new(CommunicationsUtilities.GetTaskHostRequest(parameters, nodeReuse: false), 1);

            reusable.ShouldNotBe(singleUse);
        }

        [Fact]
        public void TaskHostRequest_DefaultValuesAreEqual()
        {
            TaskHostRequest first = default;
            TaskHostRequest second = default;

            first.Equals(second).ShouldBeTrue();
            first.GetHashCode().ShouldBe(second.GetHashCode());
            first.Equals((TaskHostRequest)s_netRequest).ShouldBeFalse();
            ((TaskHostRequest)s_netRequest).Equals(first).ShouldBeFalse();
        }

        [Fact]
        public void TaskHostNodeKey_Equality_DifferentConsoleForwarding_AreNotEqual()
        {
            var key1 = new TaskHostNodeKey(s_netRequest, 1, forwardConsoleOutput: false);
            var key2 = new TaskHostNodeKey(s_netRequest, 1, forwardConsoleOutput: true);

            key1.ShouldNotBe(key2);
            (key1 != key2).ShouldBeTrue();
        }

        [Theory]
        [InlineData("other-msbuild", "arguments", "dotnet")]
        [InlineData("msbuild", "other-arguments", "dotnet")]
        [InlineData("msbuild", "arguments", "other-dotnet")]
        public void TaskHostNodeKey_Equality_DifferentLaunchIdentityComponents_AreNotEqual(
            string executablePath,
            string commandLineArgs,
            string dotnetHostPath)
        {
            var key1 = new TaskHostNodeKey(
                s_netRequest,
                1,
                launchIdentity: new TaskHostLaunchIdentity("msbuild", "arguments", "dotnet"));
            var key2 = new TaskHostNodeKey(
                s_netRequest,
                1,
                launchIdentity: new TaskHostLaunchIdentity(executablePath, commandLineArgs, dotnetHostPath));

            key1.ShouldNotBe(key2);
            (key1 != key2).ShouldBeTrue();
        }

        [Fact]
        public void TaskHostNodeKey_Equality_NullAndPopulatedLaunchIdentity_AreNotEqual()
        {
            var keyWithoutIdentity = new TaskHostNodeKey(s_netRequest, 1);
            var keyWithIdentity = new TaskHostNodeKey(
                s_netRequest,
                1,
                launchIdentity: new TaskHostLaunchIdentity(string.Empty, string.Empty, string.Empty));

            keyWithoutIdentity.ShouldNotBe(keyWithIdentity);
        }

        [Fact]
        public void TaskHostNodeKey_Equality_UnspecifiedAndX86ShareWireIdentity()
        {
            FrameworkTaskHostRequest unspecified = new(new(TaskHostArchitecture.Unspecified));
            FrameworkTaskHostRequest x86 = new(new(TaskHostArchitecture.X86));
            TaskHostNodeKey unspecifiedKey = new(unspecified, 1);
            TaskHostNodeKey x86Key = new(x86, 1);

            unspecified.Options.Architecture.ShouldNotBe(x86.Options.Architecture);
            unspecifiedKey.ShouldBe(x86Key);
            unspecifiedKey.GetHashCode().ShouldBe(x86Key.GetHashCode());
        }

        [Theory]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.net)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr4)]
        [InlineData(XMakeAttributes.MSBuildRuntimeValues.clr2)]
        public void TaskHostNodeKey_IgnoresLaunchPriorityBeforeResolution(string runtime)
        {
            TaskHostParameters parameters = new(runtime, XMakeAttributes.MSBuildArchitectureValues.x64);
            TaskHostNodeKey normal = new(CommunicationsUtilities.GetTaskHostRequest(parameters, lowPriority: false), 1);
            TaskHostNodeKey low = new(CommunicationsUtilities.GetTaskHostRequest(parameters, lowPriority: true), 1);

            low.ShouldBe(normal);
            low.GetHashCode().ShouldBe(normal.GetHashCode());
        }

        [Fact]
        public void TaskHostNodeKey_UsesResolvedLaunchIdentityInsteadOfRequestedPaths()
        {
            NetTaskHostRequest first = new(TaskHostHandshakeOptions.None, new("sdk-one", "dotnet-one"));
            NetTaskHostRequest second = new(TaskHostHandshakeOptions.None, new("sdk-two", "dotnet-two"));
            TaskHostNodeKey firstKey = new(first, 1);
            TaskHostNodeKey secondKey = new(second, 1);

            firstKey.ShouldBe(secondKey);
            (firstKey with { LaunchIdentity = new TaskHostLaunchIdentity("sdk-one", "", "dotnet-one") })
                .ShouldNotBe(secondKey with { LaunchIdentity = new TaskHostLaunchIdentity("sdk-two", "", "dotnet-two") });
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(7, false)]
        [InlineData(8, true)]
        public void ParameterConversionSupportComesFromNegotiatedPacketVersion(byte version, bool expected)
        {
            TaskHostTask.CanConvertTaskParameters(version).ShouldBe(expected);
        }

        [Fact]
        public void TaskHostNodeKey_CanBeUsedAsDictionaryKey()
        {
            var dict = new System.Collections.Generic.Dictionary<TaskHostNodeKey, string>();
            TaskHostLaunchIdentity launchIdentity = new("msbuild", "arguments", "dotnet");
            var key1 = new TaskHostNodeKey(s_netRequest, 1, launchIdentity: launchIdentity);
            var key2 = new TaskHostNodeKey(s_frameworkRequest, 2);

            dict[key1] = "value1";
            dict[key2] = "value2";

            dict[key1].ShouldBe("value1");
            dict[key2].ShouldBe("value2");

            // Create a new key with same values as key1
            var key1Copy = new TaskHostNodeKey(s_netRequest, 1, launchIdentity: launchIdentity);
            dict[key1Copy].ShouldBe("value1");
        }

        [Fact]
        public void TaskHostNodeKey_LargeNodeId_Works()
        {
            // Test that we can use node IDs greater than 255 (the previous limit)
            var key1 = new TaskHostNodeKey(s_netRequest, 256);
            var key2 = new TaskHostNodeKey(s_netRequest, 1000);
            var key3 = new TaskHostNodeKey(s_netRequest, int.MaxValue);

            key1.NodeId.ShouldBe(256);
            key2.NodeId.ShouldBe(1000);
            key3.NodeId.ShouldBe(int.MaxValue);

            // Ensure they are all different
            key1.ShouldNotBe(key2);
            key2.ShouldNotBe(key3);
            key1.ShouldNotBe(key3);
        }

        [Fact]
        public void TaskHostNodeKey_NegativeNodeId_Works()
        {
            // Traditional multi-proc builds use -1 for node ID
            var key = new TaskHostNodeKey(s_netRequest, -1);

            key.NodeId.ShouldBe(-1);
            key.Request.ShouldBe(s_netRequest);
        }

        [Fact]
        public void TaskHostNodeKey_PreservesRequestWireOptions()
        {
            TaskHostRequest[] requests =
            [
                new FrameworkTaskHostRequest(TaskHostHandshakeOptions.None),
                s_netRequest,
                s_frameworkRequest,
                new NetTaskHostRequest(new(NodeReuse: true)),
                new Clr2TaskHostRequest(TaskHostHandshakeOptions.None),
                new FrameworkTaskHostRequest(new(TaskHostArchitecture.Arm64))
            ];

            foreach (TaskHostRequest request in requests)
            {
                var key = new TaskHostNodeKey(request, 42);

                key.Request.Value.GetType().ShouldBe(request.Value.GetType());
                key.Request.Options.ShouldBe(request.Options);
                key.Request.LaunchPaths.ShouldBe(default);
                key.NodeId.ShouldBe(42);
            }
        }
    }
}
