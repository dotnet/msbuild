// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.EventProcessors;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Properties;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains;
using BenchmarkDotNet.Toolchains.DotNetCli;
using BenchmarkDotNet.Toolchains.Framework;
using BenchmarkDotNet.Toolchains.Results;
using BenchmarkDotNet.Validators;
using Perfolizer.Mathematics.Multimodality;
using NativeMethods = Microsoft.Build.Framework.NativeMethods;

namespace MSBuild.Benchmarks;

/// <summary>
///  Renders a compact, in-place terminal UI for BenchmarkDotNet runs by combining
///  <see cref="ILogger"/> output parsing with <see cref="EventProcessor"/> lifecycle callbacks.
/// </summary>
/// <remarks>
///  <para>
///   Output is split into two regions: permanent lines above (runtime banner, build result, and
///   one-line summaries for finished benchmarks) and a live region below (the active benchmark
///   header and per-stage progress rows) that updates in place.
///  </para>
///  <para>
///   <see cref="DisplayEventProcessor"/> drives coarse lifecycle transitions (validation, build,
///   benchmark start/end), while <see cref="ILogger"/> parses BenchmarkDotNet's streamed log lines
///   for fine-grained build steps, launch numbers, and per-iteration measurements.
///  </para>
/// </remarks>
internal sealed class BenchmarkTerminalDisplay : ILogger, IDisposable
{
    private const string AnsiReset = "\x1b[0m";
    private const string AnsiBold = "\x1b[1m";
    private const string AnsiDim = "\x1b[2m";
    private const string AnsiRed = "\x1b[31m";
    private const string AnsiGreen = "\x1b[32m";
    private const string AnsiYellow = "\x1b[33m";
    private const string AnsiCyan = "\x1b[36m";

    // Erase only from the cursor to end-of-line after writing new text (rather than clearing the
    // whole line up front with \x1b[2K) so updated rows never flash blank.
    private const string AnsiEraseToEndOfLine = "\x1b[0K";

    // DEC private mode 2026 (synchronized output) tells modern terminals to buffer cursor moves
    // and line writes until the closing sequence so each frame paints atomically.
    private const string AnsiBeginSyncUpdate = "\x1b[?2026h";
    private const string AnsiEndSyncUpdate = "\x1b[?2026l";

    private const string AnsiHideCursor = "\x1b[?25l";
    private const string AnsiShowCursor = "\x1b[?25h";

    private readonly object _sync = new();
    private readonly object _buildHeartbeatStopLock = new();
    private readonly StringBuilder _lineBuffer = new();
    private readonly List<StageProgress> _stages = [];
    private readonly List<string> _renderedLiveLines = [];
    private readonly List<string> _validationErrors = [];
    private readonly List<string> _buildDiagnostics = [];
    private readonly List<string> _buildStages = [];
    private readonly List<string> _benchmarkErrors = [];
    private readonly Stopwatch _buildStopwatch = new();
    private readonly Stopwatch _runStopwatch = new();
    private readonly bool _twoPass;
    private readonly bool _useAnsi;
    private readonly string? _originalConsoleTitle;

    private uint? _originalConsoleMode;
    private bool _hasStartedRun;
    private bool _headerPrinted;
    private bool _singleBenchmarkType;
    private bool _buildFailed;
    private bool _hasActiveBuildStage;
    private bool _cursorHidden;
    private bool _disposed;
    private Timer? _buildHeartbeat;

    private string _runtimeBanner = string.Empty;
    private int _totalPartitions;
    private int _completedPartitions;
    private int _totalBenchmarks;
    private int _completedBenchmarks;
    private int _methodColumnWidth = 32;

    private BenchmarkCase? _currentBenchmark;
    private int _currentLaunch;
    private int _totalLaunches;
    private int _actualIterations;
    private double _actualTotalNanoseconds;
    private string? _lastResultsDirectory;

    /// <summary>
    ///  Initializes a new terminal display instance.
    /// </summary>
    /// <param name="twoPass">Whether to label each benchmark with its timing or allocation pass.</param>
    public BenchmarkTerminalDisplay(bool twoPass)
    {
        _twoPass = twoPass;
        TryEnableUtf8Output();
        (bool acceptAnsiColorCodes, bool outputIsScreen, uint? originalConsoleMode) =
            NativeMethods.QueryIsScreenAndTryEnableAnsiColorCodes();
        _useAnsi = acceptAnsiColorCodes && outputIsScreen;
        _originalConsoleMode = originalConsoleMode;
        _originalConsoleTitle = TryGetConsoleTitle();
        EventProcessor = new DisplayEventProcessor(this);

        Console.CancelKeyPress += OnCancelKeyPress;
    }

    /// <summary>
    ///  Gets the <see cref="BenchmarkDotNet.EventProcessors.EventProcessor"/> that drives structured
    ///  stage transitions on this display.
    /// </summary>
    public EventProcessor EventProcessor { get; }

    public string Id => nameof(BenchmarkTerminalDisplay);

    public int Priority => 0;

    public void Write(LogKind logKind, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_sync)
        {
            // Before validation/build starts, forward CLI errors and help text directly so
            // BenchmarkSwitcher diagnostics (such as invalid filters or argument errors) stay visible.
            if (!_hasStartedRun)
            {
                if (logKind is LogKind.Error or LogKind.Help)
                {
                    Console.Write(text);
                }

                return;
            }

            AppendTextLocked(logKind, text, finalizeLine: false);
        }
    }

    public void WriteLine()
    {
        lock (_sync)
        {
            if (!_hasStartedRun)
            {
                return;
            }

            FlushBufferedLineLocked(LogKind.Default);
        }
    }

    public void WriteLine(LogKind logKind, string text)
    {
        lock (_sync)
        {
            if (!_hasStartedRun)
            {
                if (logKind is LogKind.Error or LogKind.Help)
                {
                    Console.WriteLine(text);
                }

                return;
            }

            AppendTextLocked(logKind, text ?? string.Empty, finalizeLine: true);
        }
    }

    public void Flush()
        => Console.Out.Flush();

    public void Dispose()
    {
        StopBuildHeartbeat();

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Console.CancelKeyPress -= OnCancelKeyPress;

            if (_renderedLiveLines.Count > 0)
            {
                RenderLocked(permanentLines: [], liveLines: []);
            }

            RestoreCursorLocked();
            RestoreConsoleTitle();
            RestoreConsoleModeLocked();
        }
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        StopBuildHeartbeat();

        lock (_sync)
        {
            RestoreCursorLocked();
            RestoreConsoleTitle();
            RestoreConsoleModeLocked();
        }
    }

    // BenchmarkDotNet may emit a single logical log line across multiple Write calls or embed
    // newlines in one call; buffer until each line terminator before parsing.
    private void AppendTextLocked(LogKind logKind, string text, bool finalizeLine)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                int segmentLength = i - start;
                if (segmentLength > 0 && text[i - 1] == '\r')
                {
                    segmentLength--;
                }

                if (segmentLength > 0)
                {
                    _lineBuffer.Append(text, start, segmentLength);
                }

                FlushBufferedLineLocked(logKind);
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            int remaining = text.Length - start;
            if (text[text.Length - 1] == '\r')
            {
                remaining--;
            }

            if (remaining > 0)
            {
                _lineBuffer.Append(text, start, remaining);
            }
        }

        if (finalizeLine)
        {
            FlushBufferedLineLocked(logKind);
        }
    }

    private void FlushBufferedLineLocked(LogKind logKind)
    {
        string line = _lineBuffer.ToString();
        _lineBuffer.Clear();

        if (line.Length == 0)
        {
            return;
        }

        ProcessLogLineLocked(logKind, line);
    }

    private void ProcessLogLineLocked(LogKind logKind, string line)
    {
        if (_buildStopwatch.IsRunning)
        {
            if (logKind == LogKind.Error)
            {
                _buildDiagnostics.Add(line);
            }

            if (GetBuildStageName(line) is { } stageName)
            {
                _buildStages.Add(stageName);
                _hasActiveBuildStage = true;
                RenderBuildStatusLocked();
            }
            else if (_hasActiveBuildStage && line.StartsWith("// command took ", StringComparison.Ordinal))
            {
                _hasActiveBuildStage = false;
                RenderBuildStatusLocked();
            }

            return;
        }

        if (_currentBenchmark is null)
        {
            return;
        }

        if (logKind == LogKind.Error)
        {
            _benchmarkErrors.Add(line);
            return;
        }

        if (TryParseLaunchLine(line, out int launch, out int totalLaunches))
        {
            _currentLaunch = launch;
            _totalLaunches = totalLaunches;

            // Reset the per-stage rows for the new launch while keeping _actualIterations /
            // _actualTotalNanoseconds so the header running mean spans all launches so far.
            _stages.Clear();

            UpdateBenchmarkTitleLocked();
            RenderActiveBenchmarkLocked(activeStage: null);
            return;
        }

        if (TryParseIterationLine(line, out string stageDisplayName, out bool isActual, out bool isPilot, out int iterationIndex, out double perOpNanoseconds))
        {
            StageProgress? stage = null;
            for (int i = 0; i < _stages.Count; i++)
            {
                if (string.Equals(_stages[i].Name, stageDisplayName, StringComparison.Ordinal))
                {
                    stage = _stages[i];
                    break;
                }
            }

            if (stage is null)
            {
                stage = new StageProgress(stageDisplayName);
                _stages.Add(stage);
            }
            else if (isPilot && iterationIndex == 1 && stage.Iterations > 0)
            {
                // BenchmarkDotNet runs a 1-op pilot probe before restarting at Pilot 1 with 16+ ops.
                stage.Reset();
            }

            stage.AddSample(perOpNanoseconds);

            if (isActual)
            {
                _actualIterations++;
                _actualTotalNanoseconds += perOpNanoseconds;
            }

            RenderActiveBenchmarkLocked(stage);
        }
    }

    private static string? GetBuildStageName(string line)
    {
        const string startPrefix = "// start ";
        if (!line.StartsWith(startPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        // BenchmarkDotNet logs the executable path unquoted, followed by the command and quoted project path.
        int projectStart = line.IndexOf('"', startPrefix.Length);
        if (projectStart <= startPrefix.Length + 1 || line[projectStart - 1] != ' ')
        {
            return null;
        }

        int projectEnd = line.IndexOf('"', projectStart + 1);
        if (projectEnd < 0)
        {
            return null;
        }

        int commandStart = line.LastIndexOf(' ', projectStart - 2) + 1;
        string command = line.Substring(commandStart, projectStart - commandStart - 1);
        string project = Path.GetFileName(line.Substring(projectStart + 1, projectEnd - projectStart - 1));

        string? stageName = (command, project) switch
        {
            ("restore", "DllGatherer.csproj") => "Restoring benchmark dependencies",
            ("build", "DllGatherer.csproj") => "Building benchmark dependencies",
            ("restore", "BenchmarkDotNet.Autogenerated.csproj") => "Restoring the generated runner",
            ("build", "BenchmarkDotNet.Autogenerated.csproj") => "Compiling the generated runner",
            ("restore", _) => "Restoring",
            ("build", _) => "Compiling",
            ("publish", _) => "Publishing",
            _ => null,
        };

        return stageName is not null && !string.IsNullOrEmpty(project) ? $"{stageName} ({project})" : stageName;
    }

    private void OnStartValidationStage()
    {
        lock (_sync)
        {
            _hasStartedRun = true;
            _validationErrors.Clear();
            HideCursorLocked();
            SetConsoleTitle("[MSBuild.Benchmarks] Validating...");
            RenderLocked(
                permanentLines: [string.Empty],
                liveLines: [$"{Colorize(AnsiCyan, "▶")} Validating benchmarks..."]);
        }
    }

    private void OnValidationError(ValidationError validationError)
    {
        lock (_sync)
        {
            _validationErrors.Add(validationError.Message);
        }
    }

    private void OnEndValidationStage()
    {
        lock (_sync)
        {
            if (_validationErrors.Count > 0)
            {
                List<string> lines = new(_validationErrors.Count + 1)
                {
                    Colorize(AnsiRed, "✗ Validation errors:")
                };

                foreach (string error in _validationErrors)
                {
                    lines.Add($"  {Colorize(AnsiRed, error)}");
                }

                RenderLocked(permanentLines: lines, liveLines: []);
            }
            else
            {
                RenderLocked(permanentLines: [], liveLines: []);
            }
        }
    }

    private void OnStartBuildStage(IReadOnlyList<BuildPartition> buildPartitions)
    {
        lock (_sync)
        {
            _hasStartedRun = true;
            _buildDiagnostics.Clear();
            _buildStages.Clear();
            _buildFailed = false;
            _hasActiveBuildStage = false;
            _totalPartitions = Math.Max(1, buildPartitions.Count);
            _completedPartitions = 0;

            HashSet<Type> types = [];
            int totalBenchmarks = 0;
            foreach (BuildPartition partition in buildPartitions)
            {
                foreach (BenchmarkBuildInfo info in partition.Benchmarks)
                {
                    totalBenchmarks++;
                    types.Add(info.BenchmarkCase.Descriptor.Type);
                }
            }

            _totalBenchmarks = totalBenchmarks;
            _completedBenchmarks = 0;
            _singleBenchmarkType = types.Count == 1;
            _runtimeBanner = FormatRuntimeBanner(buildPartitions.Count > 0 ? buildPartitions[0] : null);

            List<string> headerLines = [];
            if (!_headerPrinted)
            {
                _headerPrinted = true;
                string titlePrefix = _singleBenchmarkType
                    ? $"{types.First().Name} — "
                    : string.Empty;
                headerLines.Add($"{Colorize(AnsiBold, titlePrefix + _runtimeBanner)}");
            }

            HideCursorLocked();
            _buildStopwatch.Restart();
            SetConsoleTitle($"[MSBuild.Benchmarks] {FormatBuildProgressLocked()}...");
            RenderBuildStatusLocked(headerLines);

            if (_useAnsi)
            {
                const int heartbeatIntervalMilliseconds = 100;
                _buildHeartbeat = new Timer(OnBuildHeartbeat, null, heartbeatIntervalMilliseconds, heartbeatIntervalMilliseconds);
            }
        }
    }

    private void OnBuildHeartbeat(object? state)
    {
        lock (_sync)
        {
            if (_buildHeartbeat is not null)
            {
                RenderBuildStatusLocked();
            }
        }
    }

    private void StopBuildHeartbeat()
    {
        // Cancellation and build completion can both stop the timer. Neither should return
        // while it still has callbacks to drain.
        lock (_buildHeartbeatStopLock)
        {
            Timer? heartbeat;
            lock (_sync)
            {
                heartbeat = _buildHeartbeat;
                _buildHeartbeat = null;
            }

            if (heartbeat is not null)
            {
                // The callback needs the render lock, so wait outside it.
                using ManualResetEvent callbacksDone = new(false);
                if (heartbeat.Dispose(callbacksDone))
                {
                    callbacksDone.WaitOne();
                }
            }
        }
    }

    private void OnBuildComplete(BuildPartition buildPartition, BuildResult buildResult)
    {
        lock (_sync)
        {
            _completedPartitions++;

            if (!buildResult.IsBuildSuccess)
            {
                _buildFailed = true;
                string message = !string.IsNullOrWhiteSpace(buildResult.ErrorMessage)
                    ? buildResult.ErrorMessage!
                    : buildResult.Exception?.Message ?? "Build failed.";
                _buildDiagnostics.Add(message);
            }

            if (_completedPartitions < _totalPartitions)
            {
                _buildStages.Clear();
                _hasActiveBuildStage = false;
                SetConsoleTitle($"[MSBuild.Benchmarks] {FormatBuildProgressLocked()}...");
                RenderBuildStatusLocked();
            }
        }
    }

    private void OnEndBuildStage()
    {
        StopBuildHeartbeat();

        lock (_sync)
        {
            _buildStopwatch.Stop();
            string elapsed = FormatElapsed(_buildStopwatch.Elapsed);
            string runner = _totalPartitions > 1 ? "Benchmark runners" : "Benchmark runner";

            if (_buildDiagnostics.Count > 0)
            {
                List<string> diagnosticLines =
                [
                    _buildFailed
                        ? $"{Colorize(AnsiRed, "✗")} Build failed ({elapsed})"
                        : $"{Colorize(AnsiYellow, "⚠")} {runner} built with warnings ({elapsed})"
                ];

                foreach (string diagnostic in _buildDiagnostics)
                {
                    foreach (string line in diagnostic.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        diagnosticLines.Add($"  {Colorize(_buildFailed ? AnsiRed : AnsiYellow, line)}");
                    }
                }

                RenderLocked(permanentLines: diagnosticLines, liveLines: []);
            }
            else
            {
                RenderLocked(
                    permanentLines:
                    [
                        $"{Colorize(AnsiGreen, "✓")} {runner} built in {elapsed}",
                        string.Empty,
                    ],
                    liveLines: []);
            }
        }
    }

    private void OnStartRunStage()
    {
        lock (_sync)
        {
            _runStopwatch.Restart();
        }
    }

    private void OnStartRunBenchmarksInType(Type type, IReadOnlyList<BenchmarkCase> benchmarks)
    {
        lock (_sync)
        {
            if (_totalBenchmarks == 0)
            {
                _totalBenchmarks = benchmarks.Count;
            }

            int maxNameLength = 24;
            foreach (BenchmarkCase benchmark in benchmarks)
            {
                int length = FormatBenchmarkMethodLabel(benchmark).Length;
                if (length > maxNameLength)
                {
                    maxNameLength = length;
                }
            }

            _methodColumnWidth = Math.Min(maxNameLength, 52);

            if (!_headerPrinted)
            {
                _headerPrinted = true;
                _runtimeBanner = FormatRuntimeBanner(partition: null);
                RenderLocked(
                    permanentLines: [Colorize(AnsiBold, $"{type.Name} — {_runtimeBanner}"), string.Empty],
                    liveLines: []);
            }
            else if (!_singleBenchmarkType)
            {
                RenderLocked(
                    permanentLines: [Colorize(AnsiBold, type.Name)],
                    liveLines: []);
            }
        }
    }

    private void OnStartRunBenchmark(BenchmarkCase benchmarkCase)
    {
        lock (_sync)
        {
            _currentBenchmark = benchmarkCase;
            _stages.Clear();
            _benchmarkErrors.Clear();
            _actualIterations = 0;
            _actualTotalNanoseconds = 0;
            _currentLaunch = 1;
            _totalLaunches = ResolveLaunchCount(benchmarkCase);

            UpdateBenchmarkTitleLocked();
            RenderActiveBenchmarkLocked(activeStage: null);
        }
    }

    private void OnEndRunBenchmark(BenchmarkCase benchmarkCase, BenchmarkReport report)
    {
        lock (_sync)
        {
            _completedBenchmarks++;
            _currentBenchmark = null;
            _stages.Clear();

            List<string> completedLines = [FormatCompletedBenchmarkLine(benchmarkCase, report)];

            if (report.Success && (!_twoPass || benchmarkCase.Job.Id == "Timing"))
            {
                AppendTimingWarnings(report, completedLines);
            }

            if (!report.Success && _benchmarkErrors.Count > 0)
            {
                foreach (string error in _benchmarkErrors)
                {
                    completedLines.Add($"  {Colorize(AnsiRed, error)}");
                }
            }

            _benchmarkErrors.Clear();
            RenderLocked(permanentLines: completedLines, liveLines: []);
        }
    }

    private void OnEndRunBenchmarksInType(Type type, Summary summary)
    {
        lock (_sync)
        {
            _lastResultsDirectory = summary.ResultsDirectoryPath;

            List<string> lines = [];

            if (summary.HasCriticalValidationErrors)
            {
                foreach (ValidationError error in summary.ValidationErrors)
                {
                    if (error.IsCritical)
                    {
                        lines.Add($"{Colorize(AnsiRed, "✗")} {error.Message}");
                    }
                }
            }

            if (!_singleBenchmarkType)
            {
                lines.Add(string.Empty);
            }

            if (lines.Count > 0)
            {
                RenderLocked(permanentLines: lines, liveLines: []);
            }
        }
    }

    private void OnEndRunStage()
    {
        lock (_sync)
        {
            _runStopwatch.Stop();

            string summaryText = $"Completed {_completedBenchmarks} benchmark{(_completedBenchmarks == 1 ? string.Empty : "s")} in {FormatElapsed(_runStopwatch.Elapsed)}";
            List<string> footer = [string.Empty, summaryText];
            if (!string.IsNullOrEmpty(_lastResultsDirectory))
            {
                footer.Add(Colorize(AnsiDim, $"Reports: {_lastResultsDirectory}"));
            }

            RenderLocked(permanentLines: footer, liveLines: []);
            RestoreCursorLocked();
            RestoreConsoleTitle();
        }
    }

    private void RenderBuildStatusLocked(IReadOnlyList<string>? permanentLines = null)
    {
        List<string> liveLines = new(_buildStages.Count + 1)
        {
            $"{Colorize(AnsiCyan, "▶")} {FormatBuildProgressLocked()}... {FormatElapsedSeconds(_buildStopwatch.Elapsed)}",
        };

        for (int i = 0; i < _buildStages.Count; i++)
        {
            liveLines.Add(FormatStageLine(_buildStages[i], _hasActiveBuildStage && i == _buildStages.Count - 1));
        }

        RenderLocked(permanentLines: permanentLines ?? [], liveLines: liveLines);
    }

    private string FormatBuildProgressLocked()
    {
        const string label = "Building benchmark runner";
        return _totalPartitions > 1
            ? $"{label} ({Math.Min(_completedPartitions + 1, _totalPartitions)}/{_totalPartitions})"
            : label;
    }

    private void RenderActiveBenchmarkLocked(StageProgress? activeStage)
    {
        if (_currentBenchmark is null)
        {
            return;
        }

        string methodLabel = FormatBenchmarkMethodLabel(_currentBenchmark, includeType: true);

        StringBuilder header = new();
        header.Append(Colorize(AnsiCyan, "▶"));
        header.Append(' ');
        header.Append(Colorize(AnsiBold, methodLabel));

        if (_actualIterations > 0)
        {
            double runningMean = _actualTotalNanoseconds / _actualIterations;
            header.Append("   ");
            header.Append(FormatTime(runningMean));
        }

        if (_totalLaunches > 1)
        {
            header.Append("   ");
            header.Append(Colorize(AnsiCyan, $"Launch {_currentLaunch}/{_totalLaunches}"));
        }

        List<string> liveLines = new(_stages.Count + 2)
        {
            string.Empty,
            header.ToString(),
        };

        foreach (StageProgress stage in _stages)
        {
            string iterLabel = stage.Iterations == 1 ? "iter " : "iters";
            string stageLine = FormattableString.Invariant(
                $"{stage.Name,-16} {stage.Iterations,3} {iterLabel}   {FormatTime(stage.MeanNanoseconds),10}");
            liveLines.Add(FormatStageLine(stageLine, ReferenceEquals(stage, activeStage)));
        }

        RenderLocked(permanentLines: [], liveLines: liveLines);
    }

    private string FormatStageLine(string text, bool active)
        => active ? $"  {Colorize(AnsiCyan, "▶")} {text}" : $"    {Colorize(AnsiDim, text)}";

    private void AppendTimingWarnings(BenchmarkReport report, List<string> lines)
    {
        if (report.ResultStatistics is not { } statistics)
        {
            return;
        }

        if (report.ExecuteResults.Count == 3)
        {
            var launches = report.GetResultRuns()
                .GroupBy(measurement => measurement.LaunchIndex)
                .OrderBy(launch => launch.Key)
                .Select(launch => (Index: launch.Key, Mean: launch.Average(measurement => measurement.GetAverageTime().Nanoseconds)))
                .ToArray();

            if (launches.Length == 3 && HasDisagreeingLaunch(launches[0].Mean, launches[1].Mean, launches[2].Mean))
            {
                string means = string.Join(", ", launches.Select(launch => $"#{launch.Index} {FormatTime(launch.Mean)}"));
                lines.Add($"  {Colorize(AnsiYellow, $"⚠ Launch timings disagree: {means}")}");
            }
        }

        // Match BenchmarkDotNet's MultimodalDistributionAnalyzer, which requires a full Summary
        // that is not available until after the terminal has printed the individual results.
        if (statistics.N >= 15)
        {
            double mValue = MValueCalculator.Calculate(statistics.OriginalValues);
            string? warning = mValue switch
            {
                > 4.2 => "timing samples appear multimodal",
                > 3.2 => "timing samples appear bimodal",
                > 2.8 => "timing samples may have several modes",
                _ => null,
            };

            if (warning is not null)
            {
                lines.Add($"  {Colorize(AnsiYellow, $"⚠ BenchmarkDotNet: {warning}")}");
            }
        }
    }

    private static bool HasDisagreeingLaunch(double first, double second, double third)
    {
        static bool PairAgrees(double left, double right, double other)
        {
            double lower = Math.Min(left, right);
            double higher = Math.Max(left, right);
            return higher - lower <= lower * 0.05
                && (other - higher > higher * 0.10 || lower - other > other * 0.10);
        }

        return PairAgrees(first, second, third) || PairAgrees(first, third, second) || PairAgrees(second, third, first);
    }

    private string FormatCompletedBenchmarkLine(BenchmarkCase benchmarkCase, BenchmarkReport report)
    {
        string label = FormatBenchmarkMethodLabel(benchmarkCase);
        string paddedLabel = label.Length < _methodColumnWidth
            ? label.PadRight(_methodColumnWidth)
            : label;

        if (!report.Success || report.ResultStatistics is null)
        {
            return $"{Colorize(AnsiRed, "✗")} {paddedLabel}   {Colorize(AnsiRed, "FAILED")}";
        }

        string mean = FormatTime(report.ResultStatistics.Mean).PadLeft(10);
        string error = $"±{FormatTime(report.ResultStatistics.ConfidenceInterval.Margin)}".PadLeft(11);

        StringBuilder sb = new();
        sb.Append(Colorize(AnsiGreen, "✓"));
        sb.Append(' ');
        sb.Append(paddedLabel);
        sb.Append("  ");
        sb.Append(mean);
        sb.Append("  ");
        sb.Append(Colorize(AnsiDim, error));

        if (benchmarkCase.Config.HasMemoryDiagnoser())
        {
            long? allocatedBytes = report.GcStats.GetBytesAllocatedPerOperation(benchmarkCase);
            if (allocatedBytes is { } bytes)
            {
                sb.Append("  ");
                sb.Append(Colorize(AnsiDim, FormatBytes(bytes).PadLeft(9)));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    ///  Commits any <paramref name="permanentLines"/> above the live region and updates the live
    ///  region to display <paramref name="liveLines"/>.
    /// </summary>
    /// <remarks>
    ///  Maintains the cursor invariant that, after every render, the terminal cursor sits at
    ///  column 0 on the row immediately below the last rendered live line (row
    ///  <c>_renderedLiveLines.Count</c>).
    /// </remarks>
    private void RenderLocked(IReadOnlyList<string> permanentLines, IReadOnlyList<string> liveLines)
    {
        if (!_useAnsi)
        {
            foreach (string line in permanentLines)
            {
                Console.WriteLine(StripAnsi(line));
            }

            return;
        }

        // Truncate every live line to the viewport width so lines never soft-wrap; soft-wrapping
        // would add extra physical terminal rows and throw off relative cursor-up calculations.
        int maxWidth = GetMaxLineWidth();
        List<string> newLiveLines = new(liveLines.Count);
        for (int i = 0; i < liveLines.Count; i++)
        {
            newLiveLines.Add(TruncateAnsi(liveLines[i], maxWidth));
        }

        int oldCount = _renderedLiveLines.Count;
        int newCount = newLiveLines.Count;

        // When only the live region is updating, diff row by row so unchanged rows are untouched.
        if (permanentLines.Count == 0)
        {
            RenderLiveDiffLocked(newLiveLines, oldCount, newCount);
            return;
        }

        StringBuilder output = new();
        output.Append(AnsiBeginSyncUpdate);

        // Move back to the top of the previous live region so permanent lines overwrite it in place.
        if (oldCount > 0)
        {
            output.Append($"\x1b[{oldCount}A\r");
        }

        for (int i = 0; i < permanentLines.Count; i++)
        {
            output.Append(permanentLines[i]);
            output.Append(AnsiEraseToEndOfLine);
            output.Append('\n');
        }

        for (int i = 0; i < newCount; i++)
        {
            output.Append(newLiveLines[i]);
            output.Append(AnsiEraseToEndOfLine);
            output.Append('\n');
        }

        // Clear any leftover rows if the combined output is shorter than the previous live block,
        // then move the cursor back up to preserve the bottom-of-live-region invariant.
        int writtenLines = permanentLines.Count + newCount;
        if (writtenLines < oldCount)
        {
            int extraLines = oldCount - writtenLines;
            for (int i = 0; i < extraLines; i++)
            {
                output.Append(AnsiEraseToEndOfLine);
                output.Append('\n');
            }

            output.Append($"\x1b[{extraLines}A\r");
        }

        output.Append(AnsiEndSyncUpdate);
        SetRenderedLiveLinesLocked(newLiveLines);
        Console.Write(output.ToString());
    }

    // Updates only live-region rows whose rendered text changed, leaving unchanged rows (such as
    // completed Jitting/Pilot/Warmup stages) untouched on screen.
    private void RenderLiveDiffLocked(List<string> newLiveLines, int oldCount, int newCount)
    {
        if (oldCount == newCount)
        {
            bool anyChanged = false;
            for (int i = 0; i < newCount; i++)
            {
                if (!string.Equals(_renderedLiveLines[i], newLiveLines[i], StringComparison.Ordinal))
                {
                    anyChanged = true;
                    break;
                }
            }

            if (!anyChanged)
            {
                return;
            }
        }

        StringBuilder output = new();
        output.Append(AnsiBeginSyncUpdate);

        // Cursor begins at column 0 on row oldCount (immediately below the currently rendered live block).
        int cursorRow = oldCount;
        int commonCount = Math.Min(oldCount, newCount);

        for (int i = 0; i < commonCount; i++)
        {
            if (string.Equals(_renderedLiveLines[i], newLiveLines[i], StringComparison.Ordinal))
            {
                continue;
            }

            MoveCursorToRow(output, ref cursorRow, i);
            output.Append(newLiveLines[i]);
            output.Append(AnsiEraseToEndOfLine);
        }

        if (newCount > oldCount)
        {
            MoveCursorToRow(output, ref cursorRow, oldCount);
            for (int i = oldCount; i < newCount; i++)
            {
                output.Append(newLiveLines[i]);
                output.Append(AnsiEraseToEndOfLine);
                output.Append('\n');
            }

            cursorRow = newCount;
        }
        else if (newCount < oldCount)
        {
            for (int i = newCount; i < oldCount; i++)
            {
                MoveCursorToRow(output, ref cursorRow, i);
                output.Append(AnsiEraseToEndOfLine);
            }

            MoveCursorToRow(output, ref cursorRow, newCount);
        }
        else
        {
            MoveCursorToRow(output, ref cursorRow, newCount);
        }

        output.Append(AnsiEndSyncUpdate);
        SetRenderedLiveLinesLocked(newLiveLines);
        Console.Write(output.ToString());
    }

    private void SetRenderedLiveLinesLocked(List<string> newLiveLines)
    {
        _renderedLiveLines.Clear();
        _renderedLiveLines.AddRange(newLiveLines);
    }

    private static void MoveCursorToRow(StringBuilder output, ref int currentRow, int targetRow)
    {
        if (targetRow < currentRow)
        {
            output.Append($"\x1b[{currentRow - targetRow}A\r");
        }
        else if (targetRow > currentRow)
        {
            output.Append($"\x1b[{targetRow - currentRow}B\r");
        }
        else
        {
            output.Append('\r');
        }

        currentRow = targetRow;
    }

    private void UpdateBenchmarkTitleLocked()
    {
        if (_currentBenchmark is null)
        {
            return;
        }

        int currentIndex = Math.Min(_completedBenchmarks + 1, Math.Max(_totalBenchmarks, 1));
        int totalCount = Math.Max(_totalBenchmarks, currentIndex);
        string shortClassName = GetShortTypeName(_currentBenchmark.Descriptor.Type);
        string methodLabel = FormatBenchmarkMethodLabel(_currentBenchmark);

        string title = _totalLaunches > 1
            ? $"{currentIndex}/{totalCount} [{shortClassName}] {methodLabel} (Launch {_currentLaunch}/{_totalLaunches})"
            : $"{currentIndex}/{totalCount} [{shortClassName}] {methodLabel}";

        SetConsoleTitle(title);
    }

    private void HideCursorLocked()
    {
        if (_useAnsi && !_cursorHidden)
        {
            Console.Write(AnsiHideCursor);
            _cursorHidden = true;
        }
    }

    private void RestoreCursorLocked()
    {
        if (_useAnsi && _cursorHidden)
        {
            Console.Write(AnsiShowCursor);
            _cursorHidden = false;
        }
    }

    private void RestoreConsoleModeLocked()
    {
        if (_originalConsoleMode is not null)
        {
            NativeMethods.RestoreConsoleMode(_originalConsoleMode);
            _originalConsoleMode = null;
        }
    }

    private void RestoreConsoleTitle()
    {
        if (_originalConsoleTitle is not null)
        {
            SetConsoleTitle(_originalConsoleTitle);
        }
    }

    private string Colorize(string ansiCode, string text)
        => _useAnsi ? $"{ansiCode}{text}{AnsiReset}" : text;

    private string FormatBenchmarkMethodLabel(BenchmarkCase benchmarkCase, bool includeType = false)
    {
        string method = benchmarkCase.Descriptor.WorkloadMethodDisplayInfo;
        if (includeType)
        {
            method = $"{benchmarkCase.Descriptor.Type.Name}.{method}";
        }

        if (_twoPass)
        {
            method = $"[{benchmarkCase.Job.Id}] {method}";
        }

        return benchmarkCase.HasParameters ? $"{method} [{benchmarkCase.Parameters.DisplayInfo}]" : method;
    }

    private static string GetShortTypeName(Type type)
    {
        const string suffix = "Benchmark";
        string name = type.Name;
        return name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal)
            ? name.Substring(0, name.Length - suffix.Length)
            : name;
    }

    private static int ResolveLaunchCount(BenchmarkCase benchmarkCase)
    {
        int launchCount = benchmarkCase.Job.Run.LaunchCount;
        return launchCount > 0 ? launchCount : 1;
    }

    private static string FormatRuntimeBanner(BuildPartition? partition)
    {
#if NETFRAMEWORK
        const string hostTfm = "net472";
#else
        const string hostTfm = "net11.0";
#endif
        string benchmarkDotNet = BenchmarkDotNetInfo.Instance.BrandTitle;
        if (partition is not null)
        {
            BenchmarkCase benchmark = partition.RepresentativeBenchmarkCase;
            IToolchain toolchain = benchmark.Job.Infrastructure.Toolchain ?? partition.Runtime.GetDefaultToolchain(benchmark);
            string? tfm = toolchain switch
            {
                IHasSettings { Settings: DotNetCliSettings settings } => settings.TargetFrameworkMoniker,
                RoslynFrameworkToolchain => hostTfm,
                _ => null,
            };
            string framework = string.IsNullOrEmpty(tfm) ? string.Empty : $"{tfm}, ";
            string platform = partition.Platform.ToString();
            string jit = partition.Jit switch
            {
                Jit.LegacyJit => " LegacyJIT",
                Jit.RyuJit => " RyuJIT",
                _ => string.Empty,
            };

            return $"{partition.Runtime} ({framework}{platform}{jit}) — {benchmarkDotNet}";
        }

        string runtime = RuntimeInformation.FrameworkDescription.Trim();
        return $"{runtime} ({hostTfm}, {RuntimeInformation.ProcessArchitecture}) — {benchmarkDotNet}";
    }

    private static bool TryParseLaunchLine(string line, out int currentLaunch, out int totalLaunches)
    {
        const string prefix = "// Launch: ";
        currentLaunch = 0;
        totalLaunches = 0;

        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = line.Substring(prefix.Length);
        int slashIndex = rest.IndexOf('/');
        if (slashIndex <= 0)
        {
            return false;
        }

        return int.TryParse(rest.Substring(0, slashIndex).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out currentLaunch)
            && int.TryParse(rest.Substring(slashIndex + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out totalLaunches);
    }

    // Parses BenchmarkDotNet's per-iteration log lines, e.g.:
    //   "WorkloadActual   4: 1048576 op, 668408300.00 ns, 637.4438 ns/op"
    private static bool TryParseIterationLine(
        string line,
        out string stageDisplayName,
        out bool isActual,
        out bool isPilot,
        out int iterationIndex,
        out double perOpNanoseconds)
    {
        stageDisplayName = string.Empty;
        isActual = false;
        isPilot = false;
        iterationIndex = 0;
        perOpNanoseconds = 0;

        int colonIndex = line.IndexOf(':');
        if (colonIndex <= 0)
        {
            return false;
        }

        string header = line.Substring(0, colonIndex);
        int firstSpace = header.IndexOf(' ');
        if (firstSpace <= 0)
        {
            return false;
        }

        string rawStage = header.Substring(0, firstSpace);
        switch (rawStage)
        {
            case "OverheadJitting":
                stageDisplayName = "Overhead Jitting";
                break;
            case "OverheadWarmup":
                stageDisplayName = "Overhead Warmup";
                break;
            case "OverheadActual":
                stageDisplayName = "Overhead Actual";
                break;
            case "WorkloadJitting":
                stageDisplayName = "Jitting";
                break;
            case "WorkloadPilot":
                stageDisplayName = "Pilot";
                isPilot = true;
                break;
            case "WorkloadWarmup":
                stageDisplayName = "Warmup";
                break;
            case "WorkloadActual":
                stageDisplayName = "Actual";
                isActual = true;
                break;
            case "WorkloadExtra":
                stageDisplayName = "Extra";
                break;
            default:
                return false;
        }

        if (!int.TryParse(header.Substring(firstSpace + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out iterationIndex))
        {
            return false;
        }

        // Format: "<ops> op, <total> <unit>, <perOp> <unit>/op"
        int lastComma = line.LastIndexOf(',');
        if (lastComma <= colonIndex)
        {
            return false;
        }

        string perOpSegment = line.Substring(lastComma + 1).Trim();
        if (!perOpSegment.EndsWith("/op", StringComparison.Ordinal))
        {
            return false;
        }

        perOpSegment = perOpSegment.Substring(0, perOpSegment.Length - 3).Trim();
        int unitSpace = perOpSegment.LastIndexOf(' ');
        if (unitSpace <= 0)
        {
            return false;
        }

        string numberText = perOpSegment.Substring(0, unitSpace).Trim();
        string unit = perOpSegment.Substring(unitSpace + 1).Trim();

        if (!double.TryParse(numberText, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double value))
        {
            return false;
        }

        double multiplier = unit switch
        {
            "ns" => 1.0,
            "us" or "\u03BCs" or "\u00B5s" => 1_000.0,
            "ms" => 1_000_000.0,
            "s" => 1_000_000_000.0,
            _ => 0.0,
        };

        if (multiplier == 0.0)
        {
            return false;
        }

        perOpNanoseconds = value * multiplier;
        return true;
    }

    private static string FormatTime(double nanoseconds)
    {
        if (double.IsNaN(nanoseconds) || double.IsInfinity(nanoseconds))
        {
            return "N/A";
        }

        double abs = Math.Abs(nanoseconds);
        if (abs < 1_000.0)
        {
            return FormattableString.Invariant($"{nanoseconds:0.0} ns");
        }

        if (abs < 1_000_000.0)
        {
            return FormattableString.Invariant($"{nanoseconds / 1_000.0:0.0} us");
        }

        if (abs < 1_000_000_000.0)
        {
            return FormattableString.Invariant($"{nanoseconds / 1_000_000.0:0.00} ms");
        }

        return FormattableString.Invariant($"{nanoseconds / 1_000_000_000.0:0.00} s");
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return FormattableString.Invariant($"{bytes} B");
        }

        if (bytes < 1024 * 1024)
        {
            return FormattableString.Invariant($"{bytes / 1024.0:0.00} KB");
        }

        return FormattableString.Invariant($"{bytes / (1024.0 * 1024.0):0.00} MB");
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 60)
        {
            return FormatElapsedSeconds(elapsed);
        }

        return elapsed.TotalHours >= 1
            ? elapsed.ToString(@"h\:mm\:ss\.f", CultureInfo.InvariantCulture)
            : elapsed.ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
    }

    private static string FormatElapsedSeconds(TimeSpan elapsed)
        => FormattableString.Invariant($"{elapsed.TotalSeconds:0.0}s");

    private static int GetMaxLineWidth()
    {
        try
        {
            int width = Console.WindowWidth;
            return width > 20 ? width - 1 : 79;
        }
        catch
        {
            return 119;
        }
    }

    // Truncates by visible character count while skipping ANSI SGR escape sequences (\x1b[...m),
    // appending AnsiReset when truncated so styles do not bleed onto following lines.
    private static string TruncateAnsi(string text, int maxVisibleWidth)
    {
        if (maxVisibleWidth <= 0 || text.Length == 0)
        {
            return string.Empty;
        }

        int visibleCount = 0;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                int end = text.IndexOf('m', i + 2);
                if (end != -1)
                {
                    i = end + 1;
                    continue;
                }
            }

            visibleCount++;
            if (visibleCount > maxVisibleWidth)
            {
                return text.Substring(0, i) + AnsiReset;
            }

            i++;
        }

        return text;
    }

    private static string StripAnsi(string text)
    {
        if (text.IndexOf('\x1b') < 0)
        {
            return text;
        }

        StringBuilder sb = new(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                int end = text.IndexOf('m', i + 2);
                if (end != -1)
                {
                    i = end + 1;
                    continue;
                }
            }

            sb.Append(text[i]);
            i++;
        }

        return sb.ToString();
    }

    private static string? TryGetConsoleTitle()
    {
        // Console.Title's getter is only supported on Windows (throws PlatformNotSupportedException elsewhere).
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        try
        {
            return Console.Title;
        }
        catch
        {
            return null;
        }
    }

    private static void SetConsoleTitle(string title)
    {
        try
        {
            Console.Title = title;
        }
        catch
        {
            // Ignore hosts that do not support modifying the console title.
        }
    }

    private static void TryEnableUtf8Output()
    {
        if (Console.IsOutputRedirected)
        {
            return;
        }

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // Ignore hosts that do not allow changing output encoding.
        }
    }

    /// <summary>
    ///  Tracks iteration count and running mean for a single BenchmarkDotNet execution stage
    ///  (such as <c>Jitting</c>, <c>Pilot</c>, <c>Warmup</c>, or <c>Actual</c>).
    /// </summary>
    private sealed class StageProgress(string name)
    {
        private double _totalNanoseconds;

        public string Name { get; } = name;

        public int Iterations { get; private set; }

        public double MeanNanoseconds => Iterations > 0 ? _totalNanoseconds / Iterations : 0;

        public void AddSample(double nanoseconds)
        {
            Iterations++;
            _totalNanoseconds += nanoseconds;
        }

        public void Reset()
        {
            Iterations = 0;
            _totalNanoseconds = 0;
        }
    }

    /// <summary>
    ///  Forwards BenchmarkDotNet <see cref="EventProcessor"/> lifecycle callbacks to the owning
    ///  <see cref="BenchmarkTerminalDisplay"/>.
    /// </summary>
    private sealed class DisplayEventProcessor(BenchmarkTerminalDisplay owner) : EventProcessor
    {
        public override void OnStartValidationStage()
            => owner.OnStartValidationStage();

        public override void OnValidationError(ValidationError validationError)
            => owner.OnValidationError(validationError);

        public override void OnEndValidationStage()
            => owner.OnEndValidationStage();

        public override void OnStartBuildStage(IReadOnlyList<BuildPartition> buildPartitions)
            => owner.OnStartBuildStage(buildPartitions);

        public override void OnBuildComplete(BuildPartition buildPartition, BuildResult buildResult)
            => owner.OnBuildComplete(buildPartition, buildResult);

        public override void OnEndBuildStage()
            => owner.OnEndBuildStage();

        public override void OnStartRunStage()
            => owner.OnStartRunStage();

        public override void OnStartRunBenchmarksInType(Type type, IReadOnlyList<BenchmarkCase> benchmarks)
            => owner.OnStartRunBenchmarksInType(type, benchmarks);

        public override void OnStartRunBenchmark(BenchmarkCase benchmarkCase)
            => owner.OnStartRunBenchmark(benchmarkCase);

        public override void OnEndRunBenchmark(BenchmarkCase benchmarkCase, BenchmarkReport report)
            => owner.OnEndRunBenchmark(benchmarkCase, report);

        public override void OnEndRunBenchmarksInType(Type type, Summary summary)
            => owner.OnEndRunBenchmarksInType(type, summary);

        public override void OnEndRunStage()
            => owner.OnEndRunStage();
    }
}
