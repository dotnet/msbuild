// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;
using static Microsoft.Build.Graph.UnitTests.GraphTestingUtilities;

#nullable disable

namespace Microsoft.Build.Graph.UnitTests
{
    /// <summary>
    /// Tests verifying that the ProjectReferenceTargets protocol defined in
    /// Microsoft.Common.CurrentVersion.targets, Microsoft.Common.CrossTargeting.targets,
    /// and Microsoft.Managed.After.targets correctly propagates targets through the graph.
    ///
    /// These tests import the real targets files via $(MSBuildToolsPath) so the assertions
    /// run against the production protocol, not a copy-pasted snapshot. Changes to the
    /// real ProjectReferenceTargets sections in those files will exercise these tests directly.
    /// </summary>
    public class ProjectReferenceTargetsProtocolTests : IDisposable
    {
        private readonly TestEnvironment _env;
        private readonly ITestOutputHelper _output;

        /// <summary>
        /// Microsoft.Common.CrossTargeting.targets unconditionally imports $(NuGetRestoreTargets),
        /// which defaults to $(MSBuildToolsPath)\NuGet.targets — a file not present in the
        /// unit-test bin directory. The cross-targeting tests override the property to point at
        /// this empty stub so the import resolves to a no-op. (Microsoft.Common.CurrentVersion.targets
        /// guards its NuGet import with Exists(), so the non-cross-targeting tests don't need this.)
        /// </summary>
        private readonly TransientTestFile _emptyNuGetTargets;

        public ProjectReferenceTargetsProtocolTests(ITestOutputHelper output)
        {
            _output = output;
            _env = TestEnvironment.Create(output);
            _emptyNuGetTargets = _env.CreateFile("NuGet.targets", "<Project/>");
        }

        /// <summary>
        /// Synthetic project content for a non-managed, non-cross-targeting project that imports
        /// Microsoft.Common.targets (which in turn imports Microsoft.Common.CurrentVersion.targets).
        /// This gives the test the real core Build/Clean/Rebuild ProjectReferenceTargets protocol.
        /// </summary>
        private const string CommonImports = """
            <PropertyGroup>
              <Configuration>Debug</Configuration>
              <Platform>AnyCPU</Platform>
              <OutputPath>bin\Debug\</OutputPath>
            </PropertyGroup>
            <Import Project="$(MSBuildToolsPath)\Microsoft.Common.targets" />
            """;

        /// <summary>
        /// Synthetic project content for a managed project. Imports Microsoft.Common.targets plus
        /// Microsoft.Managed.After.targets (which adds the managed-specific Publish / DeployOnBuild
        /// extensions). Mirrors the shape of a real C#/VB project's import chain for the purpose
        /// of these protocol tests, without pulling in the language-specific compile targets.
        /// </summary>
        private const string ManagedImports = """
            <PropertyGroup>
              <Configuration>Debug</Configuration>
              <Platform>AnyCPU</Platform>
              <OutputPath>bin\Debug\</OutputPath>
            </PropertyGroup>
            <Import Project="$(MSBuildToolsPath)\Microsoft.Common.targets" />
            <Import Project="$(MSBuildToolsPath)\Microsoft.Managed.After.targets" />
            """;

        /// <summary>
        /// Synthetic content for a multitargeting (cross-targeting) managed project. The same XML
        /// is evaluated multiple times by ProjectGraph: once for the outer build (no TargetFramework
        /// global property, IsCrossTargetingBuild=true) and once per inner build (TargetFramework
        /// set, IsCrossTargetingBuild=false). The conditional imports route each evaluation to
        /// the right targets file, matching the production SDK pattern.
        /// </summary>
        private const string MultitargetingManagedImports = """
            <PropertyGroup>
              <TargetFrameworks>net8.0;net9.0</TargetFrameworks>
              <InnerBuildProperty>TargetFramework</InnerBuildProperty>
              <InnerBuildPropertyValues>TargetFrameworks</InnerBuildPropertyValues>
              <Configuration>Debug</Configuration>
              <Platform>AnyCPU</Platform>
              <OutputPath>bin\Debug\</OutputPath>
              <IsCrossTargetingBuild Condition="'$(TargetFrameworks)' != '' and '$(TargetFramework)' == ''">true</IsCrossTargetingBuild>
            </PropertyGroup>
            <Import Project="$(MSBuildToolsPath)\Microsoft.Common.CrossTargeting.targets" Condition="'$(IsCrossTargetingBuild)' == 'true'" />
            <Import Project="$(MSBuildToolsPath)\Microsoft.Common.targets" Condition="'$(IsCrossTargetingBuild)' != 'true'" />
            <Import Project="$(MSBuildToolsPath)\Microsoft.Managed.After.targets" />
            """;

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public void IsolatedGraphBuildRemovesRuntimePropertiesForRidAgnosticReferences(bool enabled, bool outOfProc)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", enabled ? null : ChangeWaves.Wave18_15.ToString());
            ChangeWaves.ResetStateForTests();

            var folder = env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <BuildDependsOn>RecordBuild</BuildDependsOn>
                  </PropertyGroup>
                  <Target Name="RecordBuild">
                    <Message Text="LIB_BUILD RID=$(RuntimeIdentifier) SC=$(SelfContained)" Importance="high" />
                  </Target>
                </Project>
                """);
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup>
                    <BuildingProject>true</BuildingProject>
                    <TargetFrameworkMoniker />
                    <BuildDependsOn>ResolveProjectReferences</BuildDependsOn>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="lib.proj" />
                  </ItemGroup>
                </Project>
                """).Path;

            using var session = new Helpers.BuildManagerSession(env, new BuildParameters
            {
                DefaultToolsVersion = "Current",
                ProjectIsolationMode = ProjectIsolationMode.True,
                DisableInProcNode = outOfProc
            });
            GraphBuildResult result = session.BuildGraphSubmission(new GraphBuildRequestData(
                new ProjectGraphEntryPoint(app, new Dictionary<string, string>
                {
                    ["RuntimeIdentifier"] = "win-x64",
                    ["SelfContained"] = "true"
                }), ["Build"]));

            if (enabled)
            {
                result.OverallResult.ShouldBe(BuildResultCode.Success);
                session.Logger.AssertNoErrors();
                session.Logger.BuildMessageEvents.Count(message => message.Message == "LIB_BUILD RID= SC=").ShouldBe(1);
                result.ResultsByNode.Count.ShouldBe(2);
            }
            else
            {
                result.OverallResult.ShouldBe(BuildResultCode.Failure);
                session.Logger.Errors.ShouldContain(error => error.Message.StartsWith("MSB4252:", StringComparison.Ordinal));
            }
        }

        [Theory]
        [InlineData("", "", false, true)]
        [InlineData("", "SkipGetTargetFrameworkProperties=\"true\"", false, false)]
        [InlineData("", "SkipGetTargetFrameworkProperties=\"0\"", false, true)]
        [InlineData("", "SetTargetFramework=\"TargetFramework=net8.0\"", false, false)]
        [InlineData("<IsRidAgnostic>false</IsRidAgnostic>", "", false, false)]
        [InlineData("<IsRidAgnostic>no</IsRidAgnostic>", "", false, false)]
        [InlineData("", "SkipGetTargetFrameworkProperties=\"yes\"", false, false)]
        [InlineData("<RuntimeIdentifiers>win-x64</RuntimeIdentifiers>", "", false, false)]
        [InlineData("", "", true, true)]
        [InlineData("<IsRidAgnostic Condition=\"'$(TargetFramework)' == 'net9.0'\">false</IsRidAgnostic>", "", true, false)]
        public void RidAgnosticReferencePredictionRespectsMetadataAndInnerBuilds(string properties, string metadata, bool multitargeting, bool removesRuntimeProperties)
        {
            var folder = _env.CreateFolder(createFolder: true);
            string lib = folder.CreateFile("lib.proj", $"""
                <Project>
                  {(multitargeting ? MultitargetingManagedImports : CommonImports)}
                  <PropertyGroup>{properties}</PropertyGroup>
                </Project>
                """).Path;
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup><ProjectReference Include="lib.proj" {metadata} /></ItemGroup>
                </Project>
                """).Path;

            var globals = new Dictionary<string, string>
            {
                ["RuntimeIdentifier"] = "win-x64",
                ["SelfContained"] = "true",
                ["NuGetRestoreTargets"] = _emptyNuGetTargets.Path
            };
            var collection = _env.CreateProjectCollection();
            ProjectGraph graph = new(new ProjectGraphOptions
            {
                EntryPoints = [new ProjectGraphEntryPoint(app, globals)],
                ProjectCollection = collection.Collection,
                PredictRidAgnosticReferences = true
            });

            foreach (ProjectGraphNode node in graph.ProjectNodes.Where(node => node.ProjectInstance.FullPath == lib))
            {
                node.ProjectInstance.GlobalProperties.ContainsKey("RuntimeIdentifier").ShouldBe(!removesRuntimeProperties);
                node.ProjectInstance.GlobalProperties.ContainsKey("SelfContained").ShouldBe(!removesRuntimeProperties);
            }

            graph.EntryPointNodes.Single().ProjectInstance.GlobalProperties["RuntimeIdentifier"].ShouldBe("win-x64");
            graph.ProjectNodes.Count.ShouldBe(multitargeting ? 4 : 2);

            ProjectGraph publicGraph = new(app, globals, collection.Collection);
            publicGraph.ProjectNodes.All(node => node.ProjectInstance.GlobalProperties.ContainsKey("RuntimeIdentifier")).ShouldBeTrue();
        }

        [Fact]
        public void RidAgnosticReferencePredictionPreservesMultipleEntryPoints()
        {
            var folder = _env.CreateFolder(createFolder: true);
            string lib = folder.CreateFile("lib.proj", $"<Project>{CommonImports}</Project>").Path;
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup><ProjectReference Include="lib.proj" /></ItemGroup>
                </Project>
                """).Path;
            var globals = new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" };
            ProjectGraph graph = new(new ProjectGraphOptions
            {
                EntryPoints = [new ProjectGraphEntryPoint(app, globals), new ProjectGraphEntryPoint(lib, globals)],
                ProjectCollection = _env.CreateProjectCollection().Collection,
                PredictRidAgnosticReferences = true
            });

            graph.ProjectNodes.Count.ShouldBe(2);
            graph.ProjectNodes.All(node => node.ProjectInstance.GlobalProperties["RuntimeIdentifier"] == "win-x64").ShouldBeTrue();
        }

        [Fact]
        public void RidAgnosticReferencePredictionDeclinesInnerBuildsThatEvaluateAsOuterBuilds()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", $"""
                <Project TreatAsLocalProperty="TargetFramework">
                  <PropertyGroup><TargetFramework /></PropertyGroup>
                  {MultitargetingManagedImports}
                </Project>
                """);
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup><ProjectReference Include="lib.proj" /></ItemGroup>
                </Project>
                """).Path;

            string Construct(bool predict)
            {
                try
                {
                    ProjectGraph graph = new(new ProjectGraphOptions
                    {
                        EntryPoints = [new ProjectGraphEntryPoint(app, new Dictionary<string, string>
                        {
                            ["RuntimeIdentifier"] = "win-x64",
                            ["NuGetRestoreTargets"] = _emptyNuGetTargets.Path
                        })],
                        ProjectCollection = _env.CreateProjectCollection().Collection,
                        PredictRidAgnosticReferences = predict
                    });
                    return string.Join(";", graph.ProjectNodes
                        .Select(node => $"{Path.GetFileName(node.ProjectInstance.FullPath)}:{node.ProjectInstance.GlobalProperties.ContainsKey("RuntimeIdentifier")}")
                        .OrderBy(node => node, StringComparer.Ordinal));
                }
                catch (Exception ex)
                {
                    return ex.GetType().FullName;
                }
            }

            Construct(predict: true).ShouldBe(Construct(predict: false));
        }

        [Fact]
        public void IsolatedGraphBuildKeepsRuntimePropertiesWhenBuildBypassesResolveProjectReferences()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup><BuildDependsOn>RecordBuild</BuildDependsOn></PropertyGroup>
                  <Target Name="RecordBuild">
                    <Message Text="LIB_BUILD RID=$(RuntimeIdentifier)" Importance="high" />
                  </Target>
                </Project>
                """);
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup><BuildDependsOn>BuildReferencesDirectly</BuildDependsOn></PropertyGroup>
                  <ItemGroup><ProjectReference Include="lib.proj" /></ItemGroup>
                  <Target Name="BuildReferencesDirectly">
                    <MSBuild Projects="@(ProjectReference)" Targets="Build" />
                  </Target>
                </Project>
                """).Path;

            using var session = new Helpers.BuildManagerSession(_env, new BuildParameters
            {
                DefaultToolsVersion = "Current",
                ProjectIsolationMode = ProjectIsolationMode.True
            });
            GraphBuildResult result = session.BuildGraphSubmission(new GraphBuildRequestData(
                new ProjectGraphEntryPoint(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" }),
                ["Build"]));

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            session.Logger.AssertNoErrors();
            session.Logger.BuildMessageEvents.Count(message => message.Message == "LIB_BUILD RID=win-x64").ShouldBe(1);
        }

        [Fact]
        public void IsolatedGraphBuildKeepsRuntimePropertiesWhenReferencesSkipTargetFrameworkNegotiation()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup><BuildDependsOn>RecordBuild</BuildDependsOn></PropertyGroup>
                  <Target Name="RecordBuild">
                    <Message Text="LIB_BUILD RID=$(RuntimeIdentifier)" Importance="high" />
                  </Target>
                </Project>
                """);
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup>
                    <BuildDependsOn>ResolveProjectReferences</BuildDependsOn>
                    <PrepareProjectReferencesDependsOn>AssignProjectConfiguration;_SplitProjectReferencesByFileExistence</PrepareProjectReferencesDependsOn>
                  </PropertyGroup>
                  <ItemGroup><ProjectReference Include="lib.proj" /></ItemGroup>
                </Project>
                """).Path;

            using var session = new Helpers.BuildManagerSession(_env, new BuildParameters
            {
                DefaultToolsVersion = "Current",
                ProjectIsolationMode = ProjectIsolationMode.True
            });
            GraphBuildResult result = session.BuildGraphSubmission(new GraphBuildRequestData(
                new ProjectGraphEntryPoint(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" }),
                ["Build"]));

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            session.Logger.AssertNoErrors();
            session.Logger.BuildMessageEvents.Count(message => message.Message == "LIB_BUILD RID=win-x64").ShouldBe(1);
        }

        [Fact]
        public void IsolatedGraphBuildKeepsRuntimePropertiesWhenRequesterRunsOtherTargets()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("leaf.proj", $"""
                <Project>
                  {CommonImports}
                  <PropertyGroup><BuildDependsOn>RecordBuild</BuildDependsOn></PropertyGroup>
                  <Target Name="RecordBuild">
                    <Message Text="LEAF_BUILD RID=$(RuntimeIdentifier)" Importance="high" />
                  </Target>
                </Project>
                """);
            folder.CreateFile("middle.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup>
                    <ProjectReference Include="leaf.proj" />
                    <ProjectReferenceTargets Include="Custom" Targets="Build" />
                  </ItemGroup>
                  <Target Name="Custom">
                    <MSBuild Projects="@(ProjectReference)" Targets="Build" />
                  </Target>
                </Project>
                """);
            string root = folder.CreateFile("root.proj", """
                <Project DefaultTargets="Walk">
                  <ItemGroup>
                    <ProjectReference Include="middle.proj" />
                    <ProjectReferenceTargets Include="Walk" Targets="Custom" />
                  </ItemGroup>
                  <Target Name="Walk">
                    <MSBuild Projects="@(ProjectReference)" Targets="Custom" />
                  </Target>
                </Project>
                """).Path;

            using var session = new Helpers.BuildManagerSession(_env, new BuildParameters
            {
                DefaultToolsVersion = "Current",
                ProjectIsolationMode = ProjectIsolationMode.True
            });
            GraphBuildResult result = session.BuildGraphSubmission(new GraphBuildRequestData(
                new ProjectGraphEntryPoint(root, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" }),
                []));

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            session.Logger.AssertNoErrors();
            session.Logger.BuildMessageEvents.Count(message => message.Message == "LEAF_BUILD RID=win-x64").ShouldBe(1);
        }

        [Theory]
        [InlineData("AfterTargets=\"Build\"", "<MSBuild Projects=\"@(ProjectReference)\" Targets=\"Build\" />", false)]
        [InlineData("BeforeTargets=\"Build\"", "<MSBuild Projects=\"@(ProjectReference)\" Targets=\"Build\" />", false)]
        [InlineData("AfterTargets=\"Build\" DependsOnTargets=\"BuildReferences\"", "", false)]
        [InlineData("AfterTargets=\"Build\"", "<CallTarget Targets=\"BuildReferences\" />", false)]
        [InlineData("AfterTargets=\"Build\" Condition=\"'$(BuildReferencesAfterBuild)' == 'true'\"", "<MSBuild Projects=\"@(ProjectReference)\" Targets=\"Build\" />", true)]
        [InlineData("AfterTargets=\"Build\"", "<Message Text=\"Built\" />", true)]
        public void RidAgnosticReferencePredictionDeclinesBuildHooksThatBuildProjects(string hookAttributes, string hookTasks, bool removesRuntimeProperties)
        {
            var folder = _env.CreateFolder(createFolder: true);
            string lib = folder.CreateFile("lib.proj", $"<Project>{CommonImports}</Project>").Path;
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup><ProjectReference Include="lib.proj" /></ItemGroup>
                  <Target Name="Hook" {hookAttributes}>{hookTasks}</Target>
                  <Target Name="BuildReferences">
                    <MSBuild Projects="@(ProjectReference)" Targets="Build" />
                  </Target>
                </Project>
                """).Path;

            ProjectGraph graph = new(new ProjectGraphOptions
            {
                EntryPoints = [new ProjectGraphEntryPoint(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" })],
                ProjectCollection = _env.CreateProjectCollection().Collection,
                PredictRidAgnosticReferences = true
            });

            graph.ProjectNodes.Single(node => node.ProjectInstance.FullPath == lib)
                .ProjectInstance.GlobalProperties.ContainsKey("RuntimeIdentifier").ShouldBe(!removesRuntimeProperties);
        }

        private static string RecordingLib(string properties = "", string imports = CommonImports) => $"""
            <Project>
              {imports}
              <PropertyGroup>
                <BuildDependsOn>RecordBuild</BuildDependsOn>
                {properties}
              </PropertyGroup>
              <Target Name="RecordBuild">
                <Message Text="LIB_BUILD RID=$(RuntimeIdentifier) TF=$(TargetFramework)" Importance="high" />
              </Target>
            </Project>
            """;

        private static string ResolvingApp(string metadata = "", string properties = "", string targets = "") => $"""
            <Project>
              {CommonImports}
              <PropertyGroup>
                <BuildingProject>true</BuildingProject>
                <TargetFrameworkMoniker />
                <BuildDependsOn>ResolveProjectReferences</BuildDependsOn>
                {properties}
              </PropertyGroup>
              <ItemGroup><ProjectReference Include="lib.proj" {metadata} /></ItemGroup>
              {targets}
            </Project>
            """;

        private (GraphBuildResult Result, MockLogger Logger) BuildIsolatedGraph(string entryPoint, Dictionary<string, string> globalProperties, ICollection<string> targets)
        {
            using var session = new Helpers.BuildManagerSession(_env, new BuildParameters
            {
                DefaultToolsVersion = "Current",
                ProjectIsolationMode = ProjectIsolationMode.True
            });
            GraphBuildResult result = session.BuildGraphSubmission(new GraphBuildRequestData(new ProjectGraphEntryPoint(entryPoint, globalProperties), targets));
            return (result, session.Logger);
        }

        [Fact]
        public void IsolatedGraphBuildHonorsSkipGetTargetFrameworkPropertiesAlias()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", RecordingLib());
            string app = folder.CreateFile("app.proj", ResolvingApp("SkipGetTargetFrameworkProperties=\"yes\"")).Path;

            var (result, logger) = BuildIsolatedGraph(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" }, ["Build"]);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            logger.AssertNoErrors();
            logger.BuildMessageEvents.Count(message => message.Message == "LIB_BUILD RID=win-x64 TF=").ShouldBe(1);
        }

        [Fact]
        public void IsolatedGraphBuildRemovesGlobalTargetFrameworkForRidAgnosticReferences()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", RecordingLib("<TargetFramework Condition=\"'$(TargetFramework)' == ''\">netlib</TargetFramework>"));
            string app = folder.CreateFile("app.proj", ResolvingApp()).Path;

            var (result, logger) = BuildIsolatedGraph(app, new Dictionary<string, string>
            {
                ["TargetFramework"] = "netapp",
                ["RuntimeIdentifier"] = "win-x64"
            }, ["Build"]);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            logger.AssertNoErrors();
            logger.BuildMessageEvents.Count(message => message.Message == "LIB_BUILD RID= TF=netlib").ShouldBe(1);
            result.ResultsByNode.Count.ShouldBe(2);
        }

        [Fact]
        public void IsolatedGraphBuildKeepsRuntimePropertiesWhenNegotiationIsConditionedOut()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("lib.proj", RecordingLib());
            string app = folder.CreateFile("app.proj", ResolvingApp(properties: """
                <BuildDependsOn>Negotiate;ResolveProjectReferences</BuildDependsOn>
                <PrepareProjectReferencesDependsOn>AssignProjectConfiguration;_SplitProjectReferencesByFileExistence</PrepareProjectReferencesDependsOn>
                """, targets: """
                <Target Name="Negotiate" Condition="false" DependsOnTargets="_GetProjectReferenceTargetFrameworkProperties" />
                """)).Path;

            var (result, logger) = BuildIsolatedGraph(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" }, ["Build"]);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            logger.AssertNoErrors();
            logger.BuildMessageEvents.Count(message => message.Message == "LIB_BUILD RID=win-x64 TF=").ShouldBe(1);
        }

        [Fact]
        public void RidAgnosticReferencePredictionRequiresCommonTargets()
        {
            var folder = _env.CreateFolder(createFolder: true);
            string lib = folder.CreateFile("lib.proj", $"<Project>{CommonImports}</Project>").Path;
            string app = folder.CreateFile("app.proj", """
                <Project DefaultTargets="Build">
                  <ItemGroup>
                    <ProjectReference Include="lib.proj" />
                    <ProjectReferenceTargets Include="Build" Targets="GetTargetFrameworks;Build" />
                  </ItemGroup>
                  <Target Name="Build" DependsOnTargets="ResolveProjectReferences" />
                  <Target Name="ResolveProjectReferences" DependsOnTargets="_GetProjectReferenceTargetFrameworkProperties">
                    <MSBuild Projects="@(ProjectReference)" Targets="Build" />
                  </Target>
                  <Target Name="_GetProjectReferenceTargetFrameworkProperties" />
                </Project>
                """).Path;

            ProjectGraph graph = new(new ProjectGraphOptions
            {
                EntryPoints = [new ProjectGraphEntryPoint(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" })],
                ProjectCollection = _env.CreateProjectCollection().Collection,
                PredictRidAgnosticReferences = true
            });

            graph.ProjectNodes.Single(node => node.ProjectInstance.FullPath == lib)
                .ProjectInstance.GlobalProperties.ContainsKey("RuntimeIdentifier").ShouldBeTrue();
        }

        [Fact]
        public void IsolatedGraphBuildKeepsRuntimePropertiesWhenRidlessReferenceFailsToEvaluate()
        {
            var folder = _env.CreateFolder(createFolder: true);
            folder.CreateFile("win-x64.props", "<Project />");
            folder.CreateFile("leaf.proj", $"""
                <Project>
                  <Import Project="$(RuntimeIdentifier).props" />
                  {CommonImports}
                  <PropertyGroup><BuildDependsOn>RecordBuild</BuildDependsOn></PropertyGroup>
                  <Target Name="RecordBuild">
                    <Message Text="LEAF_BUILD RID=$(RuntimeIdentifier)" Importance="high" />
                  </Target>
                </Project>
                """);
            folder.CreateFile("middle.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup>
                    <ProjectReference Include="leaf.proj" />
                    <ProjectReferenceTargets Include="Custom" Targets="Build" />
                  </ItemGroup>
                  <Target Name="Custom">
                    <MSBuild Projects="@(ProjectReference)" Targets="Build" />
                  </Target>
                </Project>
                """);
            string root = folder.CreateFile("root.proj", """
                <Project DefaultTargets="Walk">
                  <ItemGroup>
                    <ProjectReference Include="middle.proj" />
                    <ProjectReferenceTargets Include="Walk" Targets="Custom" />
                  </ItemGroup>
                  <Target Name="Walk">
                    <MSBuild Projects="@(ProjectReference)" Targets="Custom" />
                  </Target>
                </Project>
                """).Path;

            var (result, logger) = BuildIsolatedGraph(root, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" }, []);

            result.OverallResult.ShouldBe(BuildResultCode.Success);
            logger.AssertNoErrors();
            logger.BuildMessageEvents.Count(message => message.Message == "LEAF_BUILD RID=win-x64").ShouldBe(1);
        }

        [Fact]
        public void RidAgnosticReferencePredictionKeepsReferrerContextForInvalidReferences()
        {
            var folder = _env.CreateFolder(createFolder: true);
            string app = folder.CreateFile("app.proj", $"""
                <Project>
                  {CommonImports}
                  <ItemGroup><ProjectReference Include="missing.proj" /></ItemGroup>
                </Project>
                """).Path;

            string Construct(bool predict)
            {
                Exception ex = Should.Throw<Exception>(() => new ProjectGraph(new ProjectGraphOptions
                {
                    EntryPoints = [new ProjectGraphEntryPoint(app, new Dictionary<string, string> { ["RuntimeIdentifier"] = "win-x64" })],
                    ProjectCollection = _env.CreateProjectCollection().Collection,
                    PredictRidAgnosticReferences = predict
                }));
                return (ex is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.Single() : ex).ShouldBeOfType<InvalidProjectFileException>().Message;
            }

            string message = Construct(predict: true);
            message.ShouldContain(app);
            message.ShouldBe(Construct(predict: false));
        }

        /// <summary>
        /// A non-managed project type (importing Common targets only, not Managed.After.targets) should
        /// get the core Build/Clean/Rebuild ProjectReferenceTargets in a graph build.
        /// </summary>
        [Fact]
        public void NonManagedProject_GetsCoreBuildCleanRebuild_InGraphBuild()
        {
            // Project 1 → Project 2, both only importing the Common targets
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                extraContentForAllNodes: CommonImports);

            graph.ProjectNodes.Count.ShouldBe(2);

            // Build propagation: entry target Build → reference gets the full Build protocol
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            buildTargets[GetFirstNodeWithProjectNumber(graph, 1)].ShouldBe(new[] { "Build" });

            ImmutableList<string> refBuildTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            // Should include the core Build targets from Common.CurrentVersion.targets
            refBuildTargets.ShouldContain("GetTargetFrameworks");
            refBuildTargets.ShouldContain("GetNativeManifest");
            refBuildTargets.ShouldContain("GetCopyToOutputDirectoryItems");
            refBuildTargets.ShouldContain("GetTargetFrameworksWithPlatformForSingleTargetFramework");

            // Clean propagation
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> cleanTargets =
                graph.GetTargetLists(new[] { "Clean" });

            ImmutableList<string> refCleanTargets = cleanTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refCleanTargets.ShouldContain("Clean");
            refCleanTargets.ShouldContain("GetTargetFrameworks");
            refCleanTargets.ShouldContain("GetTargetFrameworksWithPlatformForSingleTargetFramework");

            // Rebuild propagation
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> rebuildTargets =
                graph.GetTargetLists(new[] { "Rebuild" });

            ImmutableList<string> refRebuildTargets = rebuildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refRebuildTargets.ShouldContain("Clean");
            refRebuildTargets.ShouldContain("GetNativeManifest");
            refRebuildTargets.ShouldContain("GetCopyToOutputDirectoryItems");
            refRebuildTargets.ShouldContain("GetTargetFrameworksWithPlatformForSingleTargetFramework");
        }

        /// <summary>
        /// A managed project (importing both Common and Managed.After targets) should get
        /// the same core Build/Clean/Rebuild targets as before the move, plus Publish support.
        /// </summary>
        [Fact]
        public void ManagedProject_GraphBuildTargets_MatchExpectedProtocol()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                extraContentForAllNodes: ManagedImports);

            graph.ProjectNodes.Count.ShouldBe(2);

            // Build targets should include the core protocol
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            ImmutableList<string> refBuildTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refBuildTargets.ShouldContain("GetTargetFrameworks");
            refBuildTargets.ShouldContain("GetNativeManifest");
            refBuildTargets.ShouldContain("GetCopyToOutputDirectoryItems");
            refBuildTargets.ShouldContain("GetTargetFrameworksWithPlatformForSingleTargetFramework");

            // Publish targets should include managed-specific targets
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> publishTargets =
                graph.GetTargetLists(new[] { "Publish" });

            ImmutableList<string> refPublishTargets = publishTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refPublishTargets.ShouldContain("GetTargetFrameworks");
            refPublishTargets.ShouldContain("GetNativeManifest");
            refPublishTargets.ShouldContain("GetCopyToPublishDirectoryItems");
        }

        /// <summary>
        /// When DeployOnBuild=true, the Build entry target should include the Publish protocol targets
        /// in addition to the standard Build targets. This verifies the property-to-item migration
        /// where DeployOnBuild handling was refactored from appending to the ProjectReferenceTargetsForBuild
        /// property to adding separate ProjectReferenceTargets items.
        /// </summary>
        [Fact]
        public void DeployOnBuild_GraphBuild_IncludesPublishTargetsForBuildAndRebuild()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                globalProperties: new Dictionary<string, string> { { "DeployOnBuild", "true" } },
                extraContentForAllNodes: ManagedImports);

            graph.ProjectNodes.Count.ShouldBe(2);

            // Build should include both core Build targets AND Publish targets
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            ImmutableList<string> refBuildTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            // Core build protocol
            refBuildTargets.ShouldContain("GetNativeManifest");
            refBuildTargets.ShouldContain("GetCopyToOutputDirectoryItems");
            // Publish targets added via DeployOnBuild
            refBuildTargets.ShouldContain("GetCopyToPublishDirectoryItems");

            // Rebuild should also include Publish targets when DeployOnBuild=true
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> rebuildTargets =
                graph.GetTargetLists(new[] { "Rebuild" });

            ImmutableList<string> refRebuildTargets = rebuildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refRebuildTargets.ShouldContain("Clean");
            refRebuildTargets.ShouldContain("GetNativeManifest");
            refRebuildTargets.ShouldContain("GetCopyToPublishDirectoryItems");
        }

        /// <summary>
        /// When BuildProjectReferences=false, the Build protocol should use GetTargetPath instead of
        /// .projectReferenceTargetsOrDefaultTargets, both for Build and Publish.
        /// </summary>
        [Fact]
        public void BuildProjectReferencesFalse_UsesGetTargetPath()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                globalProperties: new Dictionary<string, string> { { "BuildProjectReferences", "false" } },
                extraContentForAllNodes: ManagedImports);

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            ImmutableList<string> refBuildTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            // Should use GetTargetPath instead of default targets
            refBuildTargets.ShouldContain("GetTargetPath");
            refBuildTargets.ShouldContain("GetNativeManifest");
            refBuildTargets.ShouldContain("GetCopyToOutputDirectoryItems");
        }

        /// <summary>
        /// A multitargeting project using the cross-targeting protocol should dispatch
        /// via .default and properly handle outer/inner build target assignment.
        /// </summary>
        [Fact]
        public void CrossTargetingProject_UsesDefaultTargetDispatch()
        {
            // Project 1 is multitargeting (outer build dispatches to inner builds via cross-targeting imports).
            // Project 2 is a single-targeting reference using the Common imports.
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                globalProperties: new Dictionary<string, string> { { "NuGetRestoreTargets", _emptyNuGetTargets.Path } },
                extraContentPerProjectNumber: new Dictionary<int, string>
                {
                    { 1, MultitargetingManagedImports },
                    { 2, CommonImports },
                });

            // Should have: 1 outer build + 2 inner builds (net8.0, net9.0) for project 1, + project 2
            // Inner builds of project 1 should reference project 2
            ProjectGraphNode outerBuild1 = GetOuterBuild(graph, 1);
            outerBuild1.ShouldNotBeNull();

            IReadOnlyCollection<ProjectGraphNode> innerBuilds1 = GetInnerBuilds(graph, 1);
            innerBuilds1.Count.ShouldBe(2);

            // Outer build dispatches to inner builds with .default
            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            // The outer build should get Build
            buildTargets[outerBuild1].ShouldBe(new[] { "Build" });

            // Inner builds should get Build (propagated)
            foreach (ProjectGraphNode inner in innerBuilds1)
            {
                buildTargets[inner].ShouldBe(new[] { "Build" });
            }

            // Project 2 (referenced by inner builds) should get the full inner build protocol
            ImmutableList<string> refTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refTargets.ShouldContain("GetTargetFrameworks");
            refTargets.ShouldContain("GetNativeManifest");
            refTargets.ShouldContain("GetCopyToOutputDirectoryItems");
        }

        /// <summary>
        /// Multitargeting project with BuildProjectReferences=false should use GetTargetPath
        /// for inner builds while outer builds still dispatch via .default.
        /// </summary>
        [Fact]
        public void CrossTargetingProject_BuildProjectReferencesFalse_UsesGetTargetPath()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                globalProperties: new Dictionary<string, string>
                {
                    { "BuildProjectReferences", "false" },
                    { "NuGetRestoreTargets", _emptyNuGetTargets.Path },
                },
                extraContentPerProjectNumber: new Dictionary<int, string>
                {
                    { 1, MultitargetingManagedImports },
                    { 2, CommonImports },
                });

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            // Project 2 should get GetTargetPath (not default targets) since BuildProjectReferences=false
            ImmutableList<string> refTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refTargets.ShouldContain("GetTargetPath");
            refTargets.ShouldContain("GetNativeManifest");
        }

        /// <summary>
        /// Clean on a cross-targeting project should propagate Clean to inner builds
        /// and to referenced projects.
        /// </summary>
        [Fact]
        public void CrossTargetingProject_CleanPropagatesCorrectly()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                globalProperties: new Dictionary<string, string> { { "NuGetRestoreTargets", _emptyNuGetTargets.Path } },
                extraContentPerProjectNumber: new Dictionary<int, string>
                {
                    { 1, MultitargetingManagedImports },
                    { 2, CommonImports },
                });

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> cleanTargets =
                graph.GetTargetLists(new[] { "Clean" });

            // Outer build should get Clean
            cleanTargets[GetOuterBuild(graph, 1)].ShouldBe(new[] { "Clean" });

            // Inner builds should get Clean
            foreach (ProjectGraphNode inner in GetInnerBuilds(graph, 1))
            {
                cleanTargets[inner].ShouldBe(new[] { "Clean" });
            }

            // Referenced project should get Clean
            ImmutableList<string> refCleanTargets = cleanTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refCleanTargets.ShouldContain("Clean");
            refCleanTargets.ShouldContain("GetTargetFrameworks");
            refCleanTargets.ShouldContain("GetTargetFrameworksWithPlatformForSingleTargetFramework");
        }

        /// <summary>
        /// When DeployOnBuild is NOT set, Build should NOT include Publish targets.
        /// This confirms the DeployOnBuild condition is properly gating the Publish items.
        /// </summary>
        [Fact]
        public void NoDeployOnBuild_BuildDoesNotIncludePublishTargets()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                extraContentForAllNodes: ManagedImports);

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            ImmutableList<string> refBuildTargets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refBuildTargets.ShouldNotContain("GetCopyToPublishDirectoryItems");
        }

        /// <summary>
        /// Managed project with Publish entry target should call the correct Publish protocol
        /// on referenced projects regardless of DeployOnBuild setting.
        /// </summary>
        [Fact]
        public void ManagedProject_PublishTarget_CallsPublishProtocol()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                extraContentForAllNodes: ManagedImports);

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> publishTargets =
                graph.GetTargetLists(new[] { "Publish" });

            ImmutableList<string> refPublishTargets = publishTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            refPublishTargets.ShouldContain("GetTargetFrameworks");
            refPublishTargets.ShouldContain("GetNativeManifest");
            refPublishTargets.ShouldContain("GetCopyToPublishDirectoryItems");
        }

        /// <summary>
        /// The core protocol should work for a chain of 3 projects, verifying
        /// that targets propagate transitively through the graph.
        /// </summary>
        [Fact]
        public void NonManagedProjectChain_PropagatesTargetsThroughGraph()
        {
            // 1 → 2 → 3
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                    { 2, new[] { 3 } },
                },
                extraContentForAllNodes: CommonImports);

            graph.ProjectNodes.Count.ShouldBe(3);

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> buildTargets =
                graph.GetTargetLists(new[] { "Build" });

            // Project 2 gets targets from project 1's protocol
            ImmutableList<string> proj2Targets = buildTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            proj2Targets.ShouldContain("GetNativeManifest");
            proj2Targets.ShouldContain("GetCopyToOutputDirectoryItems");

            // Project 3 gets targets from project 2's protocol
            ImmutableList<string> proj3Targets = buildTargets[GetFirstNodeWithProjectNumber(graph, 3)];
            proj3Targets.ShouldContain("GetNativeManifest");
            proj3Targets.ShouldContain("GetCopyToOutputDirectoryItems");
        }

        /// <summary>
        /// When NoBuild=true, the Publish protocol should use GetTargetPath
        /// instead of .projectReferenceTargetsOrDefaultTargets for the main reference target.
        /// </summary>
        [Fact]
        public void NoBuild_PublishUsesGetTargetPath()
        {
            ProjectGraph graph = Helpers.CreateProjectGraph(
                env: _env,
                dependencyEdges: new Dictionary<int, int[]>
                {
                    { 1, new[] { 2 } },
                },
                globalProperties: new Dictionary<string, string> { { "NoBuild", "true" } },
                extraContentForAllNodes: ManagedImports);

            IReadOnlyDictionary<ProjectGraphNode, ImmutableList<string>> publishTargets =
                graph.GetTargetLists(new[] { "Publish" });

            ImmutableList<string> refPublishTargets = publishTargets[GetFirstNodeWithProjectNumber(graph, 2)];
            // With NoBuild=true, Publish should use GetTargetPath instead of building
            refPublishTargets.ShouldContain("GetTargetPath");
            refPublishTargets.ShouldContain("GetTargetFrameworks");
            refPublishTargets.ShouldContain("GetCopyToPublishDirectoryItems");
        }

        public void Dispose()
        {
            _env.Dispose();
        }
    }
}
