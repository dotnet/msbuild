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
}
