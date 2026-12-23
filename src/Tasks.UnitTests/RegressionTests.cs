// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.Tasks.UnitTests
{
    public sealed class RegressionTests
    {
        private readonly ITestOutputHelper _output;

        public RegressionTests(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <summary>
        /// Verifies that when a user overrides the BaseIntermediateOutputPath that the build still works.
        /// </summary>
        /// <remarks>This was written because of regression https://github.com/dotnet/msbuild/issues/1509. </remarks>
        [Fact]
        public void OverrideBaseIntermediateOutputPathSucceeds()
        {
            Project project = ObjectModelHelpers.CreateInMemoryProject($@"
                <Project DefaultTargets=""Build"" xmlns=""msbuildnamespace"" ToolsVersion=""msbuilddefaulttoolsversion"">
                    <Import Project=""$(MSBuildToolsPath)\Microsoft.Common.props"" />

                    <PropertyGroup>
                        <BaseIntermediateOutputPath>obj\x86\Debug</BaseIntermediateOutputPath>
                    </PropertyGroup>

                    <Import Project=""$(MSBuildToolsPath)\Microsoft.CSharp.targets"" />

                    <Target Name=""Build"" />
                </Project>
                ");

            bool result = project.Build(new MockLogger(_output));

            Assert.True(result);
        }

        /// <summary>
        /// Tests fix for https://github.com/dotnet/msbuild/issues/1479.
        /// </summary>
        [WindowsOnlyFact]
        public void AssemblyAttributesLocation()
        {
            var expectedCompileItems = "a.cs;" + Path.Combine("obj", "Debug", ".NETFramework,Version=v4.8.AssemblyAttributes.cs");

            var project = ObjectModelHelpers.CreateInMemoryProject($@"
<Project>
  <Import Project=""$(MSBuildToolsPath)\Microsoft.Common.props"" />
  <PropertyGroup>
    <TargetFrameworkVersion>{MSBuildConstants.StandardTestTargetFrameworkVersion}</TargetFrameworkVersion>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include=""a.cs""/>
  </ItemGroup>
  <Import Project=""$(MSBuildToolsPath)\Microsoft.CSharp.targets"" />

  <Target Name=""CopyFilesToOutputDirectory""/>

  <Target Name=""CoreCompile"">
    <Error Text=""Expected '@(Compile)' == '{expectedCompileItems}'""
           Condition=""'@(Compile)' != '{expectedCompileItems}'""/>
  </Target>
</Project>
");
            var logger = new MockLogger(_output);
            bool result = project.Build(logger);
            Assert.True(result, "Output:" + Environment.NewLine + logger.FullLog);
        }

        /// <summary>
        /// Test for https://github.com/dotnet/msbuild/issues/8153
        /// </summary>
        [Fact]
        public void IsWellKnownAttributeValuePreserved()
        {
            ObjectModelHelpers.DeleteTempProjectDirectory();

            ObjectModelHelpers.CreateFileInTempProjectDirectory("Myapp.proj", @"
                <Project ToolsVersion=`msbuilddefaulttoolsversion` xmlns=`msbuildnamespace`>
                  <Target Name =`Repro`>
                    <CreateItem Include=`*.txt` AdditionalMetadata=`MyProperty=Identity`>
                      <Output TaskParameter=`Include` ItemName=`TestItem`/>
                    </CreateItem>
                    <Error Text=`@(TestItem)` Condition=""'%(MyProperty)' != 'Identity' ""/>
                  </Target>
                </Project>
                ");

            ObjectModelHelpers.CreateFileInTempProjectDirectory("Foo.txt", "foo");
            MockLogger logger = new MockLogger(_output);
            ObjectModelHelpers.BuildTempProjectFileExpectSuccess("Myapp.proj", logger);
        }

        [Theory]
        [InlineData("Optimize", "true", "false")]
        [InlineData("CheckForOverflowUnderflow", "true", "false")]
        [InlineData("RemoveIntegerChecks", "true", "false")]
        [InlineData("DebugType", "portable", "embedded")]
        [InlineData("DebugSymbols", "true", "false")]
        [InlineData("Nullable", "enable", "disable")]
        [InlineData("FinalDefineConstants", "VALUE=1", "VALUE=2")]
        [InlineData("OptionStrict", "On", "Off")]
        [InlineData("RootNamespace", "Example", "example")]
        [InlineData("PlatformTarget", "x86", "x64")]
        [InlineData("PublicSign", "true", "false")]
        [InlineData("CompilerResponseFile", "first.rsp", "second.rsp")]
        [InlineData("TreatWarningsAsErrors", "true", "false")]
        [InlineData("TestImport", "First.Namespace", "Second.Namespace")]
        [InlineData("TestAnalyzer", "first.dll", "second.dll")]
        public void CompileDependencyCacheTracksCompilerOptions(string property, string firstValue, string secondValue)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder folder = env.CreateFolder(createFolder: true);
            string projectPath = folder.CreateFile("CacheTest.proj", """
                <Project>
                  <PropertyGroup>
                    <IntermediateOutputPath>$(MSBuildProjectDirectory)/</IntermediateOutputPath>
                  </PropertyGroup>
                  <ItemGroup>
                    <Import Include="$(TestImport)" />
                    <Analyzer Include="$(TestAnalyzer)" />
                  </ItemGroup>
                  <Import Project="$(MSBuildToolsPath)/Microsoft.Common.CurrentVersion.targets" />
                  <PropertyGroup>
                    <BuildingProject>true</BuildingProject>
                  </PropertyGroup>
                  <Target Name="ResolveAssemblyReferences" />
                  <Target Name="_GenerateCompileInputs" />
                </Project>
                """).Path;
            string cachePath = Path.Combine(folder.Path, "CacheTest.proj.CoreCompileInputs.cache");

            void Build(string value)
            {
                using var collection = new ProjectCollection();
                var project = new Project(projectPath, new Dictionary<string, string> { [property] = value }, null, collection);
                project.Build(["_GenerateCompileDependencyCache"], [new MockLogger(_output)]).ShouldBeTrue();
            }

            Build(firstValue);
            string firstHash = File.ReadAllText(cachePath);
            DateTime timestamp = DateTime.UtcNow.AddMinutes(-1);
            File.SetLastWriteTimeUtc(cachePath, timestamp);

            Build(firstValue);
            File.ReadAllText(cachePath).ShouldBe(firstHash);
            File.GetLastWriteTimeUtc(cachePath).ShouldBe(timestamp, TimeSpan.FromSeconds(1));

            Build(secondValue);
            File.ReadAllText(cachePath).ShouldNotBe(firstHash);

            Build(firstValue);
            File.ReadAllText(cachePath).ShouldBe(firstHash);
        }

#if NET
        [Theory]
        [InlineData("cs", "public class Example { }")]
        [InlineData("vb", "Public Class Example\nEnd Class")]
        public void OptimizeChangeRecompiles(string language, string source)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder folder = env.CreateFolder(createFolder: true);
            string projectPath = folder.CreateFile($"Example.{language}proj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{RunnerUtilities.LatestDotNetCoreForMSBuild}</TargetFramework>
                    <TargetsTriggeredByCompilation>RecordCompilation</TargetsTriggeredByCompilation>
                  </PropertyGroup>
                  <Target Name="RecordCompilation">
                    <WriteLinesToFile File="$(MSBuildProjectDirectory)/compile-count.txt" Lines="compiled" />
                  </Target>
                </Project>
                """).Path;
            folder.CreateFile($"Example.{language}", source);
            string assemblyPath = Path.Combine(folder.Path, "bin", "Release", RunnerUtilities.LatestDotNetCoreForMSBuild, "Example.dll");
            string countPath = Path.Combine(folder.Path, "compile-count.txt");

            void Build(bool optimize, int expectedCompileCount, bool restore = false)
            {
                string output = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"\"{projectPath}\" -p:Configuration=Release -p:Optimize={optimize} {(restore ? "-restore" : "")} -v:minimal",
                    out bool success, outputHelper: _output);
                success.ShouldBeTrue(output);
                File.ReadAllLines(countPath).Length.ShouldBe(expectedCompileCount);
                Assembly.Load(File.ReadAllBytes(assemblyPath)).GetCustomAttribute<DebuggableAttribute>()
                    .IsJITOptimizerDisabled.ShouldBe(!optimize);
            }

            Build(optimize: true, expectedCompileCount: 1, restore: true);
            Build(optimize: true, expectedCompileCount: 1);
            Build(optimize: false, expectedCompileCount: 2);
            Build(optimize: false, expectedCompileCount: 2);
            Build(optimize: true, expectedCompileCount: 3);
        }
#endif

        /// <summary>
        /// Test for https://github.com/dotnet/msbuild/issues/13478.
        /// </summary>
        [Fact]
        public void CopyUpToDateMarkerTracksImplementationAssemblyWrites()
        {
            ObjectModelHelpers.DeleteTempProjectDirectory();
            CreateCopyMarkerTestProject(produceReferenceAssembly: true);

            MockLogger logger = new MockLogger(_output);

            ObjectModelHelpers.BuildTempProjectFileExpectSuccess("MarkerTest.csproj", logger);

            string markerPath = Path.Combine(ObjectModelHelpers.TempProjectDir, "obj", "Debug", "MarkerTest.csproj.Up2Date");
            File.Exists(markerPath).ShouldBeTrue($"Expected marker to exist at {markerPath}");
            DateTime markerAfterFirstBuild = File.GetLastWriteTimeUtc(markerPath);

            ObjectModelHelpers.BuildTempProjectFileExpectSuccess("MarkerTest.csproj", logger);

            DateTime markerAfterNoOpBuild = File.GetLastWriteTimeUtc(markerPath);
            markerAfterNoOpBuild.ShouldBe(markerAfterFirstBuild);

            string intermediateRefAssemblyPath = Path.Combine(ObjectModelHelpers.TempProjectDir, "obj", "Debug", "refint", "MarkerTest.dll");
            File.Exists(intermediateRefAssemblyPath).ShouldBeTrue($"Expected intermediate reference assembly to exist at {intermediateRefAssemblyPath}");

            Thread.Sleep(TimeSpan.FromSeconds(2));
            File.WriteAllText(intermediateRefAssemblyPath, "Reference output changed");

            ObjectModelHelpers.BuildTempProjectFileExpectSuccess("MarkerTest.csproj", logger);

            DateTime markerAfterReferenceAssemblyOnlyChange = File.GetLastWriteTimeUtc(markerPath);
            markerAfterReferenceAssemblyOnlyChange.ShouldBe(markerAfterNoOpBuild);

            Thread.Sleep(TimeSpan.FromSeconds(2));
            File.WriteAllText(Path.Combine(ObjectModelHelpers.TempProjectDir, "input.txt"), "changed");

            ObjectModelHelpers.BuildTempProjectFileExpectSuccess("MarkerTest.csproj", logger);

            DateTime markerAfterImplementationChange = File.GetLastWriteTimeUtc(markerPath);
            (markerAfterImplementationChange > markerAfterReferenceAssemblyOnlyChange).ShouldBeTrue(
                $"Expected marker to advance from {markerAfterReferenceAssemblyOnlyChange:O}, but it was {markerAfterImplementationChange:O}.");
        }

        /// <summary>
        /// Test for https://github.com/dotnet/msbuild/issues/13478.
        /// </summary>
        [Fact]
        public void CopyUpToDateMarkerIsNotCreatedForMainAssemblyWritesWhenReferenceAssembliesAreNotProduced()
        {
            ObjectModelHelpers.DeleteTempProjectDirectory();
            CreateCopyMarkerTestProject(produceReferenceAssembly: false);

            MockLogger logger = new MockLogger(_output);

            ObjectModelHelpers.BuildTempProjectFileExpectSuccess("MarkerTest.csproj", logger);

            string markerPath = Path.Combine(ObjectModelHelpers.TempProjectDir, "obj", "Debug", "MarkerTest.csproj.Up2Date");
            File.Exists(markerPath).ShouldBeFalse($"Did not expect marker to exist at {markerPath}");
        }

        private static void CreateCopyMarkerTestProject(bool produceReferenceAssembly)
        {
            ObjectModelHelpers.CreateFileInTempProjectDirectory("input.txt", "initial");
            ObjectModelHelpers.CreateFileInTempProjectDirectory("MarkerTest.csproj", $@"
<Project DefaultTargets=""Build"" xmlns=""msbuildnamespace"" ToolsVersion=""msbuilddefaulttoolsversion"">
  <Import Project=""$(MSBuildToolsPath)\Microsoft.Common.props"" />

  <PropertyGroup>
    <AssemblyName>MarkerTest</AssemblyName>
    <OutputType>Library</OutputType>
    <TargetFrameworkVersion>{MSBuildConstants.StandardTestTargetFrameworkVersion}</TargetFrameworkVersion>
    <ProduceReferenceAssembly>{produceReferenceAssembly.ToString().ToLowerInvariant()}</ProduceReferenceAssembly>
  </PropertyGroup>

  <Import Project=""$(MSBuildToolsPath)\Microsoft.CSharp.targets"" />

  <Target Name=""GetReferenceAssemblyPaths"" />
  <Target Name=""ResolveAssemblyReferences"" />

  <Target Name=""CoreCompile""
          Inputs=""input.txt""
          Outputs=""@(IntermediateAssembly)"">
    <MakeDir Directories=""@(IntermediateAssembly->'%(RootDir)%(Directory)');@(IntermediateRefAssembly->'%(RootDir)%(Directory)')"" />
    <WriteLinesToFile File=""@(IntermediateAssembly)""
                      Lines=""Implementation output""
                      Overwrite=""true"" />
    <WriteLinesToFile File=""@(IntermediateRefAssembly)""
                      Lines=""Reference output""
                      Overwrite=""true""
                      Condition=""'@(IntermediateRefAssembly)' != '' and !Exists('@(IntermediateRefAssembly)')"" />
  </Target>
</Project>");
        }
    }
}
