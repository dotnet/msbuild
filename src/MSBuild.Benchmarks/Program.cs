// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.ConsoleArguments;
using BenchmarkDotNet.ConsoleArguments.ListBenchmarks;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Diagnostics.Windows;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using MSBuild.Benchmarks;
using static MSBuild.Benchmarks.Extensions;

var argList = new List<string>(args);

// Deterministic allocation A/B harness for the BuildEventArgsWriter NameValueList change.
// Runs a fixed matrix of workloads and prints machine-readable results plus assembly provenance.
// This path is intentionally independent of BenchmarkDotNet so the exact-parent vs fixed
// allocation delta can be measured deterministically and reproducibly. Scoped to .NET (Core);
// the harness uses .NET 5+ APIs and is excluded on net472 (see BinlogAllocationHarness.cs).
#if NET
if (argList.Remove("--alloc-harness"))
{
    return MSBuild.Benchmarks.AllocHarnessRunner.Run(argList);
}
#endif

ParseAndRemoveBooleanParameter(argList, "--collect-etw", out bool collectEtw);
ParseAndRemoveBooleanParameter(argList, "--disable-ngen", out bool disableNGen);
ParseAndRemoveBooleanParameter(argList, "--disable-inlining", out bool disableJitInlining);
ParseAndRemoveBooleanParameter(argList, "--enforce-power-plan", out bool enforcePowerPlan);
ParseAndRemoveBooleanParameter(argList, "--no-memory", out bool noMemory);
ParseAndRemoveBooleanParameter(argList, "--two-pass", out bool twoPass);
ParseAndRemoveBooleanParameter(argList, "--verbose", out bool verbose);

bool informational = HasInformationalArguments(argList);
bool useTerminalUi = !verbose && !Debugger.IsAttached && !Console.IsOutputRedirected && !informational;

using BenchmarkTerminalDisplay? terminalDisplay = useTerminalUi
    ? new BenchmarkTerminalDisplay(twoPass)
    : null;

IConfig benchmarkConfig = GetConfig(collectEtw, disableNGen, disableJitInlining, enforcePowerPlan, noMemory || twoPass, terminalDisplay);

if (twoPass && !informational)
{
    ILogger logger = terminalDisplay is not null ? terminalDisplay : ConsoleLogger.Default;
    return RunTwoPass([.. argList], benchmarkConfig, logger);
}

return BenchmarkSwitcher
    .FromAssembly(typeof(Program).Assembly)
    .Run([.. argList], benchmarkConfig)
    .ToExitCode();

static int RunTwoPass(string[] benchmarkArgs, IConfig config, ILogger logger)
{
    var (success, parsedConfig, options) = ConfigParser.Parse(benchmarkArgs, logger, config);
    if (!success || parsedConfig is null || options is null)
    {
        return 1;
    }

    var assembly = typeof(Program).Assembly;
    if (options.PrintInformation || options.ListBenchmarkCaseMode != ListBenchmarkCaseMode.Disabled)
    {
        return BenchmarkSwitcher.FromAssembly(assembly).Run(benchmarkArgs).ToExitCode();
    }

    if (Debugger.IsAttached || options.RunInProcess)
    {
        logger.WriteLineError("TwoPass requires out-of-process jobs. Run without a debugger or --inProcess.");
        return 1;
    }

    if (options.UseMemoryDiagnoser || options.ApplesToApples)
    {
        logger.WriteLineError("TwoPass configures its own timing and allocation jobs. Remove --memory or --apples.");
        return 1;
    }

    var (valid, types) = TypeFilter.GetTypesWithRunnableBenchmarks([], [assembly], logger);
    if (!valid)
    {
        return 1;
    }

    BenchmarkRunInfo[] runs = TypeFilter.Filter(ManualConfig.Union(config, parsedConfig), types);
    if (runs.Length == 0)
    {
        logger.WriteLineError("No benchmarks match the requested filters.");
        return 1;
    }

    int timingLaunchCount = options.LaunchCount ?? 3;
    var allocationConfigs = new Dictionary<ImmutableConfig, ImmutableConfig>();
    // Keep both passes in the same build partition by changing only execution settings.
    for (int i = 0; i < runs.Length; i++)
    {
        BenchmarkRunInfo run = runs[i];
        var pairedCases = new BenchmarkCase[2 * run.BenchmarksCases.Length];
        int next = 0;
        foreach (BenchmarkCase benchmark in run.BenchmarksCases)
        {
            if (!allocationConfigs.TryGetValue(benchmark.Config, out ImmutableConfig? allocationConfig))
            {
                allocationConfig = benchmark.Config.AddDiagnoser(MemoryDiagnoser.Default).CreateImmutableConfig();
                allocationConfigs.Add(benchmark.Config, allocationConfig);
            }

            Job timing = benchmark.Job.WithLaunchCount(timingLaunchCount).WithId("Timing").Freeze();
            Job allocations = benchmark.Job.WithLaunchCount(1).WithId("Allocations").Freeze();
            pairedCases[next++] = BenchmarkCase.Create(benchmark.Descriptor, timing, benchmark.Parameters, benchmark.Config);
            pairedCases[next++] = BenchmarkCase.Create(benchmark.Descriptor, allocations, benchmark.Parameters, allocationConfig);
        }

        runs[i] = run.WithBenchmarks(pairedCases);
    }

    return BenchmarkRunner.Run(runs).ToExitCode();
}

static IConfig GetConfig(
    bool collectEtw,
    bool disableNGen,
    bool disableJitInlining,
    bool enforcePowerPlan,
    bool noMemory,
    BenchmarkTerminalDisplay? terminalDisplay)
{
    if (Debugger.IsAttached)
    {
        return new DebugInProcessConfig();
    }

    IConfig config = terminalDisplay is not null
        ? CreateTerminalUiConfig(terminalDisplay)
        : DefaultConfig.Instance;

    if (!noMemory)
    {
        config = config.AddDiagnoser(MemoryDiagnoser.Default);
    }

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
