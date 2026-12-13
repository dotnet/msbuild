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

public class PropertiesUsageCheckOutOfScopeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void OutOfScopeUninitializedReadDoesNotLeakBC0202IntoNextProject()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folder = env.CreateFolder();
        env.CreateFile(folder, ".editorconfig", """
            root = true
            [*]
            build_check.BC0201.severity = warning
            build_check.BC0202.severity = warning
            build_check.BC0202.scope = project_file
            """);
        // Simulates NuGet.Build.Tasks.Pack.targets reading $(Description) from an out-of-scope import.
        TransientTestFile sharedTargets = env.CreateFile(folder, "Shared.targets", """
            <Project>
              <PropertyGroup>
                <PackageDescription Condition="'$(PackageDescription)' == ''">$(Description)</PackageDescription>
              </PropertyGroup>
            </Project>
            """);
        // Project 1 does not define Description, so Shared.targets records an out-of-scope uninitialized read.
        TransientTestFile project1 = env.CreateFile(folder, "First.csproj", $"""
            <Project>
              <Import Project="{sharedTargets.Path}" />
              <Target Name="Build" />
            </Project>
            """);
        // Project 2 defines Description BEFORE importing Shared.targets, so it has no BC0202 violation.
        TransientTestFile project2 = env.CreateFile(folder, "Second.csproj", $"""
            <Project>
              <PropertyGroup>
                <Description>Valid package description</Description>
              </PropertyGroup>
              <Import Project="{sharedTargets.Path}" />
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
                buildManager.BuildRequest(new BuildRequestData(project1.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
                buildManager.BuildRequest(new BuildRequestData(project2.Path, new Dictionary<string, string?>(), MSBuildConstants.CurrentToolsVersion, ["Build"], null))
                    .OverallResult.ShouldBe(BuildResultCode.Success);
            }
            finally
            {
                buildManager.EndBuild();
            }
        }

        logger.Warnings.Where(w => w.Code == "BC0202").ShouldBeEmpty();
    }
}
