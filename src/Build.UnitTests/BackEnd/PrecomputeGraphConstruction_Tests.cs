// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.BackEnd;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.Engine.UnitTests.BackEnd
{
    public sealed class PrecomputeGraphConstruction_Tests
    {
        private readonly ITestOutputHelper _output;

        public PrecomputeGraphConstruction_Tests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void DiskFreeGraphRoundTripsAndExecutesCapturedTask()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            var execution = new MockTaskExecution();
            Microsoft.Build.Utilities.Task.RegisterTask(
                nameof(MockTask),
                () => new MockTask(execution));
            string projectPath = GetInMemoryPath("disk-free.proj");
            string project = $"""
                <Project DefaultTargets="Build" ToolsVersion="DiskFree">
                  <ItemGroup>
                    <SingleInput Include="single.cs">
                      <Kind>Single</Kind>
                    </SingleInput>
                    <Input Include="first.cs">
                      <Kind>First</Kind>
                    </Input>
                    <Input Include="second.cs">
                      <Kind>Second</Kind>
                    </Input>
                  </ItemGroup>
                  <UsingTask TaskName="{nameof(MockTask)}" AssemblyFile="{GetInMemoryPath("missing-task.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build" Inputs="input.txt" Outputs="output.txt">
                    <{nameof(MockTask)}
                        StringValue="hello"
                        IntValue="42"
                        BoolValue="true"
                        StringValues="alpha;beta"
                        IntValues="1;2"
                        Item="@(SingleInput)"
                        Items="@(Input)" />
                  </Target>
                </Project>
                """;
            using var projectCollection = new ProjectCollection();
            projectCollection.RemoveAllToolsets();
            projectCollection.AddToolset(new Toolset("DiskFree", GetInMemoryPath("tools"), projectCollection, msbuildOverrideTasksPath: null));
            projectCollection.DefaultToolsVersion = "DiskFree";
            ProjectInstance projectInstance = CreateProjectInstance(project, projectPath, projectCollection, "DiskFree");
            BuildRequestData request = new(projectInstance, ["Build"]);
            env.SetEnvironmentVariable("DOTNET_HOST_PATH", null);
            env.WithTransientTestState(new ThrowingFileSystemScope());

            (BuildResult result, Precompute.Graph graph, _) = Build(request);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            projectInstance.TaskRegistry.UseLoadFreeResolution.ShouldBeTrue();
            ((ITranslatable)graph).Translate(TranslationHelpers.GetWriteTranslator());
            Precompute.Graph copy = Precompute.Graph.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());
            Precompute.Node node = copy.Nodes.ShouldHaveSingleItem();
            Precompute.Configuration configuration = copy.Configurations.Single(candidate => candidate.Id == node.ConfigurationId);
            configuration.Hash.ShouldBe(graph.Configurations.ShouldHaveSingleItem().Hash);

            ExecuteCapturedTask(
                node,
                node.Tasks.ShouldHaveSingleItem(),
                configuration,
                projectInstance);

            execution.StringValue.ShouldBe("hello");
            execution.IntValue.ShouldBe(42);
            execution.BoolValue.ShouldBeTrue();
            execution.StringValues.ShouldBe(["alpha", "beta"]);
            execution.IntValues.ShouldBe([1, 2]);
            execution.Item.ItemSpec.ShouldBe("single.cs");
            execution.Item.GetMetadata("Kind").ShouldBe("Single");
            execution.Items.Select(item => item.ItemSpec).ShouldBe(["first.cs", "second.cs"]);
            execution.Items.Select(item => item.GetMetadata("Kind")).ShouldBe(["First", "Second"]);
        }

        [Fact]
        public void InternalPrecomputeRequestBuildsXmlProjectAndPopulatesSameGraph()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFile input = env.CreateFile("input.txt", "input");
            TransientTestFile output = env.CreateFile("output.txt", "output");
            File.SetLastWriteTimeUtc(input.Path, DateTime.UtcNow - TimeSpan.FromMinutes(2));
            File.SetLastWriteTimeUtc(output.Path, DateTime.UtcNow);
            string missingTaskAssembly = Path.Combine(Path.GetDirectoryName(input.Path), "generated-tasks.dll");
            string precomputeTaskAssembly = typeof(RegisteredEchoTestTask).Assembly.Location;
            string project = $"""
                <Project DefaultTargets="Build">
                  <PropertyGroup>
                    <EscapedValue>one%3Btwo</EscapedValue>
                    <ItemExpression>@(InputItem)</ItemExpression>
                  </PropertyGroup>
                  <ItemDefinitionGroup>
                    <InputItem>
                      <DefinitionKind>Default</DefinitionKind>
                    </InputItem>
                  </ItemDefinitionGroup>
                  <ItemGroup>
                    <InputItem Include="source.cs">
                      <Kind>Source</Kind>
                    </InputItem>
                  </ItemGroup>
                  <UsingTask TaskName="{typeof(RegisteredEchoTestTask).FullName}" AssemblyFile="{precomputeTaskAssembly}" DefaultPhase="Precompute" />
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{missingTaskAssembly}" DefaultPhase="Compute" />
                  <Target Name="PrecomputeOnly" Inputs="ignored.in" Outputs="ignored.out">
                    <Message MSBuildPhase="Precompute" Text="precompute-only" Importance="high" />
                  </Target>
                  <Target Name="Build" DependsOnTargets="PrecomputeOnly" Inputs="input.txt" Outputs="output.txt">
                    <RegisteredEchoTestTask Input="hello">
                      <Output TaskParameter="Result" PropertyName="EchoResult" />
                    </RegisteredEchoTestTask>
                    <GeneratedTask Scalar="$(EchoResult)" Escaped="$(EscapedValue)" Items="$(ItemExpression)" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("test.proj", project);
            BuildRequestData request = CreateRequest(projectFile.Path);

            (BuildResult result, Precompute.Graph graph, MockLogger logger) = Build(request);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            logger.AssertLogContains("RegisteredEchoTestTask ran: hello!");
            logger.AssertLogContains("precompute-only");

            Precompute.Configuration configuration = graph.Configurations.ShouldHaveSingleItem();
            configuration.ProjectFullPath.ShouldBe(projectFile.Path);
            configuration.ItemDefinitions.ShouldHaveSingleItem().ItemType.ShouldBe("InputItem");

            Precompute.Node node = graph.Nodes.ShouldHaveSingleItem();
            node.TargetName.ShouldBe("Build");
            node.Location.File.ShouldBe(projectFile.Path);
            node.Location.Line.ShouldBeGreaterThan(0);
            node.Inputs.ShouldBe([input.Path]);
            node.Outputs.ShouldBe([output.Path]);

            Precompute.TaskInvocation task = node.Tasks.ShouldHaveSingleItem();
            task.Name.ShouldBe("GeneratedTask");
            task.RegisteredName.ShouldBe("GeneratedTask");
            task.TaskFactory.ShouldBe(TaskRegistry.RegisteredTaskRecord.AssemblyTaskFactory);
            task.AssemblyFile.ShouldBe(missingTaskAssembly);
            task.Location.File.ShouldBe(projectFile.Path);
            task.Location.Line.ShouldBeGreaterThan(node.Location.Line);
            File.Exists(missingTaskAssembly).ShouldBeFalse();
            GetScalarParameterValue(graph, node, "Scalar").ShouldBe("hello!");
            GetItemParameterValues(graph, node, "Scalar").ShouldHaveSingleItem().ItemSpec.ShouldBe("hello!");
            GetScalarParameterValue(graph, node, "Escaped").ShouldBe("one;two");
            Precompute.Item capturedItem = GetCapturedItems(task.Parameters["Items"]).ShouldHaveSingleItem();
            capturedItem.ItemSpecEscaped.ShouldBe(EscapingUtilities.Escape("source.cs"));
            capturedItem.ItemDefinitionIds.ShouldBe([configuration.ItemDefinitions.ShouldHaveSingleItem().Id]);
            capturedItem.GetMetadata(configuration, "Kind").ShouldBe("Source");
            capturedItem.GetMetadata(configuration, "DefinitionKind").ShouldBe("Default");

            ((ITranslatable)graph).Translate(TranslationHelpers.GetWriteTranslator());
            Precompute.Graph copy = Precompute.Graph.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());
            Precompute.Configuration copiedConfiguration = copy.Configurations.ShouldHaveSingleItem();
            copiedConfiguration.ProjectFullPath.ShouldBe(projectFile.Path);
            Precompute.Node copiedNode = copy.Nodes.ShouldHaveSingleItem();
            copiedNode.Inputs.ShouldBe([input.Path]);
            copiedNode.Location.File.ShouldBe(projectFile.Path);
            Precompute.TaskInvocation copiedTask = copiedNode.Tasks.ShouldHaveSingleItem();
            GetScalarParameterValue(copy, copiedNode, "Scalar").ShouldBe("hello!");
            GetCapturedItems(copiedTask.Parameters["Items"]).ShouldHaveSingleItem().GetMetadata(copiedConfiguration, "Kind").ShouldBe("Source");
            GetCapturedItems(copiedTask.Parameters["Items"]).ShouldHaveSingleItem().GetMetadata(copiedConfiguration, "DefinitionKind").ShouldBe("Default");
        }

        [Fact]
        public void SegmentedParametersPreserveScalarAndItemSemantics()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
                <Project DefaultTargets="Build">
                  <ItemGroup>
                    <Input Include="one"><Kind>first</Kind></Input>
                    <Input Include="two"><Kind>second</Kind></Input>
                  </ItemGroup>
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <GeneratedTask Mixed="literal;@(Input)" EmptyPrefix="@(Empty);@(Input)" Embedded="prefix@(Input)" Separated="@(Input, ',')" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("segmented-parameters.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            Precompute.Node node = graph.Nodes.ShouldHaveSingleItem();

            GetScalarParameterValue(graph, node, "Mixed").ShouldBe("literal;one;two");
            List<ProjectItemInstance.TaskItem> mixedItems = GetItemParameterValues(graph, node, "Mixed");
            mixedItems.Select(item => item.ItemSpec).ShouldBe(["literal", "one", "two"]);
            mixedItems[1].GetMetadata("Kind").ShouldBe("first");

            GetScalarParameterValue(graph, node, "EmptyPrefix").ShouldBe(";one;two");
            GetItemParameterValues(graph, node, "EmptyPrefix").Select(item => item.ItemSpec).ShouldBe(["one", "two"]);

            GetScalarParameterValue(graph, node, "Embedded").ShouldBe("prefixone;two");
            Should.Throw<InvalidProjectFileException>(() => GetItemParameterValues(graph, node, "Embedded")).Message.ShouldContain("prefix@(Input)");

            GetScalarParameterValue(graph, node, "Separated").ShouldBe("one,two");
            GetItemParameterValues(graph, node, "Separated").ShouldHaveSingleItem().ItemSpec.ShouldBe("one,two");
        }

        [Fact]
        public void TargetBatchesCreateDistinctNodes()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string testRoot = env.DefaultTestDirectory.Path;
            string firstInput = Path.Combine(testRoot, "first.in");
            string secondInput = Path.Combine(testRoot, "second.in");
            string firstOutput = Path.Combine(testRoot, "first.out");
            string secondOutput = Path.Combine(testRoot, "second.out");
            string missingTaskAssembly = Path.Combine(testRoot, "generated-tasks.dll");
            string project = $"""
                <Project DefaultTargets="Build">
                  <ItemGroup>
                    <Input Include="{firstInput}">
                      <OutPath>{firstOutput}</OutPath>
                    </Input>
                    <Input Include="{secondInput}">
                      <OutPath>{secondOutput}</OutPath>
                    </Input>
                  </ItemGroup>
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{missingTaskAssembly}" DefaultPhase="Compute" />
                  <Target Name="Build" Inputs="@(Input)" Outputs="%(Input.OutPath)">
                    <GeneratedTask Value="%(Input.Identity)" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("batched.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            graph.Nodes.Count.ShouldBe(2);
            graph.Nodes.Select(node => node.TargetBatchIndex).ShouldBe([0, 1]);
            graph.Nodes.Select(node => node.Inputs.ShouldHaveSingleItem()).ShouldBe([firstInput, secondInput]);
            graph.Nodes.Select(node => node.Outputs.ShouldHaveSingleItem()).ShouldBe([firstOutput, secondOutput]);
            graph.Nodes.Select(node => GetScalarParameterValue(graph, node, "Value")).ShouldBe([firstInput, secondInput]);
        }

        [Fact]
        public void ItemDefinitionChainsUseConfigurationLocalIds()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
            <Project DefaultTargets="Build">
              <ItemDefinitionGroup>
                <A><Shared>A</Shared><AOnly>A value</AOnly></A>
                <B><Shared>B</Shared><BOnly>B value</BOnly></B>
              </ItemDefinitionGroup>
              <ItemGroup>
                <A Include="source.cs" />
                <B Include="@(A)" />
              </ItemGroup>
              <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
              <Target Name="Build">
                <GeneratedTask Items="@(B)" />
              </Target>
            </Project>
            """;
            TransientTestFile projectFile = env.CreateFile("item-definitions.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            Precompute.Configuration configuration = graph.Configurations.ShouldHaveSingleItem();
            Precompute.Item item = GetCapturedItems(graph.Nodes.ShouldHaveSingleItem().Tasks.ShouldHaveSingleItem().Parameters["Items"]).ShouldHaveSingleItem();
            item.ItemDefinitionIds.Select(id => configuration.ItemDefinitions[id].ItemType).ShouldBe(["A", "A", "B"]);
            item.GetMetadata(configuration, "Shared").ShouldBe("A");
            item.GetMetadata(configuration, "AOnly").ShouldBe("A value");
            item.GetMetadata(configuration, "BOnly").ShouldBe("B value");
        }

        [Fact]
        public void FalseComputeTaskConditionDoesNotCreateNode()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build" Inputs="input.txt" Outputs="output.txt">
                    <GeneratedTask Condition="'1' == '2'" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("condition.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            graph.Nodes.ShouldBeEmpty();
            graph.Configurations.ShouldBeEmpty();
        }

        [Fact]
        public void FailedPrecomputeTaskDoesNotAddCurrentNode()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build" Inputs="input.txt" Outputs="output.txt">
                    <Error MSBuildPhase="Precompute" Text="precompute failed" />
                    <GeneratedTask />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("failure.proj", project);

            (BuildResult result, Precompute.Graph graph, MockLogger logger) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Failure);
            logger.AssertLogContains("precompute failed");
            graph.Nodes.ShouldBeEmpty();
        }

        [Theory]
        [InlineData("CallTarget")]
        [InlineData("Microsoft.Build.Tasks.CallTarget")]
        public void CallTargetNamesRunDuringPrecompute(string taskName)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <{taskName} Targets="Child" />
                  </Target>
                  <Target Name="Child">
                    <GeneratedTask Value="child" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("calltarget.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            Precompute.Node node = graph.Nodes.ShouldHaveSingleItem();
            node.TargetName.ShouldBe("Child");
            GetScalarParameterValue(graph, node, "Value").ShouldBe("child");
        }

        [Fact]
        public void MSBuildTaskSharesGraphAcrossProjectConfigurations()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string missingTaskAssembly = Path.Combine(env.DefaultTestDirectory.Path, "generated.dll");
            TransientTestFile childProjectFile = env.CreateFile("child.proj", $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{missingTaskAssembly}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <GeneratedTask Value="child" />
                  </Target>
                </Project>
                """);
            TransientTestFile parentProjectFile = env.CreateFile("parent.proj", $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{missingTaskAssembly}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <MSBuild Projects="{childProjectFile.Path}" Targets="Build" />
                    <GeneratedTask Value="parent" />
                  </Target>
                </Project>
                """);

            (BuildResult result, Precompute.Graph graph, _) = Build(parentProjectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            graph.Configurations.Select(configuration => configuration.ProjectFullPath).ShouldBe([childProjectFile.Path, parentProjectFile.Path], ignoreOrder: true);
            graph.Nodes.Select(node => GetScalarParameterValue(graph, node, "Value")).ShouldBe(["child", "parent"]);
        }

        [Fact]
        public void OneGraphCanCollectMultipleRootConfigurationsInABuildSession()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string taskAssembly = Path.Combine(env.DefaultTestDirectory.Path, "generated.dll");
            TransientTestFile project = env.CreateFile("configurations.proj", $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{taskAssembly}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <GeneratedTask Value="$(Flavor)" />
                  </Target>
                </Project>
                """);
            var parameters = CreateBuildParameters(logger: null);

            using var manager = new BuildManager();
            manager.BeginBuild(parameters);
            try
            {
                manager.BuildRequest(CreateRequest(project.Path, globalProperties: new Dictionary<string, string> { ["Flavor"] = "first" })).OverallResult.ShouldBe(BuildResultCode.Success);
                manager.BuildRequest(CreateRequest(project.Path, globalProperties: new Dictionary<string, string> { ["Flavor"] = "second" })).OverallResult.ShouldBe(BuildResultCode.Success);
            }
            finally
            {
                manager.EndBuild();
            }

            Precompute.Graph graph = manager.PrecomputeGraph;
            graph.Configurations.Count.ShouldBe(2);
            graph.Configurations.Select(configuration => configuration.GlobalProperties["Flavor"]).ShouldBe(["first", "second"]);
            graph.Configurations.Select(configuration => configuration.Hash).Distinct().Count().ShouldBe(2);
            graph.Configurations.ShouldAllBe(configuration => configuration.Hash.Length == 64);
            graph.Nodes.Select(node => GetScalarParameterValue(graph, node, "Value")).ShouldBe(["first", "second"]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PrecomputePreservesEmptyInputAndOutputSkipBehavior(bool inputsEvaluateToEmpty)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string inputs = inputsEvaluateToEmpty ? "@(Input)" : "input.txt";
            string outputs = inputsEvaluateToEmpty ? "output.txt" : "@(Output)";
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build" Inputs="{inputs}" Outputs="{outputs}">
                    <GeneratedTask />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("empty-input-output.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            graph.Nodes.ShouldBeEmpty();
        }

        [Theory]
        [InlineData("""<GeneratedTask><Output TaskParameter="Value" PropertyName="P" /></GeneratedTask>""", "MSBPC0006")]
        [InlineData("""<GeneratedTask ContinueOnError="true" />""", "MSBPC0011")]
        [InlineData("""<GeneratedTask /><OnError ExecuteTargets="Other" />""", "MSBPC0012")]
        [InlineData("""<CallTarget MSBuildPhase="Compute" Targets="Other" />""", "MSBPC0009")]
        [InlineData("""<MSBuild MSBuildPhase="Compute" Projects="child.proj" />""", "MSBPC0009")]
        public void InvalidComputeTaskShapeFails(string taskXml, string errorCode)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    {taskXml}
                  </Target>
                  <Target Name="Other" />
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("invalid-shape.proj", project);

            (BuildResult result, _, MockLogger logger) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Failure);
            logger.FullLog.ShouldContain(errorCode);
        }

        [Theory]
        [InlineData(null, null, "MSBPC0002")]
        [InlineData("Unexpected", null, "MSBPC0001")]
        [InlineData("Compute", "TaskHostFactory", "MSBPC0005")]
        [InlineData("Compute", "CodeTaskFactory", "MSBPC0005")]
        public void InvalidComputeTaskRegistrationFails(string defaultPhase, string taskFactory, string errorCode)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string defaultPhaseAttribute = defaultPhase == null ? string.Empty : $""" DefaultPhase="{defaultPhase}" """;
            string taskFactoryAttribute = taskFactory == null ? string.Empty : $""" TaskFactory="{taskFactory}" """;
            string taskBody = string.Equals(taskFactory, "CodeTaskFactory", StringComparison.Ordinal) ? "<Task>public class Placeholder { }</Task>" : string.Empty;
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}"{defaultPhaseAttribute}{taskFactoryAttribute}>
                    {taskBody}
                  </UsingTask>
                  <Target Name="Build">
                    <GeneratedTask />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("invalid-registration.proj", project);

            (BuildResult result, _, MockLogger logger) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Failure);
            logger.FullLog.ShouldContain(errorCode);
        }

        [Theory]
        [InlineData(2, false)]
        [InlineData(1, true)]
        public void PrecomputeRequestRequiresTheInProcNode(int maxNodeCount, bool disableInProcNode)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFile projectFile = env.CreateFile("multinode.proj", """
                <Project DefaultTargets="Build">
                  <Target Name="Build" />
                </Project>
                """);
            var request = CreateRequest(projectFile.Path);

            using var manager = new BuildManager();

            Should.Throw<InvalidOperationException>(() => manager.Build(
                new BuildParameters
                {
                    DisableInProcNode = disableInProcNode,
                    MaxNodeCount = maxNodeCount,
                    Precompute = true,
                },
                request)).Message.ShouldContain("MSBPC0010");
        }

        [Theory]
        [InlineData("MSBuild")]
        [InlineData("Microsoft.Build.Tasks.MSBuild")]
        [InlineData("CallTarget")]
        [InlineData("Microsoft.Build.Tasks.CallTarget")]
        public void IntrinsicNameCanBeOverriddenByComputeRegistration(string taskName)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string taskAssembly = Path.Combine(env.DefaultTestDirectory.Path, "generated.dll");
            string project = $"""
                <Project DefaultTargets="Build">
                  <UsingTask TaskName="{taskName}" AssemblyFile="{taskAssembly}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <{taskName} Value="custom" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("intrinsic-override.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            Precompute.Node node = graph.Nodes.ShouldHaveSingleItem();
            Precompute.TaskInvocation task = node.Tasks.ShouldHaveSingleItem();
            task.Name.ShouldBe(taskName);
            task.AssemblyFile.ShouldBe(taskAssembly);
            GetScalarParameterValue(graph, node, "Value").ShouldBe("custom");
        }

        [Fact]
        public void TaskBatchesCreateDistinctInvocationsInOneNode()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string project = $"""
                <Project DefaultTargets="Build">
                  <ItemGroup>
                    <TaskBatch Include="first" />
                    <TaskBatch Include="second" />
                  </ItemGroup>
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="Build">
                    <GeneratedTask Value="%(TaskBatch.Identity)" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("task-batched.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            Precompute.Node node = graph.Nodes.ShouldHaveSingleItem();
            node.Tasks.Count.ShouldBe(2);
            node.Tasks.Select(task => GetScalarParameterValue(graph, node, task, "Value")).ShouldBe(["first", "second"]);
        }

        [Fact]
        public void DuplicateOutputProducersFailFinalValidation()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string output = Path.Combine(env.DefaultTestDirectory.Path, "shared.out");
            string project = $"""
                <Project DefaultTargets="Second">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="First" Outputs="{output}">
                    <GeneratedTask Value="first" />
                  </Target>
                  <Target Name="Second" DependsOnTargets="First" Outputs="{output}">
                    <GeneratedTask Value="second" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("duplicate.proj", project);

            var logger = new MockLogger(_output);
            using var manager = new BuildManager();
            manager.BeginBuild(CreateBuildParameters(logger));
            BuildResult result = manager.BuildRequest(CreateRequest(projectFile.Path, "Second"));
            InvalidProjectFileException exception = Should.Throw<InvalidProjectFileException>(() => manager.EndBuild());

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            manager.PrecomputeGraph.Nodes.Count.ShouldBe(2);
            exception.Message.ShouldContain("Each output must have exactly one producer");
            logger.FullLog.ShouldContain("MSBPC0007");
        }

        [Fact]
        public void NestedOutputPathsAreAllowed()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            string outputRoot = Path.Combine(env.DefaultTestDirectory.Path, "out");
            string nestedOutput = Path.Combine(outputRoot, "nested", "file.txt");
            string project = $"""
                <Project DefaultTargets="Second">
                  <UsingTask TaskName="GeneratedTask" AssemblyFile="{Path.Combine(env.DefaultTestDirectory.Path, "generated.dll")}" DefaultPhase="Compute" />
                  <Target Name="First" Outputs="{outputRoot}">
                    <GeneratedTask Value="first" />
                  </Target>
                  <Target Name="Second" DependsOnTargets="First" Outputs="{nestedOutput}">
                    <GeneratedTask Value="second" />
                  </Target>
                </Project>
                """;
            TransientTestFile projectFile = env.CreateFile("nested-outputs.proj", project);

            (BuildResult result, Precompute.Graph graph, _) = Build(projectFile.Path, "Second");

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            graph.Nodes.Count.ShouldBe(2);
        }

        private static string GetInMemoryPath(string fileName) =>
            Path.Combine(
                NativeMethodsShared.IsWindows ? @"C:\in-memory-precompute" : "/in-memory-precompute",
                fileName);

        private static ProjectInstance CreateProjectInstance(
            string project,
            string projectPath,
            ProjectCollection projectCollection,
            string toolsVersion)
        {
            using var reader = XmlReader.Create(new StringReader(project));
            ProjectRootElement projectRoot = ProjectRootElement.Create(reader, projectCollection);
            projectRoot.FullPath = projectPath;
            var evaluatedProject = new Project(
                projectRoot,
                globalProperties: null,
                toolsVersion: toolsVersion,
                projectCollection: projectCollection);
            return evaluatedProject.CreateProjectInstance();
        }

        private void ExecuteCapturedTask(
            Precompute.Node node,
            Precompute.TaskInvocation invocation,
            Precompute.Configuration configuration,
            ProjectInstance project)
        {
            var componentHost = new MockHost(new BuildParameters());
            using var executionHost = new TaskExecutionHost(componentHost);
            var targetLoggingContext = new TargetLoggingContext(
                componentHost,
                new BuildEventContext(1, 1, BuildEventContext.InvalidProjectContextId, 1));
            var buildEngine = new MockEngine(_output);

            executionHost.InitializeForTask(
                buildEngine,
                targetLoggingContext,
                project,
                invocation.Name,
                invocation.Location,
                taskHost: null,
                continueOnError: false,
                projectFile: configuration.ProjectFullPath,
#if FEATURE_APPDOMAIN
                appDomainSetup: null,
#endif
                hostServices: null,
                isOutOfProc: false,
                cancellationToken: CancellationToken.None,
                taskEnvironment: TaskEnvironmentHelper.CreateForTest());

            (TaskRequirements? requirements, _) = executionHost.FindTask(TaskHostParameters.Empty);
            requirements.ShouldNotBeNull();

            ProjectTaskInstance taskInstance = project.Targets[node.TargetName].Tasks.ShouldHaveSingleItem();
            TaskLoggingContext taskLoggingContext = targetLoggingContext.LogTaskBatchStarted(
                configuration.ProjectFullPath,
                taskInstance,
                taskAssemblyLocation: null);
            var bucket = new ItemBucket(
                FrozenSet<string>.Empty,
                new Dictionary<string, string>(),
                new Lookup(new ItemDictionary<ProjectItemInstance>(), new PropertyDictionary<ProjectPropertyInstance>()),
                bucketSequenceNumber: 0);
            bucket.Initialize(targetLoggingContext);

            try
            {
                executionHost.InitializeForBatch(taskLoggingContext, bucket, TaskHostParameters.Empty, scheduledNodeId: 1).ShouldBeTrue();
                executionHost.SetTaskParameters(
                    invocation.Parameters.Select(parameter => new KeyValuePair<string, (IntermediateExpansion, ElementLocation)>(
                        parameter.Key,
                        (parameter.Value.Materialize(configuration), parameter.Value.Location)))).ShouldBeTrue();
                executionHost.Execute().ShouldBeTrue();
            }
            finally
            {
                executionHost.CleanupForBatch();
                executionHost.CleanupForTask();
            }
        }

        private (BuildResult Result, Precompute.Graph Graph, MockLogger Logger) Build(string projectPath, string target = "Build")
        {
            var logger = new MockLogger(_output);
            BuildRequestData request = CreateRequest(projectPath, target);
            return Build(request, logger);
        }

        private (BuildResult Result, Precompute.Graph Graph, MockLogger Logger) Build(BuildRequestData request, MockLogger logger = null)
        {
            logger ??= new MockLogger(_output);
            using var manager = new BuildManager();
            BuildResult result = manager.Build(CreateBuildParameters(logger), request);
            return (result, manager.PrecomputeGraph, logger);
        }

        private static string GetScalarParameterValue(Precompute.Graph graph, Precompute.Node node, string parameterName)
            => GetScalarParameterValue(graph, node, node.Tasks.ShouldHaveSingleItem(), parameterName);

        private static string GetScalarParameterValue(Precompute.Graph graph, Precompute.Node node, Precompute.TaskInvocation task, string parameterName)
            => EscapingUtilities.UnescapeAll(
                new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                    new PropertyDictionary<ProjectPropertyInstance>(),
                    FileSystems.Default).ExpandIntoStringLeaveEscaped(GetIntermediateExpansion(graph, node, task, parameterName)));

        private static List<ProjectItemInstance.TaskItem> GetItemParameterValues(Precompute.Graph graph, Precompute.Node node, string parameterName)
            => new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                new PropertyDictionary<ProjectPropertyInstance>(),
                FileSystems.Default).ExpandIntoTaskItemsLeaveEscaped(GetIntermediateExpansion(graph, node, parameterName)).ToList();

        private static IntermediateExpansion GetIntermediateExpansion(Precompute.Graph graph, Precompute.Node node, string parameterName)
            => GetIntermediateExpansion(graph, node, node.Tasks.ShouldHaveSingleItem(), parameterName);

        private static IntermediateExpansion GetIntermediateExpansion(Precompute.Graph graph, Precompute.Node node, Precompute.TaskInvocation task, string parameterName)
            => task.Parameters[parameterName].Materialize(
                graph.Configurations.Single(configuration => configuration.Id == node.ConfigurationId));

        private static List<Precompute.Item> GetCapturedItems(Precompute.TaskParameter value) =>
            value.Items.ToList();

        private static BuildParameters CreateBuildParameters(MockLogger logger) =>
            new()
            {
                EnableNodeReuse = false,
                Loggers = logger == null ? null : [logger],
                MaxNodeCount = 1,
                Precompute = true,
                ShutdownInProcNodeOnBuildFinish = true,
            };

        private static BuildRequestData CreateRequest(string projectPath, string target = "Build", IDictionary<string, string> globalProperties = null) =>
            new(projectPath, globalProperties ?? new Dictionary<string, string>(), toolsVersion: null, targetsToBuild: [target], hostServices: null);

        private sealed class MockTaskExecution
        {
            internal string StringValue { get; set; }
            internal int IntValue { get; set; }
            internal bool BoolValue { get; set; }
            internal string[] StringValues { get; set; }
            internal int[] IntValues { get; set; }
            internal ITaskItem Item { get; set; }
            internal ITaskItem[] Items { get; set; }
        }

        private sealed class MockTask : Microsoft.Build.Utilities.Task
        {
            private readonly MockTaskExecution _execution;

            internal MockTask(MockTaskExecution execution)
            {
                _execution = execution;
            }

            public string StringValue { get; set; }
            public int IntValue { get; set; }
            public bool BoolValue { get; set; }
            public string[] StringValues { get; set; }
            public int[] IntValues { get; set; }
            public ITaskItem Item { get; set; }
            public ITaskItem[] Items { get; set; }

            public override bool Execute()
            {
                _execution.StringValue = StringValue;
                _execution.IntValue = IntValue;
                _execution.BoolValue = BoolValue;
                _execution.StringValues = StringValues;
                _execution.IntValues = IntValues;
                _execution.Item = Item;
                _execution.Items = Items;
                return true;
            }
        }

        private sealed class ThrowingFileSystemScope : TransientTestState, IFileSystem
        {
            private readonly IFileSystem _originalFileSystem = FileSystems.Default;
            private readonly FileMatcher _originalFileMatcher = FileMatcher.Default;

            internal ThrowingFileSystemScope()
            {
                FileSystems.Default = this;
                FileMatcher.Default = new FileMatcher(this, fileEntryExpansionCache: null);
            }

            public override void Revert()
            {
                FileMatcher.Default = _originalFileMatcher;
                FileSystems.Default = _originalFileSystem;
            }

            private static InvalidOperationException FileSystemAccess(string operation, string path) =>
                new($"Unexpected filesystem access through MSBuild's filesystem abstraction: {operation}('{path}').");

            public TextReader ReadFile(string path) => throw FileSystemAccess(nameof(ReadFile), path);
            public Stream GetFileStream(string path, FileMode mode, FileAccess access, FileShare share) => throw FileSystemAccess(nameof(GetFileStream), path);
            public string ReadFileAllText(string path) => throw FileSystemAccess(nameof(ReadFileAllText), path);
            public byte[] ReadFileAllBytes(string path) => throw FileSystemAccess(nameof(ReadFileAllBytes), path);
            public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) => throw FileSystemAccess(nameof(EnumerateFiles), path);
            public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) => throw FileSystemAccess(nameof(EnumerateDirectories), path);
            public IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) => throw FileSystemAccess(nameof(EnumerateFileSystemEntries), path);
            public FileAttributes GetAttributes(string path) => throw FileSystemAccess(nameof(GetAttributes), path);
            public DateTime GetLastWriteTimeUtc(string path) => throw FileSystemAccess(nameof(GetLastWriteTimeUtc), path);
            public bool DirectoryExists(string path) => throw FileSystemAccess(nameof(DirectoryExists), path);
            public bool FileExists(string path) => throw FileSystemAccess(nameof(FileExists), path);
            public bool FileOrDirectoryExists(string path) => throw FileSystemAccess(nameof(FileOrDirectoryExists), path);
        }
    }
}
