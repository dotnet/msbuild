// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;
using static Microsoft.Build.Graph.UnitTests.GraphTestingUtilities;

#nullable disable

namespace Microsoft.Build.Graph.UnitTests
{
    /// <summary>
    /// Performs SetPlatform negotiation for all project references when opted
    /// in via the EnableDynamicPlatformResolution property.
    ///
    /// The static graph mirrors the negotiation during build to determine plartform for each node.
    /// These tests mirror GetCompatiblePlatform_Tests.cs in order to make sure they both are in sync.
    /// </summary>
    public class ProjectGraphSetPlatformTests
    {
        private readonly ITestOutputHelper _output;

        public ProjectGraphSetPlatformTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void ValidateGlobalPropertyCopyByValueNotReference()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x64</Platform>
                                                                                                <PlatformLookupTable>win32=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" />
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                            <Platforms>AnyCPU</Platforms>
                                                        </PropertyGroup>
                                                    </Project>");

                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 1).ProjectInstance.GlobalProperties.ContainsKey("Platform").ShouldBeFalse();
            }
        }

        [Fact]
        public void ValidateSetPlatformOverride()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x64</Platform>
                                                                                                <PlatformLookupTable>win32=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                    <SetPlatform>platform=x86</SetPlatform>
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                            <Platforms>x64;AnyCPU</Platforms>
                                                        </PropertyGroup>
                                                        <ItemGroup>
                                                            <ProjectReference Include=""$(MSBuildThisFileDirectory)3.proj"" >
                                                            </ProjectReference>
                                                        </ItemGroup>
                                                    </Project>");
                var proj3 = env.CreateFile("3.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <Platforms>AnyCPU;x86</Platforms>
                                                        </PropertyGroup>
                                                    </Project>");


                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties["Platform"].ShouldBe("x86");
                GetFirstNodeWithProjectNumber(graph, 3).ProjectInstance.GlobalProperties["Platform"].ShouldBe("x86");
            }
        }

        [Fact]
        public void ValidateNegotiationOverride()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x64</Platform>
                                                                                                <PlatformLookupTable>win32=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                    <OverridePlatformNegotiationValue>x86</OverridePlatformNegotiationValue>
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                            <Platforms>x64;AnyCPU</Platforms>
                                                            <Platform>x86</Platform>
                                                        </PropertyGroup>
                                                        <ItemGroup>
                                                            <ProjectReference Include=""$(MSBuildThisFileDirectory)3.proj"" >
                                                            </ProjectReference>
                                                        </ItemGroup>
                                                    </Project>");
                var proj3 = env.CreateFile("3.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <Platforms>AnyCPU;x86</Platforms>
                                                        </PropertyGroup>
                                                    </Project>");


                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties.ContainsKey("Platform").ShouldBeFalse();
                GetFirstNodeWithProjectNumber(graph, 3).ProjectInstance.GlobalProperties["Platform"].ShouldBe("x86");
            }
        }

        [Fact]
        public void ResolvesMultipleReferencesToSameProject()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x64</Platform>
                                                                                                <PlatformLookupTable>win32=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" />
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)3.proj"" />
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                            <Platforms>AnyCPU</Platforms>
                                                        </PropertyGroup>
                                                        <ItemGroup>
                                                            <ProjectReference Include=""$(MSBuildThisFileDirectory)3.proj"" />
                                                        </ItemGroup>
                                                    </Project>");

                var proj3 = env.CreateFile("3.proj", @"
                                                    <Project>
                                                        <PropertyGroup>
                                                            <Platforms>AnyCPU</Platforms>
                                                        </PropertyGroup>
                                                    </Project>");


                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties["Platform"].ShouldBe("AnyCPU");
                GetFirstNodeWithProjectNumber(graph, 3).ProjectInstance.GlobalProperties["Platform"].ShouldBe("AnyCPU");
                graph.ProjectNodes.Count.ShouldBe(3);
            }
        }

        [Fact]
        public void ResolvesViaPlatformLookupTable()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>win32</Platform>
                                                                                                <PlatformLookupTable>win32=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                    <PropertyGroup>
                                                        <Platforms>x64;x86;AnyCPU</Platforms>
                                                    </PropertyGroup>
                                                    </Project>");

                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties["Platform"].ShouldBe("x64");
            }
        }

        // The referenced project's own PlatformLookupTable property describes its references, so negotiation ignores it.
        [Theory]
        [InlineData("win32=x86", "x86")]
        [InlineData("", "x64")]
        public void ResolvesViaProjectReferencesPlatformLookupTable(string projectReferencePlatformLookupTable, string expectedPlatform)
        {
            using TestEnvironment env = TestEnvironment.Create();

            TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: $"""
                <PropertyGroup>
                    <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                    <Platform>win32</Platform>
                    <PlatformLookupTable>win32=x64</PlatformLookupTable>
                </PropertyGroup>
                <ItemGroup>
                    <ProjectReference Include="$(MSBuildThisFileDirectory)2.proj" PlatformLookupTable="{projectReferencePlatformLookupTable}" />
                </ItemGroup>
                """);
            env.CreateFile("2.proj", """
                <Project>
                    <PropertyGroup>
                        <Platforms>x64;x86;AnyCPU</Platforms>
                        <PlatformLookupTable>win32=AnyCPU</PlatformLookupTable>
                    </PropertyGroup>
                </Project>
                """);

            ProjectGraph graph = new ProjectGraph(entryProject.Path);
            GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties["Platform"].ShouldBe(expectedPlatform);
        }

        [Fact]
        public void ResolvesViaAnyCPUDefault()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x86</Platform>
                                                                                                <PlatformLookupTable>AnyCPU=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                    <PropertyGroup>
                                                        <Platforms>x64;AnyCPU</Platforms>
                                                    </PropertyGroup>
                                                    </Project>");

                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties["Platform"].ShouldBe("AnyCPU");
            }
        }

        [Fact]
        public void ResolvesViaSamePlatform()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x86</Platform>
                                                                                                <PlatformLookupTable>x86=AnyCPU</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                    <PropertyGroup>
                                                        <PlatformLookupTable></PlatformLookupTable>
                                                        <Platforms>x86;x64;AnyCPU</Platforms>
                                                    </PropertyGroup>
                                                    </Project>");

                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties["Platform"].ShouldBe("x86");
            }
        }

        [Fact]
        public void FailsToResolve()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x86</Platform>
                                                                                                <PlatformLookupTable>AnyCPU=x64</PlatformLookupTable>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                    <PropertyGroup>
                                                        <Platforms>x64</Platforms>
                                                    </PropertyGroup>
                                                    </Project>");

                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                // Here we are checking if platform is defined. in this case it should not be since Platorm would be set to the value this project defaults as
                // in order to avoid dual build errors we remove platform in order to avoid the edge case where a project has global platform set and does not have global platform set
                // yet still default to the same platform.
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GlobalProperties.ContainsKey("Platform").ShouldBeFalse();
            }
        }

        [Fact]
        public void PlatformIsChosenAsDefault()
        {
            using (var env = TestEnvironment.Create())
            {

                TransientTestFile entryProject = CreateProjectFile(env, 1, extraContent: @"<PropertyGroup>
                                                                                                <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                                                                                                <Platform>x64</Platform>
                                                                                            </PropertyGroup>
                                                                                            <ItemGroup>
                                                                                                <ProjectReference Include=""$(MSBuildThisFileDirectory)2.proj"" >
                                                                                                </ProjectReference>
                                                                                            </ItemGroup>");
                var proj2 = env.CreateFile("2.proj", @"
                                                    <Project>
                                                    <PropertyGroup>
                                                        <platform>x64</platform>
                                                        <Platforms>x86;AnyCPU</Platforms>
                                                    </PropertyGroup>
                                                    </Project>");

                ProjectGraph graph = new ProjectGraph(entryProject.Path);
                GetFirstNodeWithProjectNumber(graph, 2).ProjectInstance.GetPropertyValue("Platform").ShouldBe(GetFirstNodeWithProjectNumber(graph, 1).ProjectInstance.GetPropertyValue("Platform"));
            }
        }

        // Validate configurations are defined in project reference protocol
        [Fact]
        public void SolutionWithoutAllConfigurations()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                var firstProjectName = "1";
                var secondProjectName = "2";
                var thirdProjectName = "3";
                TransientTestFolder folder = testEnvironment.CreateFolder(createFolder: true);
                TransientTestFolder project1Folder = testEnvironment.CreateFolder(Path.Combine(folder.Path, firstProjectName), createFolder: true);
                TransientTestFolder project1SubFolder = testEnvironment.CreateFolder(Path.Combine(project1Folder.Path, firstProjectName), createFolder: true);
                TransientTestFile project1 = testEnvironment.CreateFile(project1SubFolder, $"{firstProjectName}.csproj",
                    @"<Project>
                        <PropertyGroup>
                             <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                             <Platform>x64</Platform>
                         </PropertyGroup>
                         <ItemGroup>
                             <ProjectReference Include=""$(MSBuildThisFileDirectory)\..\..\2\2\2.proj"" />
                             <ProjectReference Include=""$(MSBuildThisFileDirectory)\..\..\3\3\3.proj"" />
                         </ItemGroup>
                  </Project>
                    ");

                TransientTestFolder project2Folder = testEnvironment.CreateFolder(Path.Combine(folder.Path, secondProjectName), createFolder: true);
                TransientTestFolder project2SubFolder = testEnvironment.CreateFolder(Path.Combine(project2Folder.Path, secondProjectName), createFolder: true);
                TransientTestFile project2 = testEnvironment.CreateFile(project2SubFolder, $"{secondProjectName}.proj",
                    @"<Project>
                        <PropertyGroup>
                            <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                            <Platforms>AnyCPU;x64</Platforms>
                        </PropertyGroup>
                    </Project>
                    ");

                TransientTestFolder project3Folder = testEnvironment.CreateFolder(Path.Combine(folder.Path, thirdProjectName), createFolder: true);
                TransientTestFolder project3SubFolder = testEnvironment.CreateFolder(Path.Combine(project3Folder.Path, thirdProjectName), createFolder: true);
                TransientTestFile project3 = testEnvironment.CreateFile(project3SubFolder, $"{thirdProjectName}.proj",
                    @"<Project>
                        <PropertyGroup>
                            <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                            <Platforms>AnyCPU;x64</Platforms>
                        </PropertyGroup>
                    </Project>
                    ");


                // Slashes here (and in the .slnf) are hardcoded as backslashes intentionally to support the common case.
                TransientTestFile solutionFile = testEnvironment.CreateFile(folder, "SimpleProject.sln",
                    """
                    Microsoft Visual Studio Solution File, Format Version 12.00
                    # Visual Studio Version 16
                    VisualStudioVersion = 16.0.29326.124
                    MinimumVisualStudioVersion = 10.0.40219.1
                    Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Project1", "1\1\1.csproj", "{79B5EBA6-5D27-4976-BC31-14422245A59A}"
                    EndProject
                    Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "2", "2\2\2.proj", "{8EFCCA22-9D51-4268-90F7-A595E11FCB2D}"
                    EndProject
                    Global
                        GlobalSection(SolutionConfigurationPlatforms) = preSolution
                            Debug|x64 = Debug|x64
                            Release|x64 = Release|x64
                            EndGlobalSection
                        GlobalSection(ProjectConfigurationPlatforms) = postSolution
                            {79B5EBA6-5D27-4976-BC31-14422245A59A}.Debug|x64.ActiveCfg = Debug|x64
                            {79B5EBA6-5D27-4976-BC31-14422245A59A}.Debug|x64.Build.0 = Debug|x64
                            {79B5EBA6-5D27-4976-BC31-14422245A59A}.Release|x64.ActiveCfg = Release|x64
                            {79B5EBA6-5D27-4976-BC31-14422245A59A}.Release|x64.Build.0 = Release|x64

                            {8EFCCA22-9D51-4268-90F7-A595E11FCB2D}.Debug|x64.ActiveCfg = Debug|Any CPU
                            {8EFCCA22-9D51-4268-90F7-A595E11FCB2D}.Debug|x64.Build.0 = Debug|Any CPU
                            {8EFCCA22-9D51-4268-90F7-A595E11FCB2D}.Release|x64.ActiveCfg = Release|Any CPU
                            {8EFCCA22-9D51-4268-90F7-A595E11FCB2D}.Release|x64.Build.0 = Release|Any CPU
                        EndGlobalSection
                        GlobalSection(SolutionProperties) = preSolution
                            HideSolutionNode = FALSE
                        EndGlobalSection
                        GlobalSection(ExtensibilityGlobals) = postSolution
                            SolutionGuid = {DE7234EC-0C4D-4070-B66A-DCF1B4F0CFEF}
                        EndGlobalSection
                    EndGlobal
                    """);

                ProjectCollection projectCollection = testEnvironment.CreateProjectCollection().Collection;
                MockLogger logger = new();
                projectCollection.RegisterLogger(logger);
                ProjectGraphEntryPoint entryPoint = new(solutionFile.Path, new Dictionary<string, string>());

                // We want to make sure negotiation respects configuration if defined but negotiates if not.
                ProjectGraph graphFromSolution = new(entryPoint, projectCollection);
                logger.AssertNoErrors();
                GetFirstNodeWithProjectNumber(graphFromSolution, 2).ProjectInstance.GetPropertyValue("Platform").ShouldBe("AnyCPU", "Project2 should have followed the sln config to AnyCPU");
                GetFirstNodeWithProjectNumber(graphFromSolution, 3).ProjectInstance.GetPropertyValue("Platform").ShouldBe("x64", "Project3 isn't in the solution so it should have negotiated to x64 to match Project1");
            }
        }

        // Mirrors _GetProjectReferencePlatformProperties and GetTargetFrameworks in Microsoft.Common.CurrentVersion.targets.
        [Theory]
        [InlineData(".csproj", "x64", "true", null, null, ".vcxproj", null, "x64")]
        [InlineData(".csproj", "x86", "true", null, null, ".vcxproj", null, "Win32")]
        [InlineData(".csproj", "x86", "true", null, null, ".nativeproj", null, "Win32")]
        [InlineData(".csproj", "x86", "false", null, null, ".vcxproj", null, null)]
        [InlineData(".csproj", "x86", "true", "x86=x64", null, ".vcxproj", null, "x64")]
        [InlineData(".csproj", "x64", "true", null, null, ".vcxproj", "false", null)]
        [InlineData(".vcxproj", "Win32", "true", null, null, ".csproj", null, "x86")]
        [InlineData(".vcxproj", "Win32", "true", null, "Win32=x64", ".csproj", null, "x64")]
        [InlineData(".vcxproj", "x64", "true", null, null, ".vcxproj", null, "x64")]
        [InlineData(".csproj", "x86", "true", null, "x86=x64", ".vcxproj", null, "x64")]
        [InlineData(".csproj", "x86", "true", null, "AnyCPU=x64", ".vcxproj", null, "Win32")]
        [InlineData(".csproj", "x86", "false", null, "x86=x64", ".vcxproj", null, "x64")]
        [InlineData(".csproj", "x86", "true", "x86=Win32", "x86=x64", ".vcxproj", null, "x64")]
        public void NegotiatesPlatformOfNativeProjectReferences(
            string referencingExtension,
            string referencingPlatform,
            string useDefaultPlatformLookupTables,
            string referencingPlatformLookupTable,
            string projectReferencePlatformLookupTable,
            string referencedExtension,
            string usePlatformFromProjectConfiguration,
            string expectedPlatform)
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFolder folder = env.CreateFolder(createFolder: true);

            string referencedProjectContents = referencedExtension == ".csproj"
                ? """
                    <Project>
                        <PropertyGroup>
                            <Platform Condition="'$(Platform)' == ''">ARM64</Platform>
                            <Platforms>x86;x64;ARM64</Platforms>
                        </PropertyGroup>
                    </Project>
                    """
                : $"""
                    <Project>
                        <PropertyGroup>
                            <Platform Condition="'$(Platform)' == ''">ARM64</Platform>
                            <UsePlatformFromProjectConfiguration>{usePlatformFromProjectConfiguration}</UsePlatformFromProjectConfiguration>
                        </PropertyGroup>
                        <ItemGroup>
                            <ProjectConfiguration Include="Debug|Win32" Platform="Win32" />
                            <ProjectConfiguration Include="Release|Win32" Platform="Win32" />
                            <ProjectConfiguration Include="Debug|x64" Platform="x64" />
                            <ProjectConfiguration Include="Debug|ARM64" Platform="ARM64" />
                        </ItemGroup>
                    </Project>
                    """;
            TransientTestFile referencedProject = env.CreateFile(folder, $"Referenced{referencedExtension}", referencedProjectContents);

            TransientTestFile referencingProject = env.CreateFile(folder, $"Referencing{referencingExtension}", $"""
                <Project>
                    <PropertyGroup>
                        <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                        <Platform>{referencingPlatform}</Platform>
                        <UseDefaultPlatformLookupTables>{useDefaultPlatformLookupTables}</UseDefaultPlatformLookupTables>
                        <PlatformLookupTable>{referencingPlatformLookupTable}</PlatformLookupTable>
                    </PropertyGroup>
                    <ItemGroup>
                        <ProjectReference Include="{referencedProject.Path}" PlatformLookupTable="{projectReferencePlatformLookupTable}" />
                    </ItemGroup>
                </Project>
                """);

            ProjectGraph graph = new(referencingProject.Path);

            ProjectGraphNode referencedNode = graph.ProjectNodes.Where(node => node.ProjectInstance.FullPath == referencedProject.Path).ShouldHaveSingleItem();
            referencedNode.ProjectInstance.GlobalProperties.TryGetValue("Platform", out string platform);
            platform.ShouldBe(expectedPlatform);
        }

        // Runs the real targets in Microsoft.Common.targets and the static graph against the same projects to make sure both
        // combine a ProjectReference's PlatformLookupTable metadata with the default managed -> C++ table, with the metadata winning.
        [Theory]
        [InlineData("x86", null, "Win32")]
        [InlineData("x86", "x86=x64", "x64")]
        [InlineData("x86", "AnyCPU=x64", "Win32")]
        [InlineData("AnyCPU", "AnyCPU=Win32", "Win32")]
        public void ProjectReferencePlatformLookupTableMetadataOverridesDefaultTable(
            string referencingPlatform,
            string projectReferencePlatformLookupTable,
            string expectedPlatform)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder folder = env.CreateFolder(createFolder: true);

            TransientTestFile referencedProject = env.CreateFile(folder, "Referenced.vcxproj", """
                <Project>
                    <PropertyGroup>
                        <Configuration Condition="'$(Configuration)' == ''">Debug</Configuration>
                        <Platform Condition="'$(Platform)' == ''">ARM64</Platform>
                        <OutputPath>bin\</OutputPath>
                    </PropertyGroup>
                    <ItemGroup>
                        <ProjectConfiguration Include="Debug|Win32" Platform="Win32" />
                        <ProjectConfiguration Include="Debug|x64" Platform="x64" />
                        <ProjectConfiguration Include="Debug|ARM64" Platform="ARM64" />
                    </ItemGroup>
                    <Import Project="$(MSBuildToolsPath)\Microsoft.Common.targets" />
                </Project>
                """);

            TransientTestFile referencingProject = env.CreateFile(folder, "Referencing.csproj", $"""
                <Project>
                    <PropertyGroup>
                        <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                        <Configuration>Debug</Configuration>
                        <Platform>{referencingPlatform}</Platform>
                        <OutputPath>bin\</OutputPath>
                    </PropertyGroup>
                    <ItemGroup>
                        <ProjectReference Include="{referencedProject.Path}" PlatformLookupTable="{projectReferencePlatformLookupTable}" />
                    </ItemGroup>
                    <Import Project="$(MSBuildToolsPath)\Microsoft.Common.targets" />
                </Project>
                """);

            ProjectCollection projectCollection = env.CreateProjectCollection().Collection;
            MockLogger logger = new(_output);

            ProjectInstance referencingInstance = new(referencingProject.Path, null, null, projectCollection);
            referencingInstance.Build(["PrepareProjectReferences"], [logger]).ShouldBeTrue();
            logger.AssertNoErrors();
            logger.AssertNoWarnings();
            referencingInstance.GetItems("_MSBuildProjectReferenceExistent").ShouldHaveSingleItem()
                .GetMetadataValue("SetPlatform").ShouldBe($"Platform={expectedPlatform}");

            ProjectGraph graph = new(referencingProject.Path, projectCollection);
            ProjectGraphNode referencedNode = graph.ProjectNodes.Where(node => node.ProjectInstance.FullPath == referencedProject.Path).ShouldHaveSingleItem();
            referencedNode.ProjectInstance.GlobalProperties.TryGetValue("Platform", out string platform);
            platform.ShouldBe(expectedPlatform);
        }

        // A C++ project referencing a managed project calls a NuGet task in _GetProjectReferenceTargetFrameworkProperties, which isn't
        // available here, so this seeds the item that target would produce and runs _GetProjectReferencePlatformProperties directly.
        [Theory]
        [InlineData(null, "x86")]
        [InlineData("Win32=x64", "x64")]
        [InlineData("ARM64=x64", "x86")]
        public void ProjectReferencePlatformLookupTableMetadataOverridesDefaultTableForCppToManagedReference(
            string projectReferencePlatformLookupTable,
            string expectedPlatform)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder folder = env.CreateFolder(createFolder: true);

            TransientTestFile referencingProject = env.CreateFile(folder, "Referencing.vcxproj", $"""
                <Project>
                    <PropertyGroup>
                        <EnableDynamicPlatformResolution>true</EnableDynamicPlatformResolution>
                        <Configuration>Debug</Configuration>
                        <Platform>Win32</Platform>
                        <OutputPath>bin\</OutputPath>
                    </PropertyGroup>
                    <ItemGroup>
                        <_MSBuildProjectReferenceExistent Include="Referenced.csproj" Platforms="x86;x64" PlatformLookupTable="{projectReferencePlatformLookupTable}" />
                    </ItemGroup>
                    <Import Project="$(MSBuildToolsPath)\Microsoft.Common.targets" />
                </Project>
                """);

            MockLogger logger = new(_output);
            ProjectInstance referencingInstance = new(referencingProject.Path, null, null, env.CreateProjectCollection().Collection);
            referencingInstance.Build(["_GetProjectReferencePlatformProperties"], [logger]).ShouldBeTrue();
            logger.AssertNoErrors();
            logger.AssertNoWarnings();
            referencingInstance.GetItems("_MSBuildProjectReferenceExistent").ShouldHaveSingleItem()
                .GetMetadataValue("SetPlatform").ShouldBe($"Platform={expectedPlatform}");
        }
    }
}
