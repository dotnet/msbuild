// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Construction;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Framework;
using Microsoft.Build.Graph;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;
using static Microsoft.Build.Experimental.BuildCheck.Infrastructure.BuildCheckManagerProvider;

namespace Microsoft.Build.BuildCheck.UnitTests;

public class GraphBuildCheckTests : IDisposable
{
    private sealed class GraphErrorCheck : Check
    {
        public static readonly CheckRule SupportedRule = new(
            "REPRO001",
            "GraphError",
            "Graph error repro",
            "BuildCheck error for {0}",
            new CheckConfiguration
            {
                Severity = CheckResultSeverity.Error,
                EvaluationCheckScope = EvaluationCheckScope.All,
            });

        public override string FriendlyName => nameof(GraphErrorCheck);

        public override IReadOnlyList<CheckRule> SupportedRules { get; } = [SupportedRule];

        public override void Initialize(ConfigurationContext configurationContext)
        {
        }

        public override void RegisterActions(IBuildCheckRegistrationContext registrationContext)
            => registrationContext.RegisterEvaluatedPropertiesAction(data =>
            {
                if (string.Equals(Path.GetFileName(data.Data.ProjectFilePath), "Graph.csproj", StringComparison.OrdinalIgnoreCase))
                {
                    data.ReportResult(BuildCheckResult.Create(
                        SupportedRule,
                        ElementLocation.Create(data.Data.ProjectFilePath, 1, 1),
                        Path.GetFileName(data.Data.ProjectFilePath)));
                }
            });
    }

    private readonly ITestOutputHelper _output;

    public GraphBuildCheckTests(ITestOutputHelper output)
    {
        _output = output;

        BuildCheckManager.s_testFactoriesPerDataSource =
        [
            // BuildCheckDataSource.EventArgs
            [
                new([GraphErrorCheck.SupportedRule.Id], true, () => new GraphErrorCheck()),
            ],
            // BuildCheckDataSource.Execution
            [],
        ];
    }

    public void Dispose()
    {
        BuildCheckManager.s_testFactoriesPerDataSource = null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GraphBuildResultFailsAfterBuildCheckEvaluationError(bool buildGraph)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folder = env.CreateFolder();
        TransientTestFile failingProject = env.CreateFile(folder, "Graph.csproj", """
            <Project>
              <Target Name="Build" />
            </Project>
            """);
        TransientTestFile healthyProject = env.CreateFile(folder, "Healthy.csproj", """
            <Project>
              <Target Name="Build" />
            </Project>
            """);

        MockLogger logger = new(_output);
        GraphBuildResult graphResult;
        using (var buildManager = new BuildManager())
        {
            buildManager.BeginBuild(new BuildParameters
            {
                Loggers = [logger],
                IsBuildCheckEnabled = true,
                MaxNodeCount = 1,
                EnableNodeReuse = false,
                ShutdownInProcNodeOnBuildFinish = true,
            });

            try
            {
                var request = new GraphBuildRequestData(
                    [
                        new ProjectGraphEntryPoint(failingProject.Path, new Dictionary<string, string>()),
                        new ProjectGraphEntryPoint(healthyProject.Path, new Dictionary<string, string>()),
                    ],
                    ["Build"],
                    hostServices: null,
                    BuildRequestDataFlags.None,
                    new GraphBuildOptions { Build = buildGraph });

                graphResult = buildManager.BuildRequest(request);
            }
            finally
            {
                buildManager.EndBuild();
            }
        }

        logger.Errors.ShouldContain(e => e.Code == "REPRO001");
        graphResult.OverallResult.ShouldBe(BuildResultCode.Failure);
        logger.BuildFinishedEvents.ShouldHaveSingleItem().Succeeded.ShouldBeFalse();

        graphResult.ResultsByNode.Count.ShouldBe(buildGraph ? 2 : 0);
    }
}
