// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Build.Execution;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;

namespace Microsoft.Build.BuildCheck.UnitTests;

public class PropertiesUsageCheckTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void BC0203EnabledOnlyInSecondProjectReportsUnusedProperty()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folderA = env.CreateFolder();
        TransientTestFolder folderB = env.CreateFolder();
        env.CreateFile(folderA, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0202.severity = warning
            build_check.BC0203.severity = none
            """);
        env.CreateFile(folderB, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0202.severity = warning
            build_check.BC0203.severity = warning
            """);
        TransientTestFile projectA = env.CreateFile(folderA, "A.csproj", """
            <Project>
              <PropertyGroup>
                <UnusedInA>1</UnusedInA>
              </PropertyGroup>
              <Target Name="Build" />
            </Project>
            """);
        TransientTestFile projectB = env.CreateFile(folderB, "B.csproj", """
            <Project>
              <PropertyGroup>
                <UnusedInB>1</UnusedInB>
              </PropertyGroup>
              <Target Name="Build" />
            </Project>
            """);

        MockLogger logger = new(_output);
        using (var buildManager = new BuildManager())
        {
            buildManager.BeginBuild(new BuildParameters
            {
                Loggers = [logger],
                IsBuildCheckEnabled = true,
                DisableInProcNode = false,
                EnableNodeReuse = false,
                ShutdownInProcNodeOnBuildFinish = true,
            });

            try
            {
                buildManager.BuildRequest(new BuildRequestData(projectA.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
                buildManager.BuildRequest(new BuildRequestData(projectB.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
            }
            finally
            {
                buildManager.EndBuild();
            }
        }

        logger.Warnings.Where(w => w.Code == "BC0203" && w.Message != null && w.Message.Contains("UnusedInA")).ShouldBeEmpty();
        logger.Warnings.ShouldContain(w => w.Code == "BC0203" && w.Message != null && w.Message.Contains("UnusedInB"));
    }

    [Fact]
    public void PerProjectScopeOverrideIsHonoredAcrossProjects()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folderA = env.CreateFolder();
        TransientTestFolder folderB = env.CreateFolder();
        env.CreateFile(folderA, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0201.scope = project_file
            build_check.BC0202.severity = warning
            build_check.BC0202.scope = project_file
            """);
        env.CreateFile(folderB, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0201.scope = work_tree_imports
            build_check.BC0202.severity = warning
            build_check.BC0202.scope = work_tree_imports
            """);
        env.CreateFile(folderA, "Imported.props", """
            <Project>
              <PropertyGroup>
                <ReadInA>$(MissingInImportedA)</ReadInA>
              </PropertyGroup>
            </Project>
            """);
        env.CreateFile(folderB, "Imported.props", """
            <Project>
              <PropertyGroup>
                <ReadInB>$(MissingInImportedB)</ReadInB>
              </PropertyGroup>
            </Project>
            """);
        TransientTestFile projectA = env.CreateFile(folderA, "A.csproj", """
            <Project>
              <Import Project="Imported.props" />
              <Target Name="Build" />
            </Project>
            """);
        TransientTestFile projectB = env.CreateFile(folderB, "B.csproj", """
            <Project>
              <Import Project="Imported.props" />
              <Target Name="Build" />
            </Project>
            """);

        MockLogger logger = new(_output);
        using (var buildManager = new BuildManager())
        {
            buildManager.BeginBuild(new BuildParameters
            {
                Loggers = [logger],
                IsBuildCheckEnabled = true,
                DisableInProcNode = false,
                EnableNodeReuse = false,
                ShutdownInProcNodeOnBuildFinish = true,
            });

            try
            {
                buildManager.BuildRequest(new BuildRequestData(projectA.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
                buildManager.BuildRequest(new BuildRequestData(projectB.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
            }
            finally
            {
                buildManager.EndBuild();
            }
        }

        logger.Warnings.Where(w => w.Code == "BC0201" && w.Message != null && w.Message.Contains("MissingInImportedA")).ShouldBeEmpty();
        logger.Warnings.ShouldContain(w => w.Code == "BC0201" && w.Message != null && w.Message.Contains("MissingInImportedB"));
    }

    [Fact]
    public void DifferingBC0201AndBC0202ScopesTrackUninitializedReadsIndependently()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folderBroad201 = env.CreateFolder();
        TransientTestFolder folderBroad202 = env.CreateFolder();

        // Case 1: BC0201=all, BC0202=project_file
        // - DefinedInImport: read undefined in import, then defined non-empty in import -> neither BC0201 nor BC0202.
        // - ReadInBoth: read undefined in import AND in project, never defined -> single BC0201 (no duplicate).
        env.CreateFile(folderBroad201, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0201.scope = all
            build_check.BC0202.severity = warning
            build_check.BC0202.scope = project_file
            """);
        env.CreateFile(folderBroad201, "Imported.props", """
            <Project>
              <PropertyGroup>
                <UseDefined>$(DefinedInImport)</UseDefined>
                <DefinedInImport>value</DefinedInImport>
                <UseBothImport>$(ReadInBoth)</UseBothImport>
              </PropertyGroup>
            </Project>
            """);
        TransientTestFile projectBroad201 = env.CreateFile(folderBroad201, "Broad201.csproj", """
            <Project>
              <Import Project="Imported.props" />
              <PropertyGroup>
                <UseBothProject>$(ReadInBoth)</UseBothProject>
              </PropertyGroup>
              <Target Name="Build" />
            </Project>
            """);

        // Case 2: BC0201=project_file, BC0202=all
        // - ReadProjectThenImport: read undefined in project, then in import, never defined -> BC0201 must still fire.
        env.CreateFile(folderBroad202, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0201.scope = project_file
            build_check.BC0202.severity = warning
            build_check.BC0202.scope = all
            """);
        env.CreateFile(folderBroad202, "Imported.props", """
            <Project>
              <PropertyGroup>
                <UseSecond>$(ReadProjectThenImport)</UseSecond>
              </PropertyGroup>
            </Project>
            """);
        TransientTestFile projectBroad202 = env.CreateFile(folderBroad202, "Broad202.csproj", """
            <Project>
              <PropertyGroup>
                <UseFirst>$(ReadProjectThenImport)</UseFirst>
              </PropertyGroup>
              <Import Project="Imported.props" />
              <Target Name="Build" />
            </Project>
            """);

        MockLogger logger = new(_output);
        using (var buildManager = new BuildManager())
        {
            buildManager.BeginBuild(new BuildParameters
            {
                Loggers = [logger],
                IsBuildCheckEnabled = true,
                DisableInProcNode = false,
                EnableNodeReuse = false,
                ShutdownInProcNodeOnBuildFinish = true,
            });

            try
            {
                buildManager.BuildRequest(new BuildRequestData(projectBroad201.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
                buildManager.BuildRequest(new BuildRequestData(projectBroad202.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
            }
            finally
            {
                buildManager.EndBuild();
            }
        }

        logger.Warnings.Where(w => w.Message != null && w.Message.Contains("DefinedInImport")).ShouldBeEmpty();
        logger.Warnings.Count(w => w.Code == "BC0201" && w.Message != null && w.Message.Contains("ReadInBoth")).ShouldBe(1);
        logger.Warnings.Count(w => w.Code == "BC0201" && w.Message != null && w.Message.Contains("ReadProjectThenImport")).ShouldBe(1);
    }
}
