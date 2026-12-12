// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Construction;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;
using static Microsoft.Build.Experimental.BuildCheck.Infrastructure.BuildCheckManagerProvider;

namespace Microsoft.Build.BuildCheck.UnitTests;

public class ProjectImportedCheckDataTests : IDisposable
{
    private sealed class TestImportCheck : Check
    {
        public static readonly CheckRule SupportedRule = new(
            "IMPORT001",
            "Import probe",
            "Import probe",
            "Observed {0}.",
            new CheckConfiguration { Severity = CheckResultSeverity.Warning, EvaluationCheckScope = EvaluationCheckScope.All });

        public override string FriendlyName => "MSBuild.TestImportCheck";

        public override IReadOnlyList<CheckRule> SupportedRules { get; } = [SupportedRule];

        public List<string> ObservedImports { get; } = [];

        public override void Initialize(ConfigurationContext configurationContext)
        {
        }

        public override void RegisterActions(IBuildCheckRegistrationContext registrationContext)
            => registrationContext.RegisterProjectImportedAction(ProjectImportedAction);

        private void ProjectImportedAction(BuildCheckDataContext<ProjectImportedCheckData> context)
        {
            string importedPath = context.Data.ImportedProjectFileFullPath;
            ObservedImports.Add(importedPath);
            if (string.Equals(Path.GetFileName(importedPath), "Shared.props", StringComparison.OrdinalIgnoreCase))
            {
                context.ReportResult(BuildCheckResult.Create(
                    SupportedRule,
                    ElementLocation.Create(importedPath),
                    Path.GetFileName(importedPath)));
            }
        }
    }

    private readonly ITestOutputHelper _output;
    private static TestImportCheck? s_testCheck;

    public ProjectImportedCheckDataTests(ITestOutputHelper output)
    {
        _output = output;

        BuildCheckManager.s_testFactoriesPerDataSource =
        [
            // BuildCheckDataSource.EventArgs
            [
                new([TestImportCheck.SupportedRule.Id], true, () => s_testCheck = new TestImportCheck()),
            ],
            // BuildCheckDataSource.Execution
            [],
        ];
    }

    public void Dispose()
    {
        BuildCheckManager.s_testFactoriesPerDataSource = null;
        s_testCheck = null;
    }

    [Fact]
    public void ProjectImportedCallbackReceivesImportsWithoutBinlogOrEnvVar()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDLOGIMPORTS", null);
        bool originalLogProjectImports = Traits.Instance.EscapeHatches.LogProjectImports;
        Traits.Instance.EscapeHatches.LogProjectImports = false;

        try
        {
            Traits.Instance.EscapeHatches.LogProjectImports.ShouldBeFalse("precondition: global import logging must be off");

            TransientTestFolder folder = env.CreateFolder();
            TransientTestFile sharedProps = env.CreateFile(folder, "Shared.props", "<Project />");
            TransientTestFile projectFile = env.CreateFile(folder, "Fixture.csproj", """
                <Project>
                  <Import Project="Shared.props" />
                  <Target Name="Probe" />
                </Project>
                """);

            MockLogger logger = new(_output);
            using (var buildManager = new BuildManager())
            {
                BuildParameters parameters = new()
                {
                    Loggers = [logger],
                    IsBuildCheckEnabled = true,
                    DisableInProcNode = false,
                    EnableNodeReuse = false,
                    ShutdownInProcNodeOnBuildFinish = true,
                };
                BuildRequestData request = new(
                    projectFile.Path,
                    new Dictionary<string, string?>(),
                    MSBuildConstants.CurrentToolsVersion,
                    ["Probe"],
                    null,
                    BuildRequestDataFlags.None);

                BuildResult result = buildManager.Build(parameters, request);
                result.OverallResult.ShouldBe(BuildResultCode.Success);
            }

            s_testCheck.ShouldNotBeNull();
            s_testCheck.ObservedImports.ShouldContain(p => string.Equals(p, sharedProps.Path, StringComparison.OrdinalIgnoreCase));
            logger.Warnings.ShouldContain(w => w.Code == "IMPORT001");
            Traits.Instance.EscapeHatches.LogProjectImports.ShouldBeFalse("BuildCheck must not mutate global Traits.LogProjectImports");
        }
        finally
        {
            Traits.Instance.EscapeHatches.LogProjectImports = originalLogProjectImports;
        }
    }
}
