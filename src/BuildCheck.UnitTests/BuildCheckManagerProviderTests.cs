// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.BuildCheck.Infrastructure;
using Microsoft.Build.Construction;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Experimental.BuildCheck.Acquisition;
using Microsoft.Build.Experimental.BuildCheck.Infrastructure;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;
using static Microsoft.Build.Experimental.BuildCheck.Infrastructure.BuildCheckManagerProvider;

namespace Microsoft.Build.BuildCheck.UnitTests;

public class BuildCheckManagerTests : IDisposable
{
    private readonly IBuildCheckManager _testedInstance;
    private readonly ILoggingService _loggingService;
    private readonly MockLogger _logger;
    private readonly ITestOutputHelper _output;

    public BuildCheckManagerTests(ITestOutputHelper output)
    {
        _output = output;
        _loggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
        _logger = new MockLogger(output);
        _loggingService.RegisterLogger(_logger);
        _testedInstance = new BuildCheckManager();
    }

    [Theory]
    [InlineData(true, new[] { "Custom check rule: 'Rule1' has been registered successfully.", "Custom check rule: 'Rule2' has been registered successfully." })]
    [InlineData(false, new[] { "Failed to register the custom check: 'DummyPath'." })]
    public void ProcessCheckAcquisitionTest(bool isCheckRuleExist, string[] expectedMessages)
    {
        MockConfigurationProvider();
        MockBuildCheckAcquisition(isCheckRuleExist);
        MockEnabledDataSourcesDefinition();

        _testedInstance.ProcessCheckAcquisition(new CheckAcquisitionData("DummyPath", "ProjectPath"), new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 3, 4, 5, 6, 7)));

        _logger.AllBuildEvents.Where(be => be.GetType() == typeof(BuildMessageEventArgs)).Select(be => be.Message).ToArray()
            .ShouldBeEquivalentTo(expectedMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessCheckAcquisitionRunsCustomCheck(bool enableBuildExecution)
    {
        using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
        TransientTestFolder folder = testEnvironment.CreateFolder(createFolder: true);
        TransientTestFile project = testEnvironment.CreateFile(folder, "test.proj", "<Project />");
        testEnvironment.CreateFile(folder, ".editorconfig", """
            root = true

            [*.proj]
            build_check.X01235.severity = warning
            """);

        _testedInstance.SetDataSource(BuildCheckDataSource.EventArgs);
        if (enableBuildExecution)
        {
            _testedInstance.SetDataSource(BuildCheckDataSource.BuildExecution);
        }

        var dispatcher = new EventArgsDispatcher();
        var logger = new MockLogger(testEnvironment.Output);
        logger.Initialize(dispatcher);
        var eventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7);
        var checkContext = new CheckDispatchingContext(dispatcher, eventContext);
        var evaluationFinished = new ProjectEvaluationFinishedEventArgs
        {
            ProjectFile = project.Path,
            BuildEventContext = eventContext,
        };

        logger.WarningCount.ShouldBe(0);
        _testedInstance.ProcessCheckAcquisition(
            new CheckAcquisitionData(Path.Combine(AppContext.BaseDirectory, "CustomCheck.dll"), project.Path), checkContext);
        _testedInstance.ProcessEvaluationFinishedEventArgs(checkContext, evaluationFinished);

        BuildWarningEventArgs warning = logger.Warnings.ShouldHaveSingleItem();
        warning.Code.ShouldBe("X01235");
        warning.Message.ShouldBe("Message format: Argument for the message format");
        logger.AllBuildEvents.ShouldNotContain(e => e is BuildCheckAcquisitionEventArgs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessCheckAcquisitionWithoutEventArgsForwardsToCentralNode(bool enableBuildExecution)
    {
        if (enableBuildExecution)
        {
            _testedInstance.SetDataSource(BuildCheckDataSource.BuildExecution);
        }

        var acquisitionData = new CheckAcquisitionData("DummyPath", "ProjectPath");
        var eventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7);
        _logger.AllBuildEvents.ShouldBeEmpty();

        _testedInstance.ProcessCheckAcquisition(acquisitionData, new CheckLoggingContext(_loggingService, eventContext));

        var acquisitionEvent = _logger.AllBuildEvents.ShouldHaveSingleItem().ShouldBeOfType<BuildCheckAcquisitionEventArgs>();
        acquisitionEvent.AcquisitionPath.ShouldBe(acquisitionData.AssemblyPath);
        acquisitionEvent.ProjectPath.ShouldBe(acquisitionData.ProjectPath);
        acquisitionEvent.BuildEventContext.ShouldBeSameAs(eventContext);
    }

    public void Dispose()
    {
        _testedInstance.Shutdown();
        _loggingService.ShutdownComponent();
    }

    [Theory]
    [InlineData("warning", "warning", 2, 0)]
    [InlineData("none", "warning", 1, 0)]
    [InlineData("warning", "error", 1, 1)]
    [InlineData("warning", "none", 1, 0)]
    public void RepeatedAcquisitionRunsOncePerProject(
        string firstSeverity, string secondSeverity, int expectedWarnings, int expectedErrors)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        var folder = env.CreateFolder(createFolder: true);
        env.CreateFile(folder, ".editorconfig", $"""
            root = true

            [first.csproj]
            build_check.X01235.severity = {firstSeverity}

            [second.csproj]
            build_check.X01235.severity = {secondSeverity}
            """);
        string first = env.CreateFile(folder, "first.csproj", "<Project />").Path;
        string second = env.CreateFile(folder, "second.csproj", "<Project />").Path;
        _testedInstance.SetDataSource(BuildCheckDataSource.EventArgs);
        _testedInstance.SetDataSource(BuildCheckDataSource.BuildExecution);

        _logger.Warnings.Where(w => w.Code == "X01235").ShouldBeEmpty();
        _logger.Errors.Where(e => e.Code == "X01235").ShouldBeEmpty();

        AcquireAndEvaluate(first, 1);
        _logger.Warnings.Count(w => w.Code == "X01235").ShouldBe(firstSeverity == "warning" ? 1 : 0);
        _logger.Errors.Where(e => e.Code == "X01235").ShouldBeEmpty();

        AcquireAndEvaluate(second, 2);
        _logger.Warnings.Count(w => w.Code == "X01235").ShouldBe(expectedWarnings);
        _logger.Errors.Count(e => e.Code == "X01235").ShouldBe(expectedErrors);

        void AcquireAndEvaluate(string projectPath, int evaluationId)
        {
            var context = new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, evaluationId, evaluationId, BuildEventContext.InvalidProjectContextId, 6, 7));
            _testedInstance.ProcessCheckAcquisition(new CheckAcquisitionData(Path.Combine(AppContext.BaseDirectory, "CustomCheck.dll"), projectPath), context);
            _testedInstance.ProcessEvaluationFinishedEventArgs(context, new ProjectEvaluationFinishedEventArgs
            {
                ProjectFile = projectPath,
                BuildEventContext = context.BuildEventContext,
            });
        }
    }

    [Theory]
    [InlineData("none", "warning", 1, 0, 0)]
    [InlineData("suggestion", "warning", 1, 0, 1)]
    public void OverlappingProjectEvaluationsHonorPerProjectConfiguration(
        string firstSeverity,
        string secondSeverity,
        int expectedWarnings,
        int expectedErrors,
        int expectedMessages)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folderA = env.CreateFolder();
        TransientTestFolder folderB = env.CreateFolder();
        env.CreateFile(folderA, ".editorconfig", $"""
            root = true
            [*]
            build_check.X01235.severity = {firstSeverity}
            """);
        env.CreateFile(folderB, ".editorconfig", $"""
            root = true
            [*]
            build_check.X01235.severity = {secondSeverity}
            """);
        string projectA = env.CreateFile(folderA, "A.csproj", "<Project />").Path;
        string projectB = env.CreateFile(folderB, "B.csproj", "<Project />").Path;
        string checkAssembly = Path.Combine(AppContext.BaseDirectory, "CustomCheck.dll");

        _testedInstance.SetDataSource(BuildCheckDataSource.EventArgs);

        var contextA = new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 1, 1, BuildEventContext.InvalidProjectContextId, 6, 7));
        var contextB = new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 2, 2, BuildEventContext.InvalidProjectContextId, 6, 7));

        // Project A starts and acquires the check first (disabled or different severity), then pauses while B runs.
        _testedInstance.ProcessProjectEvaluationStarted(BuildCheckDataSource.EventArgs, contextA, projectA);
        _testedInstance.ProcessCheckAcquisition(new CheckAcquisitionData(checkAssembly, projectA), contextA);

        // Project B acquires and finishes evaluation while A is still in flight.
        _testedInstance.ProcessProjectEvaluationStarted(BuildCheckDataSource.EventArgs, contextB, projectB);
        _testedInstance.ProcessCheckAcquisition(new CheckAcquisitionData(checkAssembly, projectB), contextB);
        _testedInstance.ProcessEvaluationFinishedEventArgs(contextB, new ProjectEvaluationFinishedEventArgs
        {
            ProjectFile = projectB,
            BuildEventContext = contextB.BuildEventContext,
        });

        // Project A finishes evaluation after B materialized the check.
        _testedInstance.ProcessEvaluationFinishedEventArgs(contextA, new ProjectEvaluationFinishedEventArgs
        {
            ProjectFile = projectA,
            BuildEventContext = contextA.BuildEventContext,
        });

        _testedInstance.StartProjectRequest(new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 2, 2, BuildEventContext.InvalidProjectContextId, 6, 7)), projectB);
        _testedInstance.StartProjectRequest(new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 1, 1, BuildEventContext.InvalidProjectContextId, 6, 7)), projectA);

        _logger.Warnings.Count(w => w.Code == "X01235").ShouldBe(expectedWarnings);
        _logger.Warnings.Where(w => w.Code == "X01235").Select(w => w.BuildEventContext!.EvaluationId).ShouldBe([2]);
        _logger.Errors.Count(e => e.Code == "X01235").ShouldBe(expectedErrors);
        _logger.BuildMessageEvents.Count(m => m.Code == "X01235").ShouldBe(expectedMessages);
        if (expectedMessages > 0)
        {
            _logger.BuildMessageEvents.Where(m => m.Code == "X01235").Select(m => m.BuildEventContext!.EvaluationId).ShouldBe([1]);
        }
    }

    [Fact]
    public void OverlappingProjectEvaluationValidatesCustomConfigurationData()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folderA = env.CreateFolder();
        TransientTestFolder folderB = env.CreateFolder();
        env.CreateFile(folderA, ".editorconfig", """
            root = true
            [*]
            build_check.X01234.severity = none
            build_check.X01234.setmessage = fromA
            """);
        env.CreateFile(folderB, ".editorconfig", """
            root = true
            [*]
            build_check.X01234.severity = warning
            build_check.X01234.setmessage = fromB
            """);
        string projectA = env.CreateFile(folderA, "A.csproj", "<Project />").Path;
        string projectB = env.CreateFile(folderB, "B.csproj", "<Project />").Path;
        string checkAssembly = Path.Combine(AppContext.BaseDirectory, "CustomCheck.dll");

        _testedInstance.SetDataSource(BuildCheckDataSource.EventArgs);

        var contextA = new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 1, 1, BuildEventContext.InvalidProjectContextId, 6, 7));
        var contextB = new CheckLoggingContext(_loggingService, new BuildEventContext(1, 2, 2, 2, BuildEventContext.InvalidProjectContextId, 6, 7));

        _testedInstance.ProcessProjectEvaluationStarted(BuildCheckDataSource.EventArgs, contextA, projectA);
        _testedInstance.ProcessCheckAcquisition(new CheckAcquisitionData(checkAssembly, projectA), contextA);

        _testedInstance.ProcessProjectEvaluationStarted(BuildCheckDataSource.EventArgs, contextB, projectB);
        _testedInstance.ProcessCheckAcquisition(new CheckAcquisitionData(checkAssembly, projectB), contextB);
        _testedInstance.ProcessEvaluationFinishedEventArgs(contextB, new ProjectEvaluationFinishedEventArgs
        {
            ProjectFile = projectB,
            BuildEventContext = contextB.BuildEventContext,
        });

        _testedInstance.ProcessEvaluationFinishedEventArgs(contextA, new ProjectEvaluationFinishedEventArgs
        {
            ProjectFile = projectA,
            BuildEventContext = contextA.BuildEventContext,
        });

        _logger.Warnings.ShouldContain(w => w.Message != null && w.Message.Contains("Custom configuration should be equal between projects"));
    }

    private void MockBuildCheckAcquisition(bool isCheckRuleExist) => MockField("_acquisitionModule", new BuildCheckAcquisitionModuleMock(isCheckRuleExist));

    private void MockEnabledDataSourcesDefinition() => MockField("_enabledDataSources", new[] { true, true });

    private void MockConfigurationProvider() => MockField("_configurationProvider", new ConfigurationProviderMock());

    private void MockField(string fieldName, object mockedValue)
    {
        var mockedField = _testedInstance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        if (mockedField != null)
        {
            mockedField.SetValue(_testedInstance, mockedValue);
        }
    }
}

internal sealed class ConfigurationProviderMock : IConfigurationProvider
{
    public void CheckCustomConfigurationDataValidity(string projectFullPath, string ruleId) { }

    public CustomConfigurationData[] GetCustomConfigurations(string projectFullPath, IReadOnlyList<string> ruleIds) => [];

    public CheckConfigurationEffective[] GetMergedConfigurations(string projectFullPath, Check check) => [];

    public CheckConfigurationEffective[] GetMergedConfigurations(CheckConfiguration[] userConfigs, Check check) => [];

    public CheckConfiguration[] GetUserConfigurations(string projectFullPath, IReadOnlyList<string> ruleIds) => [];
}

internal sealed class BuildCheckAcquisitionModuleMock : IBuildCheckAcquisitionModule
{
    private readonly bool _isCheckRuleExistForTest = true;

    internal BuildCheckAcquisitionModuleMock(bool isCheckRuleExistForTest) => _isCheckRuleExistForTest = isCheckRuleExistForTest;

    public List<CheckFactory> CreateCheckFactories(CheckAcquisitionData checkAcquisitionData, ICheckContext checkContext)
        => _isCheckRuleExistForTest
        ? new List<CheckFactory>() { () => new CheckRuleMock("Rule1"), () => new CheckRuleMock("Rule2") }
        : new List<CheckFactory>();
}

internal sealed class CheckRuleMock : Check
{
    public static CheckRule SupportedRule = new CheckRule(
        "X01234",
        "Title",
        "Description",
        "Message format: {0}",
        new CheckConfiguration());

    internal CheckRuleMock(string friendlyName)
    {
        FriendlyName = friendlyName;
    }

    public override string FriendlyName { get; }

    public override IReadOnlyList<CheckRule> SupportedRules { get; } = new List<CheckRule>() { SupportedRule };

    public override void Initialize(ConfigurationContext configurationContext)
    {
        // configurationContext to be used only if check needs external configuration data.
    }

    public override void RegisterActions(IBuildCheckRegistrationContext registrationContext)
    {
        registrationContext.RegisterEvaluatedPropertiesAction(EvaluatedPropertiesAction);
    }

    private void EvaluatedPropertiesAction(BuildCheckDataContext<EvaluatedPropertiesCheckData> context)
    {
        context.ReportResult(BuildCheckResult.Create(
            SupportedRule,
            ElementLocation.Empty,
            "Argument for the message format"));
    }
}
