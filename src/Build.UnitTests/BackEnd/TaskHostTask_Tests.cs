// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    public class TaskHostTask_Tests
    {
        [Fact]
        public void HandlesAssemblyResolutionSearchTraceEvent()
        {
            var buildEngine = new MockEngine();
            var searchEvent = new AssemblyResolutionSearchTraceEventArgs(
                "Requested",
                targetProcessorArchitecture: null,
                [
                    new AssemblyResolutionSearchAttempt(
                        "candidate.dll",
                        "search-path",
                        parentAssembly: null,
                        assemblyName: null,
                        AssemblyResolutionSearchResult.FileNotFound,
                        processorArchitecture: null,
                        logAssemblyFoldersEx: false),
                ],
                "ResolveAssemblyReference",
                MessageImportance.Low,
                DateTime.UtcNow);
            var packet = new LogMessagePacket(new KeyValuePair<int, BuildEventArgs>(0, searchEvent));

            TaskHostTask.HandleLoggedMessage(buildEngine, packet);

            buildEngine.MessageEvents.ShouldHaveSingleItem().ShouldBeSameAs(searchEvent);
        }

        [Fact]
        public void DrainReceivedPackets_StopsAtTaskComplete()
        {
            var buildEngine = new MockEngine();
            TaskHostTask task = CreateTask();
            task.BuildEngine = buildEngine;

            var preCompletionMessage = new BuildMessageEventArgs("before completion", null, "ExampleTask", MessageImportance.Normal);
            var postCompletionError = new BuildErrorEventArgs(null, "TEST0001", "project.proj", 1, 1, 0, 0, "after completion", null, "ExampleTask");

            task.PacketReceived(0, new LogMessagePacket(new KeyValuePair<int, BuildEventArgs>(0, preCompletionMessage)));
            task.PacketReceived(0, new TaskHostTaskComplete(
                new OutOfProcTaskHostTaskResult(TaskCompleteType.Success),
#if FEATURE_REPORTFILEACCESSES
                fileAccessData: null,
#endif
                buildProcessEnvironment: null));
            task.PacketReceived(0, new LogMessagePacket(new KeyValuePair<int, BuildEventArgs>(0, postCompletionError)));

            task.DrainReceivedPackets().ShouldBeTrue();
            buildEngine.MessageEvents.ShouldHaveSingleItem().ShouldBeSameAs(preCompletionMessage);
            buildEngine.ErrorEvents.ShouldBeEmpty();
        }

#nullable enable
        [Fact]
        public void GetPropertyValue_DistinguishesNullOutputFromMissingOutput()
        {
            TaskHostTask task = CreateTask();
            task.PacketReceived(0, new TaskHostTaskComplete(
                new OutOfProcTaskHostTaskResult(TaskCompleteType.Success, new Dictionary<string, object> { ["NullOutput"] = null! }),
#if FEATURE_REPORTFILEACCESSES
                fileAccessData: null,
#endif
                buildProcessEnvironment: null));
            task.DrainReceivedPackets().ShouldBeTrue();

            task.GetPropertyValue(new TaskPropertyInfo("NullOutput", typeof(string), output: true, required: false)).ShouldBeNull();
            var missingOutput = new TaskPropertyInfo("MissingOutput", typeof(string), output: true, required: false);
            Should.Throw<MissingMemberException>(() => task.GetPropertyValue(missingOutput)).Message.ShouldContain("MissingOutput");
        }

        private static TaskHostTask CreateTask() =>
            new TaskHostTask(
                ElementLocation.Create("project.proj"),
                taskLoggingContext: null,
                buildComponentHost: null,
                plan: new LegacyExternalTaskPlan(TaskHostParameters.Empty, "ExampleTask", "Example.ExampleTask", "Task.dll", "Task.dll"),
                allowNodeReuse: false,
                forwardConsoleOutput: false,
                projectFile: "project.proj",
#if FEATURE_APPDOMAIN
                appDomainSetup: null,
#endif
                hostServices: null,
                scheduledNodeId: 1,
                taskEnvironment: TaskEnvironmentHelper.CreateForTest());
#nullable disable
    }
}
