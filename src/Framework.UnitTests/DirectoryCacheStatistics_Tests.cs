// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Build.Eventing;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public sealed class DirectoryCacheStatistics_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void SnapshotsSumEveryThreadOnceAndReportOnlyNewOutcomes()
    {
        var statistics = new DirectoryCacheStatistics();
        Thread[] threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                statistics.Increment(DirectoryCacheCounter.ListingHits);
            }

            statistics.Add(DirectoryCacheCounter.JournalBytesRead, 10);
        })).ToArray();
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        long[] first = statistics.TakeSnapshot().ShouldNotBeNull();
        first[(int)DirectoryCacheCounter.ListingHits].ShouldBe(4000);
        first[(int)DirectoryCacheCounter.JournalBytesRead].ShouldBe(40);
        statistics.TakeSnapshot().ShouldBeNull("A snapshot reports each outcome once.");

        statistics.Increment(DirectoryCacheCounter.ListingHits);
        statistics.TakeSnapshot().ShouldNotBeNull()[(int)DirectoryCacheCounter.ListingHits].ShouldBe(1);
        statistics.Peek(DirectoryCacheCounter.ListingHits).ShouldBe(4001);
        var other = new DirectoryCacheStatistics();
        other.Increment(DirectoryCacheCounter.ListingHits);
        other.Peek(DirectoryCacheCounter.ListingHits).ShouldBe(1, "Each cache counts only its own outcomes, even on one thread.");
        statistics.Peek(DirectoryCacheCounter.ListingHits).ShouldBe(4001);
    }

    [Fact]
    public void SnapshotsDropTheCountersOfFinishedThreads()
    {
        // Threads that come and go, as with MSBUILDFORCESTA=1, must not add up.
        var statistics = new DirectoryCacheStatistics();
        statistics.Increment(DirectoryCacheCounter.ListingHits);
        for (int i = 0; i < 20; i++)
        {
            var thread = new Thread(() => statistics.Increment(DirectoryCacheCounter.ListingHits));
            thread.Start();
            thread.Join();
        }

        statistics.ThreadBlocks.ShouldBeGreaterThan(1);
        statistics.TakeSnapshot().ShouldNotBeNull()[(int)DirectoryCacheCounter.ListingHits].ShouldBe(21);
        statistics.ThreadBlocks.ShouldBe(1, "Only the counters of this thread, which is still running, remain.");
        statistics.Peek(DirectoryCacheCounter.ListingHits).ShouldBe(21);

        statistics.Increment(DirectoryCacheCounter.ListingHits);
        statistics.TakeSnapshot().ShouldNotBeNull()[(int)DirectoryCacheCounter.ListingHits].ShouldBe(1);
        statistics.Peek(DirectoryCacheCounter.ListingHits).ShouldBe(22);
    }

    [Fact]
    public void ListingAndMissingPathOutcomesRecordTheirReasons()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        long version = 1;
        bool unavailable = false;
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp stamp)
        {
            stamp = new(1, 2, 3, version);
            return unavailable ? DirectoryStampStatus.Unavailable : DirectoryStampStatus.Available;
        }

        var cache = new DirectoryListingCache(Read);
        long Count(DirectoryCacheCounter counter) => cache.Statistics.Peek(counter);
        const FileMatcher.FileSystemEntity files = FileMatcher.FileSystemEntity.Files;

        cache.TryGet(root, files, out _).ShouldBeFalse();
        Count(DirectoryCacheCounter.ListingMissesNotCached).ShouldBe(1);
        cache.Store(root, files, ["a.cs"], new(1, 2, 3, version));
        cache.TryGet(root, files, out _).ShouldBeTrue();
        Count(DirectoryCacheCounter.ListingHits).ShouldBe(1);
        version++;
        cache.TryGet(root, files, out _).ShouldBeFalse();
        Count(DirectoryCacheCounter.ListingMissesChanged).ShouldBe(1);
        cache.Store(root, files, ["a.cs"], new(1, 2, 3, version));
        unavailable = true;
        cache.TryGet(root, files, out _).ShouldBeFalse();
        Count(DirectoryCacheCounter.ListingMissesUnavailable).ShouldBe(1);
        unavailable = false;

        string missing = Path.Combine(root, "missing.txt");
        cache.ProbeMissingPath(missing).ShouldBe(DirectorySnapshotStatus.Mismatch);
        cache.TryRecordProbedMissingPath(missing, FileSystems.Default).ShouldBeTrue();
        Count(DirectoryCacheCounter.MissingPathRecords).ShouldBe(1);
        cache.ProbeMissingPath(missing).ShouldBe(DirectorySnapshotStatus.Valid);
        Count(DirectoryCacheCounter.MissingPathHits).ShouldBe(1);
        cache.ValidateMissingPath(missing).ShouldBe(DirectorySnapshotStatus.Valid);
        Count(DirectoryCacheCounter.MissingPathHits).ShouldBe(1, "Only existence probes count as lookups.");
        version++;
        cache.ProbeMissingPath(missing).ShouldBe(DirectorySnapshotStatus.Mismatch);
        Count(DirectoryCacheCounter.MissingPathMissesChanged).ShouldBe(1);

        File.WriteAllText(missing, "");
        cache.TryRecordProbedMissingPath(missing, FileSystems.Default).ShouldBeFalse();
        Count(DirectoryCacheCounter.MissingPathNotRecordedExists).ShouldBe(1);
        cache.TryRecordMissingPath(missing, FileSystems.Default).ShouldBeFalse();
        Count(DirectoryCacheCounter.MissingPathNotRecordedExists).ShouldBe(1, "Globs record missing paths without counting; only existence probes count.");
    }

    [WindowsOnlyFact]
    public void ProbesInADirectoryThatCannotBeCachedCountTheirReason()
    {
        var cache = new DirectoryListingCache();
        DirectoryListingCache evaluation = cache.CreateEvaluationCache();
        const string unc = @"\\server\share\missing.txt";

        evaluation.TryRecordProbedMissingPath(unc, FileSystems.Default).ShouldBeFalse();
        evaluation.TryRecordProbedMissingPath(unc, FileSystems.Default).ShouldBeFalse();
        cache.Statistics.Peek(DirectoryCacheCounter.StampUnavailableNoDriveLetter).ShouldBe(2, "Recording a missing path reads the folder's current stamp.");
        cache.Statistics.Peek(DirectoryCacheCounter.MissingPathNotRecordedNoStamp).ShouldBe(2);

        cache.CreateEvaluationCache().TryRecordProbedMissingPath(unc, FileSystems.Default).ShouldBeFalse();
        cache.Statistics.Peek(DirectoryCacheCounter.StampUnavailableNoDriveLetter).ShouldBe(3);
    }

    [Fact]
    public void RetentionOutcomesAreCounted()
    {
        DirectoryChangeStamp stamp = new(1, 2, 3, 1);
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp current)
        {
            current = stamp;
            return DirectoryStampStatus.Available;
        }

        var cache = new DirectoryListingCache(Read, maximumCachedBytes: 1024);
        cache.BeginBuild();
        cache.TryAddGlobResult("glob", new GlobResultCache.Entry([new string('a', 1024)], [])).ShouldBeFalse();
        cache.Statistics.Peek(DirectoryCacheCounter.GlobNotStoredCapacity).ShouldBe(1);

        cache.Store("idle", FileMatcher.FileSystemEntity.Files, ["a.cs"], stamp);
        for (int build = 0; build <= DirectoryListingCache.MaximumIdleBuilds; build++)
        {
            cache.BeginBuild();
        }

        cache.Statistics.Peek(DirectoryCacheCounter.IdleEntriesDropped).ShouldBe(1);
    }

    [Fact]
    public void GlobsOverAMissingDirectoryCountEachExistenceProbeOnce()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp stamp)
        {
            stamp = new(1, 2, 3, 1);
            return Directory.Exists(directory) ? DirectoryStampStatus.Available : DirectoryStampStatus.Missing;
        }

        var cache = new DirectoryListingCache(Read);
        void Evaluate()
        {
            DirectoryListingCache evaluation = cache.CreateEvaluationCache();
            var fileSystem = new CachingFileSystemWrapper(FileSystems.Default, evaluation);
            new FileMatcher(fileSystem, new ConcurrentDictionary<string, IReadOnlyList<string>>(), directoryListingCache: evaluation)
                .GetFiles(root, Path.Combine("missing", "*.props")).FileList.ShouldBeEmpty();
        }

        Evaluate();
        cache.Statistics.Peek(DirectoryCacheCounter.MissingPathRecords).ShouldBe(1);
        cache.Statistics.Peek(DirectoryCacheCounter.MissingPathHits).ShouldBe(0, "Recording a missing path is not a reuse.");

        Evaluate();
        cache.Statistics.Peek(DirectoryCacheCounter.GlobHits).ShouldBe(1);
        cache.Statistics.Peek(DirectoryCacheCounter.MissingPathRecords).ShouldBe(1);
        cache.Statistics.Peek(DirectoryCacheCounter.MissingPathHits).ShouldBe(0, "Checking a glob's dependency is not an existence probe.");
    }

    [Fact]
    public void DecisionsAndBuildCountersAreWrittenToTheEventSourceWhenEnabled()
    {
        var statistics = new DirectoryCacheStatistics();
        string path = $"directory-cache-event-{Guid.NewGuid():N}";
        using var listener = new DirectoryCacheListener();

        statistics.Record(DirectoryCacheCounter.ListingMissesChanged, path);
        DirectoryCacheStatistics.Report(statistics.TakeSnapshot().ShouldNotBeNull());

        listener.Events.ShouldContain(e => e.EventId == 117
            && (string)e.Payload![0]! == nameof(DirectoryCacheCounter.ListingMissesChanged) && (string)e.Payload[1]! == path);
        listener.Events.ShouldContain(e => e.EventId == 118 && (string)e.Payload![0]! == "ListingMissesChanged=1");
    }

    private sealed class DirectoryCacheListener : EventListener
    {
        internal readonly ConcurrentQueue<EventWrittenEventArgs> Events = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Build")
            {
                EnableEvents(eventSource, EventLevel.Verbose, MSBuildEventSource.Keywords.DirectoryCache);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) => Events.Enqueue(eventData);
    }
}
