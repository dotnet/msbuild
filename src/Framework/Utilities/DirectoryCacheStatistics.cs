// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Microsoft.Build.Eventing;

namespace Microsoft.Build.Shared;

/// <summary>
/// Outcomes of the shared directory cache and the reasons for misses. Telemetry reports them by name, so a shipped name must
/// not change. Nodes send them to each other by position, which is safe because the nodes of a build run the same MSBuild.
/// </summary>
/// <remarks>
/// The <c>StampUnavailable</c> values must stay together, from <see cref="StampUnavailableNoDriveLetter"/> to
/// <see cref="StampUnavailableOther"/>: telemetry sums them as one range.
/// </remarks>
internal enum DirectoryCacheCounter
{
    EvaluationsUsingCache,

    ListingHits,
    ListingMissesNotCached,
    ListingMissesChanged,
    ListingMissesUnavailable,
    ListingStores,
    ListingNotStoredNoStamp,
    ListingNotStoredTooRecent,
    ListingNotStoredEnumerationFailed,
    ListingNotStoredSymbolicLink,
    ListingNotStoredChangedDuringEnumeration,
    ListingNotStoredCapacity,

    GlobHits,
    GlobMissesNotCached,
    GlobMissesChanged,
    GlobMissesUnavailable,
    GlobNotShareable,
    GlobStores,
    GlobNotStoredListingNotCached,
    GlobNotStoredMissingPathNotRecorded,
    GlobNotStoredUnsupportedPath,
    GlobNotStoredSkippedDirectory,
    GlobNotStoredConflict,
    GlobNotStoredFailed,
    GlobNotStoredUncheckable,
    GlobNotStoredNoDependencies,
    GlobNotStoredCapacity,

    MissingPathHits,
    MissingPathMissesChanged,
    MissingPathMissesUnavailable,
    MissingPathRecords,
    MissingPathNotRecordedUnsupportedPath,
    MissingPathNotRecordedTooRecent,
    MissingPathNotRecordedNoStamp,
    MissingPathNotRecordedExists,
    MissingPathNotRecordedCapacity,

    StampEvaluationReuse,
    StampVerifiedReuse,
    StampReads,
    StampMissing,
    StampUnavailableNoDriveLetter,
    StampUnavailableNotFixedDrive,
    StampUnavailableUnsupportedFileSystem,
    StampUnavailableUnsupportedFileSystemNetwork,
    StampUnavailableUnsupportedFileSystemPlan9,
    StampUnavailableUnsupportedFileSystemOverlay,
    StampUnavailableUnsupportedFileSystemFuse,
    StampUnavailableUnsupportedFileSystemFat,
    StampUnavailableAccessDenied,
    StampUnavailableJournalInactive,
    StampUnavailableInvalidJournal,
    StampUnavailableLinkedPath,
    StampUnavailableJournalCatchUp,
    StampUnavailableOther,

    JournalBytesRead,
    IdleEntriesDropped,

    // Rechecks of hits against the disk; see DirectoryCacheRecheck.
    RecheckedHits,
    RecheckInconclusive,
    StaleListingHits,
    StaleGlobHits,
    StaleMissingPathHits,
    StaleChangedAfterCheck,
    StaleStampUnchanged,
    StaleCoarseTimestamps,
    StaleClockSteppedBack,

    Count,
}

/// <summary>
/// Counts the outcomes of one shared directory cache for telemetry and diagnostics without slowing evaluation.
/// </summary>
/// <remarks>
/// Each thread increments its own counters, so concurrent evaluations never write to shared memory.
/// <see cref="TakeSnapshot"/> sums what every thread counted since the previous snapshot.
/// Per-decision events are written only while an EventSource listener enables
/// <see cref="MSBuildEventSource.Keywords.DirectoryCache"/> at verbose level.
/// </remarks>
internal sealed class DirectoryCacheStatistics
{
    internal const int CounterCount = (int)DirectoryCacheCounter.Count;
    private static readonly string[] s_names = CreateNames();

    // The counters of the statistics this thread used last; a thread normally works for a single build manager or node.
    [ThreadStatic]
    private static DirectoryCacheStatistics? t_owner;

    [ThreadStatic]
    private static int[]? t_counts;

    // Keyed by managed thread ID. A thread that gets the ID of a finished thread continues its counters. TakeSnapshot drops the
    // blocks of finished threads, so threads that come and go, as with MSBUILDFORCESTA=1, don't add up.
    private readonly Dictionary<int, Block> _blocks = [];

    // What the dropped blocks counted, for Peek.
    private readonly long[] _dropped = new long[CounterCount];

    /// <summary>
    /// Counts an outcome that has no path to report.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Increment(DirectoryCacheCounter counter) => GetCounts()[(int)counter]++;

    /// <summary>
    /// Adds <paramref name="value"/> to a counter that has no path to report.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(DirectoryCacheCounter counter, int value) => GetCounts()[(int)counter] += value;

    /// <summary>
    /// Counts an outcome and, when a listener asked for directory cache decisions, reports the path it applies to.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Record(DirectoryCacheCounter counter, string path)
    {
        GetCounts()[(int)counter]++;
        if (MSBuildEventSource.Log.IsEnabled(EventLevel.Verbose, MSBuildEventSource.Keywords.DirectoryCache))
        {
            MSBuildEventSource.Log.DirectoryCacheDecision(s_names[(int)counter], path);
        }
    }

    internal static string GetName(int counter) => s_names[counter];

    /// <summary>
    /// Returns the outcomes counted on all threads since the previous snapshot, or <see langword="null"/> when there were none.
    /// </summary>
    internal long[]? TakeSnapshot()
    {
        var totals = new long[CounterCount];
        bool any = false;
        lock (_blocks)
        {
            List<int>? finished = null;
            foreach (KeyValuePair<int, Block> pair in _blocks)
            {
                Block block = pair.Value;

                // Checked before reading the counts: a finished thread counts nothing more.
                if (block.HasFinished)
                {
                    (finished ??= []).Add(pair.Key);
                }

                for (int counter = 0; counter < CounterCount; counter++)
                {
                    int current = Volatile.Read(ref block.Counts[counter]);
                    // Per-thread counters can wrap; the difference stays exact below 2^32 outcomes between snapshots.
                    long delta = unchecked((uint)(current - block.Reported[counter]));
                    totals[counter] += delta;
                    any |= delta != 0;
                    block.Reported[counter] = current;
                }
            }

            if (finished is not null)
            {
                foreach (int thread in finished)
                {
                    int[] counts = _blocks[thread].Counts;
                    for (int counter = 0; counter < CounterCount; counter++)
                    {
                        _dropped[counter] += counts[counter];
                    }

                    _blocks.Remove(thread);
                }
            }
        }

        return any ? totals : null;
    }

    /// <summary>
    /// For tests: how many threads have counters.
    /// </summary>
    internal int ThreadBlocks
    {
        get
        {
            lock (_blocks)
            {
                return _blocks.Count;
            }
        }
    }

    /// <summary>
    /// For tests: returns how often an outcome was counted, without affecting snapshots.
    /// </summary>
    internal long Peek(DirectoryCacheCounter counter)
    {
        lock (_blocks)
        {
            long total = _dropped[(int)counter];
            foreach (Block block in _blocks.Values)
            {
                total += Volatile.Read(ref block.Counts[(int)counter]);
            }

            return total;
        }
    }

    /// <summary>
    /// Formats the nonzero counters as semicolon-separated name=value pairs.
    /// </summary>
    internal static string Format(IReadOnlyList<long> counters)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < counters.Count && i < CounterCount; i++)
        {
            if (counters[i] != 0)
            {
                if (builder.Length != 0)
                {
                    builder.Append(';');
                }

                builder.Append(s_names[i]).Append('=').Append(counters[i]);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Writes a build's counters to the EventSource, if a listener enabled directory cache events.
    /// </summary>
    internal static void Report(IReadOnlyList<long> counters)
    {
        if (MSBuildEventSource.Log.IsEnabled(EventLevel.Informational, MSBuildEventSource.Keywords.DirectoryCache))
        {
            MSBuildEventSource.Log.DirectoryCacheStatistics(Format(counters));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int[] GetCounts() => ReferenceEquals(t_owner, this) ? t_counts! : Attach();

    private int[] Attach()
    {
        Block? block;
        lock (_blocks)
        {
            int thread = Environment.CurrentManagedThreadId;
            if (_blocks.TryGetValue(thread, out block))
            {
                // This thread's block, or that of a finished thread whose ID this thread got.
                block.Owner.SetTarget(Thread.CurrentThread);
            }
            else
            {
                block = new Block();
                _blocks.Add(thread, block);
            }
        }

        t_owner = this;
        t_counts = block.Counts;
        return block.Counts;
    }

    private static string[] CreateNames()
    {
        var names = new string[CounterCount];
        for (int i = 0; i < CounterCount; i++)
        {
            names[i] = ((DirectoryCacheCounter)i).ToString();
        }

        return names;
    }

    private sealed class Block
    {
        // int rather than long, so that one thread's unsynchronized increment and another thread's read are atomic even on a
        // 32-bit process.
        internal readonly int[] Counts = new int[CounterCount];
        internal readonly int[] Reported = new int[CounterCount];

        // Weak, so the thread's ID can be given to a new thread once it finishes.
        internal readonly WeakReference<Thread> Owner = new(Thread.CurrentThread);

        internal bool HasFinished => !Owner.TryGetTarget(out Thread? owner) || owner?.IsAlive != true;
    }
}