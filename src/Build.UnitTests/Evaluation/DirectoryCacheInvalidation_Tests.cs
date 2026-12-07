// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Graph;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.Evaluation;

/// <summary>
/// Checks that builds sharing the directory cache never reuse a stale answer. In each scenario a build manager evaluates a
/// project whose globs, existence checks, upward search and wildcard import read a folder tree; the tree then changes, and
/// every build's results must equal those of an evaluation that doesn't use the cache.
/// </summary>
/// <remarks>
/// All scenarios run together, once per test run, when the first test asks for a result: each step is applied to every
/// scenario before anything waits. On Linux and macOS a folder is cached only once its timestamps are 1.05 seconds old, so
/// one wait per step for all scenarios replaces one per step and scenario. documentation/specs/directory-cache.md lists the
/// scenarios that run by default and how to select the others.
/// </remarks>
public sealed partial class DirectoryCacheInvalidation_Tests(ITestOutputHelper output)
{
    /// <summary>
    /// Selects the scenarios to run, opt-in ones included: scenario IDs or prefixes separated by commas, or <c>all</c>.
    /// </summary>
    private const string ScenariosVariable = "MSBUILD_DIRECTORY_CACHE_TEST_SCENARIOS";

    /// <summary>
    /// A folder to run the scenarios in instead of the temporary folder, to cover another filesystem.
    /// </summary>
    private const string RootVariable = "MSBUILD_DIRECTORY_CACHE_TEST_SCENARIO_ROOT";

    /// <summary>
    /// How long to wait after a change on Linux and macOS before the changed folders can be cached; see
    /// <c>DirectoryChangeStamp.IsOldEnoughToCache</c>.
    /// </summary>
    private static readonly TimeSpan s_settleTime = TimeSpan.FromMilliseconds(1200);

    private static readonly FieldInfo s_sharedCache = typeof(BuildManager).GetField("_directoryListingCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly object s_lock = new();
    private static Dictionary<string, ScenarioRun>? s_runs;

    private readonly ITestOutputHelper _output = output;

    public static TheoryData<string> Scenarios => new(Catalog().Where(AppliesHere).Select(scenario => scenario.Id));

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void CachedEvaluationsMatchUncachedEvaluations(string id)
    {
        ScenarioRun run;
        lock (s_lock)
        {
            s_runs ??= RunAll(_output);
            run = s_runs[id];
        }

        _output.WriteLine($"{id}: {run.Scenario.Title}");
        foreach (string line in run.Log)
        {
            _output.WriteLine(line);
        }

        run.Error.ShouldBeNull();
        run.Stale.ShouldBeEmpty("A build reused a stale answer from the shared directory cache.");
        if (run.SkipReason is not null)
        {
            Assert.Skip(run.SkipReason);
        }

        // Without reuse, the changes never met a cached answer and the scenario proved nothing.
        switch (run.Expect)
        {
            case Reuse.Glob:
                run.ReusedGlob.ShouldBeTrue("The baseline's second build must reuse a stored glob result.");
                run.GlobsNotReused.ShouldBeEmpty("The baseline's second build must reuse the stored result of each glob the scenario checks.");
                break;
            case Reuse.MissingPath:
                run.RecordedMissingPath.ShouldBeTrue("The baseline must record the probed path as missing.");
                break;
            default:
                run.ReusedGlob.ShouldBeFalse("This scenario's globs must not be shared.");
                run.RecordedMissingPath.ShouldBeFalse("This scenario's probed path must not be recorded as missing.");
                break;
        }
    }

    private static Platforms CurrentPlatform => NativeMethodsShared.IsWindows ? Platforms.Windows
        : NativeMethodsShared.IsOSX ? Platforms.MacOS
        : Platforms.Linux;

    private static bool AppliesHere(Scenario scenario) => (scenario.Platforms & CurrentPlatform) != 0;

    /// <summary>
    /// Runs every scenario that applies to this platform, one step at a time across all of them.
    /// </summary>
    private static Dictionary<string, ScenarioRun> RunAll(ITestOutputHelper output)
    {
        using TestEnvironment env = TestEnvironment.Create(output);
        string? configured = Environment.GetEnvironmentVariable(RootVariable);
        string root = string.IsNullOrEmpty(configured)
            ? env.CreateFolder().Path
            : env.CreateFolder(Path.Combine(Path.GetFullPath(configured), "msbuild-scenarios-" + Guid.NewGuid().ToString("N"))).Path;

        // The change journal doesn't stamp folders spelled with short 8.3 names, which the temporary folder's path may use.
        if (NativeMethodsShared.IsWindows)
        {
            root = NativeMethodsShared.GetLongFilePath(root);
        }

        string? unsupported = CanStamp(root) ? null
            : $"The directory cache can't stamp folders in {root}: it needs a fixed NTFS or ReFS volume with an active change journal on Windows, "
                + $"and a supported local filesystem on Linux and macOS. Set {RootVariable} to a folder where it can.";
        var runs = new Dictionary<string, ScenarioRun>(StringComparer.Ordinal);
        var active = new List<ScenarioRun>();
        var clock = Stopwatch.StartNew();
        TimeSpan lastChange = TimeSpan.Zero;
        try
        {
            foreach (Scenario scenario in Catalog().Where(AppliesHere))
            {
                var run = new ScenarioRun(scenario, Path.Combine(root, scenario.Id), output);
                runs.Add(scenario.Id, run);
                run.SkipReason = unsupported ?? GetSelectionSkipReason(scenario);
                run.Try(r => r.Prepare());
                if (run.IsActive)
                {
                    active.Add(run);
                }
            }

            lastChange = clock.Elapsed;
            Settle();
            ForEachActive(run => run.BeginBaseline());
            ForEachActive(run => run.FinishBaseline());
            for (int step = 0; active.Any(run => run.IsActive && step < run.Scenario.Steps.Length); step++)
            {
                List<ScenarioRun> stepping = [.. active.Where(run => run.IsActive && step < run.Scenario.Steps.Length)];
                foreach (ScenarioRun run in stepping)
                {
                    run.Try(r => r.Scenario.Steps[step].Mutate(r));
                    lastChange = clock.Elapsed;
                    run.Try(r => r.Check(r.Scenario.Steps[step].Name, "immediately"));
                }

                Settle();
                foreach (ScenarioRun run in stepping)
                {
                    run.Try(r => r.Check(r.Scenario.Steps[step].Name, "once settled"));
                    run.Try(r => r.Check(r.Scenario.Steps[step].Name, "again"));
                }
            }
        }
        finally
        {
            foreach (ScenarioRun run in runs.Values)
            {
                run.Dispose();
            }
        }

        output.WriteLine($"Ran {active.Count} directory cache scenarios in {root} in {clock.Elapsed.TotalSeconds:F1} s.");
        return runs;

        void ForEachActive(Action<ScenarioRun> action)
        {
            foreach (ScenarioRun run in active)
            {
                run.Try(action);
            }
        }

        // Waits until the folders changed last are old enough to be cached.
        void Settle()
        {
            TimeSpan wait = lastChange + s_settleTime - clock.Elapsed;
            if (!NativeMethodsShared.IsWindows && wait > TimeSpan.Zero)
            {
                Thread.Sleep(wait);
            }
        }
    }

    private static bool CanStamp(string folder)
    {
        var cache = new DirectoryListingCache();
        try
        {
            return cache.TryReadStamp(folder, out _);
        }
        finally
        {
            cache.Clear();
        }
    }

    private static string? GetSelectionSkipReason(Scenario scenario)
    {
        string? selection = Environment.GetEnvironmentVariable(ScenariosVariable);
        if (string.IsNullOrEmpty(selection))
        {
            return scenario.OptIn is null ? null
                : $"{scenario.OptIn}, so it runs only when {ScenariosVariable} selects it, for example {ScenariosVariable}={scenario.Id}.";
        }

        bool selected = selection!.Equals("all", StringComparison.OrdinalIgnoreCase)
            || selection.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Any(prefix => scenario.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return selected ? null : $"Not selected by {ScenariosVariable}.";
    }

    /// <summary>
    /// One scenario's folder tree, build manager and results.
    /// </summary>
    private sealed class ScenarioRun(Scenario scenario, string root, ITestOutputHelper output) : IDisposable
    {
        private readonly List<IDisposable> _held = [];
        private readonly MockLogger _logger = new(printEventsToStdout: false, verbosity: LoggerVerbosity.Quiet);
        private BuildManager? _buildManager;
        private bool _prepared;

        internal Scenario Scenario { get; } = scenario;

        /// <summary>
        /// The scenario's folder. The project is <c>p/scenario.proj</c> in it.
        /// </summary>
        internal string Root { get; set; } = root;

        internal string ProjectFile { get; set; } = Path.Combine(root, "p", "scenario.proj");

        internal Dictionary<string, string> GlobalProperties { get; private set; } = [];

        /// <summary>
        /// Values a scenario's preconditions find, such as the drive letter of a <c>subst</c> drive.
        /// </summary>
        internal Dictionary<string, string> Values { get; } = [];

        internal List<string> Log { get; } = [];

        internal List<string> Stale { get; } = [];

        internal string? SkipReason { get; set; }

        internal string? Error { get; private set; }

        internal bool ReusedGlob { get; private set; }

        /// <summary>
        /// The file specs of the scenario's globs whose stored results the baseline's second build didn't reuse.
        /// </summary>
        internal string[] GlobsNotReused { get; private set; } = [];

        internal bool RecordedMissingPath { get; private set; }

        internal bool IsActive => SkipReason is null && Error is null;

        /// <summary>
        /// What the baseline must reuse: the scenario's expectation, unless its preconditions found that this process can't
        /// cache the scenario's paths.
        /// </summary>
        internal Reuse Expect { get; set; } = scenario.Expect;

        private DirectoryListingCache? SharedCache => _buildManager is null ? null : (DirectoryListingCache?)s_sharedCache.GetValue(_buildManager);

        internal void Try(Action<ScenarioRun> action)
        {
            if (!IsActive)
            {
                return;
            }

            try
            {
                action(this);
            }
            catch (Exception ex)
            {
                Error = ex.ToString();
            }
        }

        internal void Prepare()
        {
            Directory.CreateDirectory(Root);
            SkipReason = Scenario.Requires?.Invoke(this);
            if (SkipReason is null)
            {
                _prepared = true;
                Write("p/scenario.proj", ProjectXml);
                Scenario.Setup(this);
                GlobalProperties = Scenario.GlobalProperties(this);
            }
        }

        internal void BeginBaseline()
        {
            _buildManager = new BuildManager(Scenario.Id);
            Check("baseline", "first build");
        }

        /// <summary>
        /// Builds the baseline again and records which of its answers came from the cache.
        /// </summary>
        internal void FinishBaseline()
        {
            Dictionary<GlobResultCache.Entry, int> before = GetGlobResultUses();
            Check("baseline", "second build");
            string[] reused = SharedCache is { } shared
                ? [.. shared.GlobResults.Where(pair => before.TryGetValue(pair.Value, out int lastUsed) && pair.Value.LastUsedBuild > lastUsed)
                    .Select(pair => pair.Key)]
                : [];
            ReusedGlob = reused.Length != 0;

            // Another glob of the project, over folders the scenario doesn't change, mustn't stand in for the scenario's own.
            GlobsNotReused = [.. (Scenario.ReusedGlobs ?? ProjectGlobs)(this)
                .Where(spec => !reused.Any(key => key.Contains($";i:{spec.Length}:{spec};", StringComparison.Ordinal)))];
            string? probe = Scenario.Probe is not null ? P(Scenario.Probe)
                : GlobalProperties.TryGetValue("ProbePath", out string? path) ? path
                : null;
            RecordedMissingPath = probe is not null && SharedCache?.ValidateMissingPath(probe) == DirectorySnapshotStatus.Valid;
            Log.Add($"Baseline: {SharedCache?.GlobResults.Count} glob results stored, one reused: {ReusedGlob}, "
                + $"not reused: [{string.Join(", ", GlobsNotReused)}]; probed path recorded missing: {RecordedMissingPath}.");
        }

        /// <summary>
        /// Builds the project with the build manager, evaluates it without the shared cache, and records any difference.
        /// </summary>
        internal void Check(string step, string phase)
        {
            string[] cached = EvaluateWithSharedCache();
            string[] uncached = Scenario.EvaluateWithoutCache?.Invoke(this) ?? Capture(EvaluateWithoutCache(ProjectFile, GlobalProperties));
            if (!cached.SequenceEqual(uncached))
            {
                Stale.Add($"{step} ({phase}): only cached [{string.Join(", ", cached.Except(uncached))}], only uncached [{string.Join(", ", uncached.Except(cached))}]");
            }
        }

        /// <summary>
        /// Gets the results of the scenario's build through the build manager, which uses the shared cache.
        /// </summary>
        internal string[] EvaluateWithSharedCache() => Scenario.EvaluateWithSharedCache?.Invoke(this) ?? Capture(BuildWithSharedCache());

        internal static ProjectInstance EvaluateWithoutCache(string projectFile, Dictionary<string, string> globalProperties)
        {
            using var collection = new ProjectCollection();
            return ProjectInstance.FromFile(projectFile, new ProjectOptions
            {
                GlobalProperties = globalProperties,
                ProjectCollection = collection,
                EvaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Isolated),
            });
        }

        internal ProjectInstance BuildWithSharedCache()
        {
            BuildResult result = _buildManager!.Build(CreateBuildParameters(),
                new BuildRequestData(ProjectFile, GlobalProperties!, null, ["Noop"], null, BuildRequestDataFlags.ProvideProjectStateAfterBuild));
            return CheckSucceeded(result, ProjectFile).ProjectStateAfterBuild!;
        }

        /// <summary>
        /// Builds the project and the projects it references as a graph. The build manager evaluates them in parallel with
        /// the shared cache, as in any graph build.
        /// </summary>
        internal string[] BuildGraphWithSharedCache()
        {
            GraphBuildResult result = _buildManager!.Build(CreateBuildParameters(),
                new GraphBuildRequestData(ProjectFile, GlobalProperties!, ["Noop"], null, BuildRequestDataFlags.ProvideProjectStateAfterBuild));
            if (result.OverallResult != BuildResultCode.Success)
            {
                throw new InvalidOperationException($"The graph build of {ProjectFile} failed: {result.Exception}{Environment.NewLine}{_logger.FullLog}");
            }

            return CaptureGraph(result.ResultsByNode.Select(pair => pair.Value.ProjectStateAfterBuild!));
        }

        /// <summary>
        /// Evaluates the project and the projects it references as a graph, without the shared cache.
        /// </summary>
        internal string[] EvaluateGraphWithoutCache()
        {
            using var collection = new ProjectCollection();
            var graph = new ProjectGraph(
                [new ProjectGraphEntryPoint(ProjectFile, GlobalProperties)],
                collection,
                (path, properties, projectCollection) => ProjectInstance.FromFile(path, new ProjectOptions
                {
                    GlobalProperties = properties,
                    ProjectCollection = projectCollection,
                    EvaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Isolated),
                }));
            return CaptureGraph(graph.ProjectNodes.Select(node => node.ProjectInstance));
        }

        /// <summary>
        /// In one build, evaluates the scenario's project, runs <paramref name="target"/> of another project, then builds the
        /// scenario's project again, which is evaluated again after the target ran.
        /// </summary>
        internal ProjectInstance BuildAfterTarget(string project, string target, Dictionary<string, string> globalProperties)
        {
            _buildManager!.BeginBuild(CreateBuildParameters());
            try
            {
                // Another global property makes this a separate evaluation, whose answers the later one may reuse.
                Dictionary<string, string> before = new(GlobalProperties) { ["EvaluatedBeforeTheTarget"] = "true" };
                CheckSucceeded(_buildManager.BuildRequest(new BuildRequestData(ProjectFile, before!, null, ["Noop"], null)), ProjectFile);
                CheckSucceeded(_buildManager.BuildRequest(new BuildRequestData(P(project), globalProperties!, null, [target], null)), P(project));
                BuildResult result = _buildManager.BuildRequest(
                    new BuildRequestData(ProjectFile, GlobalProperties!, null, ["Noop"], null, BuildRequestDataFlags.ProvideProjectStateAfterBuild));
                return CheckSucceeded(result, ProjectFile).ProjectStateAfterBuild!;
            }
            finally
            {
                _buildManager.EndBuild();
            }
        }

        private BuildParameters CreateBuildParameters() => new() { Loggers = [_logger], EnableNodeReuse = false, MaxNodeCount = 1 };

        private BuildResult CheckSucceeded(BuildResult result, string projectFile)
            => result.OverallResult == BuildResultCode.Success ? result
                : throw new InvalidOperationException($"The build of {projectFile} failed: {result.Exception}{Environment.NewLine}{_logger.FullLog}");

        private string[] CaptureGraph(IEnumerable<ProjectInstance> projects)
            => [.. projects.SelectMany(project => Capture(project).Select(line => $"{project.FullPath.Substring(Root.Length)}: {line}"))
                .OrderBy(line => line, StringComparer.Ordinal)];

        internal void ResetBuildManager()
        {
            _buildManager?.Dispose();
            _buildManager = new BuildManager(Scenario.Id);
        }

        internal string P(string path) => Path.GetFullPath(Path.Combine(Root, path));

        internal void Write(string path, string contents = "x")
        {
            string fullPath = P(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, contents);
        }

        internal void CreateDirectory(string path) => Directory.CreateDirectory(P(path));

        /// <summary>
        /// Deletes a file, a folder with its contents, or a link without following it; nothing if the path doesn't exist.
        /// </summary>
        internal void Delete(string path)
        {
            string fullPath = P(path);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(fullPath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }

            bool directory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // Windows removes a link to a folder like a folder; Unix removes every link like a file.
                if (directory && NativeMethodsShared.IsWindows)
                {
                    Directory.Delete(fullPath);
                }
                else
                {
                    File.Delete(fullPath);
                }
            }
            else if (directory)
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else
            {
                File.Delete(fullPath);
            }
        }

        internal void Move(string from, string to)
        {
            if (Directory.Exists(P(from)))
            {
                Directory.Move(P(from), P(to));
            }
            else
            {
                File.Move(P(from), P(to));
            }
        }

        internal void HardLink(string link, string existing)
        {
            if (NativeMethodsShared.IsWindows)
            {
                Run("cmd.exe", $"/d /c mklink /H \"{P(link)}\" \"{P(existing)}\"");
            }
            else
            {
                Run("ln", $"\"{P(existing)}\" \"{P(link)}\"");
            }
        }

        internal void SymbolicLink(string link, string target, bool directory = false)
        {
            string? error = null;
            if (NativeMethodsShared.IsWindows && directory)
            {
                Run("cmd.exe", $"/d /c mklink /D \"{P(link)}\" \"{P(target)}\"");
            }
            else if (!NativeMethodsShared.MakeSymbolicLink(P(link), P(target), ref error))
            {
                throw new IOException($"Can't create the symbolic link {P(link)}: {error}");
            }
        }

        /// <summary>
        /// Links <paramref name="link"/> to <paramref name="target"/> with a junction on Windows, a symbolic link elsewhere.
        /// </summary>
        internal void DirectoryAlias(string link, string target)
        {
            if (NativeMethodsShared.IsWindows)
            {
                Run("cmd.exe", $"/d /c mklink /J \"{P(link)}\" \"{P(target)}\"");
            }
            else
            {
                SymbolicLink(link, target);
            }
        }

        internal void SetUnixMode(string path, string octalMode)
        {
            if (!NativeMethodsShared.IsUnixLike)
            {
                throw new PlatformNotSupportedException();
            }
#if NET
            File.SetUnixFileMode(P(path), (UnixFileMode)Convert.ToInt32(octalMode, 8));
#endif
        }

        /// <summary>
        /// Changes a folder's contents, then sets its last write and access times back to what they were.
        /// </summary>
        internal void ChangeAndRestoreTimes(string directory, Action change)
        {
            DateTime written = Directory.GetLastWriteTimeUtc(P(directory));
            DateTime accessed = Directory.GetLastAccessTimeUtc(P(directory));
            change();
            Directory.SetLastWriteTimeUtc(P(directory), written);
            Directory.SetLastAccessTimeUtc(P(directory), accessed);
        }

        internal void Hold(IDisposable handle) => _held.Add(handle);

        internal void Release()
        {
            foreach (IDisposable handle in _held)
            {
                handle.Dispose();
            }

            _held.Clear();
        }

        /// <summary>
        /// Runs a program and returns its output.
        /// </summary>
        internal string Run(string program, string arguments, bool check = true)
        {
            string result = RunnerUtilities.RunProcessAndGetOutput(program, arguments, out bool successfulExit, outputHelper: output, attachProcessId: false);
            if (check && !successfulExit)
            {
                throw new InvalidOperationException($"{program} {arguments} failed: {result}");
            }

            return result;
        }

        internal string Shell(string command, bool check = true) => Run("/bin/sh", $"-c \"{command.Replace("\"", "\\\"")}\"", check);

        public void Dispose()
        {
            Release();
            try
            {
                // A scenario whose preconditions failed set up nothing to clean up.
                if (_prepared)
                {
                    Scenario.Cleanup?.Invoke(this);
                }
            }
            catch (Exception ex)
            {
                Log.Add($"Cleanup failed: {ex.Message}");
            }

            _buildManager?.Dispose();
            _buildManager = null;
        }

        private Dictionary<GlobResultCache.Entry, int> GetGlobResultUses()
            => SharedCache?.GlobResults.Values.ToDictionary(entry => entry, entry => entry.LastUsedBuild) ?? [];

        /// <summary>
        /// The results the scenarios compare: the items of the globs and the properties named <c>S_*</c>.
        /// </summary>
        /// <remarks>
        /// Sorted, because the order of a recursive glob's items isn't stable even without a cache: the glob lists sibling
        /// folders in parallel and collects their files in a stack.
        /// </remarks>
        internal static string[] Capture(ProjectInstance project)
            => [.. project.Items.Where(item => item.ItemType is "G" or "G2").Select(item => $"@({item.ItemType}) {item.EvaluatedInclude}")
                .Concat(project.Properties.Where(property => property.Name.StartsWith("S_", StringComparison.Ordinal))
                    .Select(property => $"$({property.Name}) {property.EvaluatedValue}"))
                .OrderBy(line => line, StringComparer.Ordinal)];
    }
}
