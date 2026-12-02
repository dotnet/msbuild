// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Build.Shared;
using static Microsoft.Build.Framework.Telemetry.BuildInsights;

namespace Microsoft.Build.Framework.Telemetry
{
    internal static class TelemetryDataUtils
    {
        internal const int CurrentBuildInsightsSchemaVersion = 2;
        internal const string BuildInsightsSchemaVersionPropertyName = "BuildInsightsSchemaVersion";

        /// <summary>
        /// Known Microsoft task factory type names that should not be hashed.
        /// </summary>
        private static readonly HashSet<string> KnownTaskFactoryNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "AssemblyTaskFactory",
            "TaskHostFactory",
            "CodeTaskFactory",
            "RoslynCodeTaskFactory",
            "XamlTaskFactory",
            "IntrinsicTaskFactory",
        };

        /// <summary>
        /// Namespace prefix of the types that are treated as Microsoft types, see <see cref="GetHashedUnlessMicrosoftType"/>.
        /// </summary>
        private const string MicrosoftNamespacePrefix = "Microsoft.";

        /// <summary>
        /// Transforms collected telemetry data to format recognized by the telemetry infrastructure.
        /// </summary>
        /// <param name="telemetryData">Data about tasks and target forwarded from nodes.</param>
        /// <param name="includeTasksDetails">Controls whether Task details should attached to the telemetry.</param>
        /// <param name="includeTargetDetails">Controls whether Target details should be attached to the telemetry.</param>
        /// <param name="directoryCacheEnabled">Whether the change wave that enables the shared directory cache is enabled.</param>
        /// <returns>Node Telemetry data wrapped in <see cref="IActivityTelemetryDataHolder"/> a list of properties that can be attached as tags to a <see cref="IActivity"/>.</returns>
        public static IActivityTelemetryDataHolder? AsActivityDataHolder(this IWorkerNodeTelemetryData? telemetryData, bool includeTasksDetails, bool includeTargetDetails, bool directoryCacheEnabled = true)
        {
            if (telemetryData == null)
            {
                return null;
            }

            var targetsSummary = new TargetsSummaryConverter();
            targetsSummary.Process(telemetryData.TargetsExecutionData);

            var tasksSummary = new TasksSummaryConverter();
            tasksSummary.Process(telemetryData.TasksExecutionData);

            var incrementality = ComputeIncrementalityInfo(telemetryData);

            var buildInsights = new BuildInsights(
                includeTasksDetails ? GetTasksDetails(telemetryData.TasksExecutionData) : [],
                includeTargetDetails ? GetTargetsDetails(telemetryData.TargetsExecutionData) : [],
                GetTargetsSummary(targetsSummary),
                GetTasksSummary(tasksSummary),
                incrementality,
                GetDirectoryCacheInfo(telemetryData.DirectoryCacheCounters, directoryCacheEnabled));

            return new NodeTelemetry(buildInsights);
        }

        /// <summary>
        /// Summarizes the shared directory cache outcomes reported by the nodes of a build.
        /// </summary>
        internal static DirectoryCacheInfo GetDirectoryCacheInfo(IReadOnlyList<long>? counters, bool enabled)
        {
            var nonzero = new Dictionary<string, long>();
            string? primaryUnavailableReason = null;
            long available = 0;
            long unavailable = 0;
            long mostFrequent = 0;
            for (int i = 0; counters is not null && i < counters.Count && i < DirectoryCacheStatistics.CounterCount; i++)
            {
                long value = counters[i];
                if (value == 0)
                {
                    continue;
                }

                var counter = (DirectoryCacheCounter)i;
                nonzero[DirectoryCacheStatistics.GetName(i)] = value;
                if (counter is DirectoryCacheCounter.StampReads or DirectoryCacheCounter.StampVerifiedReuse)
                {
                    available += value;
                }
                else if (counter is >= DirectoryCacheCounter.StampUnavailableNoDriveLetter and <= DirectoryCacheCounter.StampUnavailableOther)
                {
                    unavailable += value;
                    if (value > mostFrequent)
                    {
                        mostFrequent = value;
                        primaryUnavailableReason = DirectoryCacheStatistics.GetName(i);
                    }
                }
            }

            string status;
            if (!enabled)
            {
                status = "DisabledByChangeWave";
            }
            else if (!nonzero.ContainsKey(nameof(DirectoryCacheCounter.EvaluationsUsingCache)))
            {
                status = nonzero.ContainsKey(nameof(DirectoryCacheCounter.EvaluationsWithCallerContext)) ? "NotUsedCallerContext" : "NotUsed";
            }
            else if (available == 0 && unavailable == 0)
            {
                status = "NotUsed";
            }
            else
            {
                status = unavailable == 0 ? "Active" : available == 0 ? "Unavailable" : "PartiallyAvailable";
            }

            return new DirectoryCacheInfo(status, primaryUnavailableReason, nonzero);
        }

        /// <summary>
        /// Converts targets details to a list of custom objects for telemetry.
        /// </summary>
        private static List<TargetDetailInfo> GetTargetsDetails(Dictionary<TaskOrTargetTelemetryKey, TargetExecutionStats> targetsDetails)
        {
            var result = new List<TargetDetailInfo>();

            foreach (KeyValuePair<TaskOrTargetTelemetryKey, TargetExecutionStats> valuePair in targetsDetails)
            {
                string targetName = ShouldHashKey(valuePair.Key) ? GetHashed(valuePair.Key.Name) : valuePair.Key.Name;

                result.Add(new TargetDetailInfo(
                    targetName,
                    valuePair.Value.WasExecuted,
                    valuePair.Key.IsCustom,
                    valuePair.Key.IsNuget,
                    valuePair.Key.IsMetaProj,
                    valuePair.Value.SkipReason));
            }

            return result;

            static bool ShouldHashKey(TaskOrTargetTelemetryKey key) => key.IsCustom || key.IsMetaProj;
        }

        internal record TargetDetailInfo(string Name, bool WasExecuted, bool IsCustom, bool IsNuget, bool IsMetaProj, TargetSkipReason SkipReason);

        /// <summary>
        /// Converts tasks details to a list of custom objects for telemetry.
        /// </summary>
        internal static List<TaskDetailInfo> GetTasksDetails(
            Dictionary<TaskOrTargetTelemetryKey, TaskExecutionStats> tasksDetails)
        {
            var result = new List<TaskDetailInfo>();

            foreach (KeyValuePair<TaskOrTargetTelemetryKey, TaskExecutionStats> valuePair in tasksDetails)
            {
                if (valuePair.Value.ExecutionsCount == 0)
                {
                    continue;
                }

                string taskName = valuePair.Key.IsCustom ? GetHashed(valuePair.Key.Name) : valuePair.Key.Name;
                string? factoryName = GetFactoryNameForTelemetry(valuePair.Value.TaskFactoryName);

                result.Add(new TaskDetailInfo(
                    taskName,
                    valuePair.Value.CumulativeExecutionTime.TotalMilliseconds,
                    valuePair.Value.ExecutionsCount,
                    GetMemoryBytes(valuePair.Value),
                    valuePair.Key.IsCustom,
                    valuePair.Key.IsNuget,
                    factoryName,
                    valuePair.Value.TaskHostRuntime));
            }

            return result;
        }

        private static long? GetMemoryBytes(TaskExecutionStats stats) =>
#if NET
            stats.TotalMemoryBytes;
#else
            null;
#endif

        /// <summary>
        /// Gets the factory name for telemetry, hashing custom factory names.
        /// </summary>
        private static string? GetFactoryNameForTelemetry(string? factoryName)
        {
            if (string.IsNullOrEmpty(factoryName))
            {
                return null;
            }

            return KnownTaskFactoryNames.Contains(factoryName!) ? factoryName : GetHashed(factoryName!);
        }

        /// <summary>
        /// Depending on the platform, hash the value using an available mechanism.
        /// </summary>
        internal static string GetHashed(object value) => Sha256Hasher.Hash(value?.ToString() ?? "");

        /// <summary>
        /// Gets the full name of a type for telemetry. The name of a type in a <c>Microsoft.</c> namespace is reported as is,
        /// which identifies the Microsoft components that are in use. Any other name can reveal customer data, so it is hashed.
        /// </summary>
        /// <remarks>
        /// The prefix marks Microsoft types only by convention, so a custom type that is declared in a <c>Microsoft.</c> namespace is reported as is.
        /// The comparison is ordinal: <c>MicrosoftFoo.Bar</c> and <c>microsoft.foo.Bar</c> are hashed.
        /// The name of a constructed generic type is always hashed, because it lists the assembly-qualified names of its type arguments, and those can be custom.
        /// </remarks>
        /// <param name="typeName">The full name of the type, as returned by <see cref="Type.FullName"/>.</param>
        internal static string GetHashedUnlessMicrosoftType(string? typeName)
        {
            if (typeName is not null
                && typeName.StartsWith(MicrosoftNamespacePrefix, StringComparison.Ordinal)
                && typeName.IndexOf('[') < 0)
            {
                return typeName;
            }

            return GetHashed(typeName ?? string.Empty);
        }

        // https://github.com/dotnet/sdk/blob/8bd19a2390a6bba4aa80d1ac3b6c5385527cc311/src/Cli/Microsoft.DotNet.Cli.Utils/Sha256Hasher.cs + workaround for netstandard2.0
        private static class Sha256Hasher
        {
            /// <summary>
            /// The hashed mac address needs to be the same hashed value as produced by the other distinct sources given the same input. (e.g. VsCode)
            /// </summary>
            public static string Hash(string text)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
#if NET
                byte[] hash = SHA256.HashData(bytes);
#if NET9_0_OR_GREATER
                return System.Convert.ToHexStringLower(hash);
#else
                return Convert.ToHexString(hash).ToLowerInvariant();
#endif

#else
                // Create the SHA256 object and compute the hash
                using (var sha256 = SHA256.Create())
                {
                    byte[] hash = sha256.ComputeHash(bytes);

                    // Convert the hash bytes to a lowercase hex string (manual loop approach)
                    var sb = new StringBuilder(hash.Length * 2);
                    foreach (byte b in hash)
                    {
                        sb.AppendFormat("{0:x2}", b);
                    }

                    return sb.ToString();
                }
#endif
            }
        }

        internal record TaskDetailInfo(string Name, double TotalMilliseconds, int ExecutionsCount, long? TotalMemoryBytes, bool IsCustom, bool IsNuget, string? FactoryName, string? TaskHostRuntime);

        /// <summary>
        /// Converts targets summary to a custom object for telemetry.
        /// </summary>
        private static TargetsSummaryInfo GetTargetsSummary(TargetsSummaryConverter summary)
        {
            return new TargetsSummaryInfo(
                CreateTargetStats(summary.LoadedBuiltinTargetInfo, summary.LoadedCustomTargetInfo),
                CreateTargetStats(summary.ExecutedBuiltinTargetInfo, summary.ExecutedCustomTargetInfo));

            static TargetStatsInfo CreateTargetStats(
                TargetsSummaryConverter.TargetInfo builtinInfo,
                TargetsSummaryConverter.TargetInfo customInfo)
            {
                var microsoft = builtinInfo.Total > 0
                    ? new TargetCategoryInfo(builtinInfo.Total, builtinInfo.FromNuget, builtinInfo.FromMetaproj)
                    : null;

                var custom = customInfo.Total > 0
                    ? new TargetCategoryInfo(customInfo.Total, customInfo.FromNuget, customInfo.FromMetaproj)
                    : null;

                return new TargetStatsInfo(builtinInfo.Total + customInfo.Total, microsoft, custom);
            }
        }

        internal record TargetsSummaryInfo(TargetStatsInfo Loaded, TargetStatsInfo Executed);

        internal record TargetStatsInfo(int Total, TargetCategoryInfo? Microsoft, TargetCategoryInfo? Custom);

        internal record TargetCategoryInfo(int Total, int FromNuget, int FromMetaproj);

        /// <summary>
        /// Converts tasks summary to a custom object for telemetry.
        /// </summary>
        private static TasksSummaryInfo GetTasksSummary(TasksSummaryConverter summary)
        {
            var microsoft = CreateTaskStats(summary.BuiltinTasksInfo.Total, summary.BuiltinTasksInfo.FromNuget);
            var custom = CreateTaskStats(summary.CustomTasksInfo.Total, summary.CustomTasksInfo.FromNuget);

            return new TasksSummaryInfo(microsoft, custom);

            static TaskCategoryStats? CreateTaskStats(TaskExecutionStats total, TaskExecutionStats fromNuget)
            {
                var totalStats = total.ExecutionsCount > 0
                    ? new TaskStatsInfo(
                        total.ExecutionsCount,
                        total.CumulativeExecutionTime.TotalMilliseconds,
                        GetMemoryBytes(total))
                    : null;

                var nugetStats = fromNuget.ExecutionsCount > 0
                    ? new TaskStatsInfo(
                        fromNuget.ExecutionsCount,
                        fromNuget.CumulativeExecutionTime.TotalMilliseconds,
                        GetMemoryBytes(fromNuget))
                    : null;

                return (totalStats != null || nugetStats != null)
                    ? new TaskCategoryStats(totalStats, nugetStats)
                    : null;
            }
        }

        private class TargetsSummaryConverter
        {
            internal TargetInfo LoadedBuiltinTargetInfo { get; } = new();

            internal TargetInfo LoadedCustomTargetInfo { get; } = new();

            internal TargetInfo ExecutedBuiltinTargetInfo { get; } = new();

            internal TargetInfo ExecutedCustomTargetInfo { get; } = new();

            /// <summary>
            /// Processes target execution data to compile summary statistics for both built-in and custom targets.
            /// </summary>
            public void Process(Dictionary<TaskOrTargetTelemetryKey, TargetExecutionStats> targetsExecutionData)
            {
                foreach (var kv in targetsExecutionData)
                {
                    GetTargetInfo(kv.Key, isExecuted: false).Increment(kv.Key);

                    // Update executed targets statistics (only if executed)
                    if (kv.Value.WasExecuted)
                    {
                        GetTargetInfo(kv.Key, isExecuted: true).Increment(kv.Key);
                    }
                }
            }

            private TargetInfo GetTargetInfo(TaskOrTargetTelemetryKey key, bool isExecuted) =>
                (key.IsCustom, isExecuted) switch
                {
                    (true, true) => ExecutedCustomTargetInfo,
                    (true, false) => LoadedCustomTargetInfo,
                    (false, true) => ExecutedBuiltinTargetInfo,
                    (false, false) => LoadedBuiltinTargetInfo,
                };

            internal class TargetInfo
            {
                public int Total { get; private set; }

                public int FromNuget { get; private set; }

                public int FromMetaproj { get; private set; }

                internal void Increment(TaskOrTargetTelemetryKey key)
                {
                    Total++;
                    if (key.IsNuget)
                    {
                        FromNuget++;
                    }

                    if (key.IsMetaProj)
                    {
                        FromMetaproj++;
                    }
                }
            }
        }

        private class TasksSummaryConverter
        {
            internal TasksInfo BuiltinTasksInfo { get; } = new();

            internal TasksInfo CustomTasksInfo { get; } = new();

            /// <summary>
            /// Processes task execution data to compile summary statistics for both built-in and custom tasks.
            /// </summary>
            public void Process(Dictionary<TaskOrTargetTelemetryKey, TaskExecutionStats> tasksExecutionData)
            {
                foreach (KeyValuePair<TaskOrTargetTelemetryKey, TaskExecutionStats> kv in tasksExecutionData)
                {
                    var taskInfo = kv.Key.IsCustom ? CustomTasksInfo : BuiltinTasksInfo;
                    taskInfo.Total.Accumulate(kv.Value);

                    if (kv.Key.IsNuget)
                    {
                        taskInfo.FromNuget.Accumulate(kv.Value);
                    }
                }
            }

            internal class TasksInfo
            {
                public TaskExecutionStats Total { get; } = TaskExecutionStats.CreateEmpty();

                public TaskExecutionStats FromNuget { get; } = TaskExecutionStats.CreateEmpty();
            }
        }

        /// <summary>
        /// Threshold ratio at or above which a build is classified as incremental:
        /// at least 70% of the target instances with Inputs and Outputs were up to date.
        /// </summary>
        private const double IncrementalBuildThreshold = 0.70;

        /// <summary>
        /// Computes build incrementality information from target execution data.
        /// </summary>
        private static BuildInsights.BuildIncrementalityInfo ComputeIncrementalityInfo(IWorkerNodeTelemetryData telemetryData)
        {
            int executedTargets = telemetryData.ExecutedTargetsCount;
            int skippedTargets = telemetryData.SkippedTargetsCount;
            int totalTargets = executedTargets + skippedTargets;

            int upToDateInputOutputTargets = telemetryData.UpToDateInputOutputTargetsCount;
            int inputOutputTargets = upToDateInputOutputTargets + telemetryData.ExecutedInputOutputTargetsCount;

            double incrementalityRatio = inputOutputTargets > 0 ? (double)upToDateInputOutputTargets / inputOutputTargets : 0.0;

            var classification = inputOutputTargets == 0
                ? BuildInsights.BuildType.Unknown
                : incrementalityRatio >= IncrementalBuildThreshold
                    ? BuildInsights.BuildType.Incremental
                    : BuildInsights.BuildType.Full;

            return new BuildInsights.BuildIncrementalityInfo(
                Classification: classification,
                TotalTargetsCount: totalTargets,
                ExecutedTargetsCount: executedTargets,
                SkippedTargetsCount: skippedTargets,
                SkippedDueToUpToDateCount: telemetryData.SkippedDueToUpToDateCount,
                SkippedDueToConditionCount: telemetryData.SkippedDueToConditionCount,
                SkippedDueToPreviouslyBuiltCount: telemetryData.SkippedDueToPreviouslyBuiltCount,
                IncrementalityRatio: incrementalityRatio,
                UpToDateInputOutputTargetsCount: upToDateInputOutputTargets,
                ExecutedInputOutputTargetsCount: telemetryData.ExecutedInputOutputTargetsCount);
        }

        private sealed class NodeTelemetry(BuildInsights insights) : IActivityTelemetryDataHolder
        {
            Dictionary<string, object> IActivityTelemetryDataHolder.GetActivityProperties()
            {
                Dictionary<string, object> properties = new(6)
                {
                    [BuildInsightsSchemaVersionPropertyName] = CurrentBuildInsightsSchemaVersion,
                    [nameof(BuildInsights.TargetsSummary)] = insights.TargetsSummary,
                    [nameof(BuildInsights.TasksSummary)] = insights.TasksSummary,
                };

                AddIfNotEmpty(nameof(BuildInsights.Targets), insights.Targets);
                AddIfNotEmpty(nameof(BuildInsights.Tasks), insights.Tasks);
                AddIfNotNull(nameof(BuildInsights.Incrementality), insights.Incrementality);
                AddIfNotNull(nameof(BuildInsights.DirectoryCache), insights.DirectoryCache);

                return properties;

                void AddIfNotEmpty<T>(string key, List<T> list)
                {
                    if (list.Count > 0)
                    {
                        properties[key] = list;
                    }
                }

                void AddIfNotNull(string key, object? value)
                {
                    if (value != null)
                    {
                        properties[key] = value;
                    }
                }
            }
        }
    }
}
