// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnostics.Windows;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using MSBuild.Benchmarks;
using static MSBuild.Benchmarks.Extensions;

var argList = new List<string>(args);

ParseAndRemoveBooleanParameter(argList, "--collect-etw", out bool collectEtw);
ParseAndRemoveBooleanParameter(argList, "--disable-ngen", out bool disableNGen);
ParseAndRemoveBooleanParameter(argList, "--disable-inlining", out bool disableJitInlining);
ParseAndRemoveBooleanParameter(argList, "--enforce-power-plan", out bool enforcePowerPlan);
ParseAndRemoveBooleanParameter(argList, "--verbose", out bool verbose);

bool useTerminalUi = !verbose
    && !Debugger.IsAttached
    && !Console.IsOutputRedirected
    && !HasInformationalArguments(argList);

using BenchmarkTerminalDisplay? terminalDisplay = useTerminalUi
    ? new BenchmarkTerminalDisplay()
    : null;

return BenchmarkSwitcher
    .FromAssembly(typeof(Program).Assembly)
    .Run([.. argList], GetConfig(collectEtw, disableNGen, disableJitInlining, enforcePowerPlan, terminalDisplay))
    .ToExitCode();

static IConfig GetConfig(
    bool collectEtw,
    bool disableNGen,
    bool disableJitInlining,
    bool enforcePowerPlan,
    BenchmarkTerminalDisplay? terminalDisplay)
{
    if (Debugger.IsAttached)
    {
        return new DebugInProcessConfig();
    }

    IConfig config = terminalDisplay is not null
        ? CreateTerminalUiConfig(terminalDisplay)
        : DefaultConfig.Instance;

    if (collectEtw)
    {
        config = config.AddDiagnoser(new EtwProfiler());
    }

    // Use a mutator for settings that should apply to all jobs
    // (default or CLI-specified like --job short).
    Job overrides = new();

    // Dedicated benchmark machines should use a stable power plan. Leave the host unchanged by
    // default, but allow BenchmarkDotNet to temporarily select High Performance when requested.
    if (!enforcePowerPlan)
    {
        overrides = overrides.DontEnforcePowerPlan();
    }

    if (disableNGen)
    {
        overrides = overrides
            .WithEnvironmentVariable("COMPlus_ZapDisable", "1")
            .WithEnvironmentVariable("COMPlus_ReadyToRun", "0")
            .WithEnvironmentVariable("DOTNET_ReadyToRun", "0");
    }

    if (disableJitInlining)
    {
        overrides = overrides
            .WithEnvironmentVariable("COMPlus_JitNoInline", "1")
            .WithEnvironmentVariable("DOTNET_JitNoInline", "1");
    }

    // DllGatherer redirects every project reference to one output directory. The Tasks project also builds
    // netstandard2.0 reference-only Framework and Utilities assemblies for RoslynCodeTaskFactory, which can
    // overwrite the current-TFM implementations and cause the generated benchmark executable to fail loading them.
    overrides = overrides.WithMsBuildArguments("/p:SkipNetstandardRefAssembliesForBenchmarks=true");

    config = config.AddJob(overrides.AsMutator());

    return config;
}

static ManualConfig CreateTerminalUiConfig(BenchmarkTerminalDisplay terminalDisplay)
{
    IConfig defaultConfig = DefaultConfig.Instance;
    ManualConfig config = ManualConfig.CreateEmpty();

    config.AddColumnProvider([.. defaultConfig.GetColumnProviders()]);
    config.AddExporter([.. defaultConfig.GetExporters()]);
    config.AddAnalyser([.. defaultConfig.GetAnalysers()]);
    config.AddValidator([.. defaultConfig.GetValidators()]);
    config.AddLogger([.. defaultConfig.GetLoggers().Where(logger => logger is not ConsoleLogger)]);
    config.AddDiagnoser([.. defaultConfig.GetDiagnosers()]);
    config.AddJob([.. defaultConfig.GetJobs()]);
    config.AddHardwareCounters([.. defaultConfig.GetHardwareCounters()]);
    config.AddFilter([.. defaultConfig.GetFilters()]);
    config.AddLogicalGroupRules([.. defaultConfig.GetLogicalGroupRules()]);
    config.AddEventProcessor([.. defaultConfig.GetEventProcessors()]);
    config.WithOptions(defaultConfig.Options);
    config.WithUnionRule(defaultConfig.UnionRule);

    if (defaultConfig.Orderer is not null)
    {
        config.WithOrderer(defaultConfig.Orderer);
    }

    if (defaultConfig.CategoryDiscoverer is not null)
    {
        config.WithCategoryDiscoverer(defaultConfig.CategoryDiscoverer);
    }

    if (defaultConfig.SummaryStyle is not null)
    {
        config.WithSummaryStyle(defaultConfig.SummaryStyle);
    }

    config.AddLogger(terminalDisplay);
    config.AddEventProcessor(terminalDisplay.EventProcessor);

    return config;
}

static bool HasInformationalArguments(List<string> argsList)
{
    foreach (string arg in argsList)
    {
        if (arg is "--help" or "-h" or "--list" or "--info" or "--version")
        {
            return true;
        }
    }

    return false;
}

static void ParseAndRemoveBooleanParameter(List<string> argsList, string parameter, out bool parameterValue)
{
    int parameterIndex = argsList.IndexOf(parameter);

    if (parameterIndex != -1)
    {
        argsList.RemoveAt(parameterIndex);

        parameterValue = true;
    }
    else
    {
        parameterValue = false;
    }
}
