// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Microsoft.Build.Framework;

namespace Microsoft.Build.Shared;

/// <summary>
/// Which hits of a shared directory cache are checked against the disk.
/// </summary>
internal enum DirectoryCacheRecheckMode
{
    /// <summary>No hit is checked.</summary>
    Off,

    /// <summary>A small sample of hits is checked; see <see cref="DirectoryCacheRecheck"/>.</summary>
    Sampled,

    /// <summary>Every hit is checked (<c>MSBUILDDIRECTORYCACHEVERIFY=1</c>).</summary>
    Always,
}

/// <summary>
/// Decides which hits of a shared directory cache are checked against the disk, and why a hit that was stale was stale.
/// </summary>
/// <remarks>
/// <para>
/// A check repeats the work the hit saved: it lists the folder, expands the glob without the cache, or probes the path. When the
/// answers differ, the caller uses the one from the disk, drops the stale entry, and counts the hit by its kind and cause, so
/// telemetry can show whether the cache is ever wrong on real machines. No path is counted; an EventSource event names it.
/// </para>
/// <para>
/// A build manager and each worker node check a sample by default: one hit in <see cref="SampleInterval"/> on each thread, and at
/// most <see cref="MaximumSampledPerBuild"/> per build, so a build pays for a few listings or probes at most.
/// <c>MSBUILDDIRECTORYCACHEVERIFY=1</c> checks every hit, to find the exact stale folder on one machine; <c>0</c> checks none.
/// </para>
/// </remarks>
internal sealed class DirectoryCacheRecheck
{
    /// <summary>
    /// One hit in this many on a thread is sampled.
    /// </summary>
    internal const int SampleInterval = 1000;

    /// <summary>
    /// At most this many sampled hits are checked per build of a cache's owner.
    /// </summary>
    internal const int MaximumSampledPerBuild = 5;

    /// <summary>
    /// The number of entries of each side that <see cref="Describe"/> names.
    /// </summary>
    private const int MaximumDescribedEntries = 10;

    /// <summary>
    /// <see cref="DateTime.Ticks"/> at 1970-01-01, where Unix time starts.
    /// </summary>
    private const long UnixEpochTicks = 621355968000000000;

    private const long NanosecondsPerTick = 100;

    // Hits left before the next sample on this thread; zero before the thread's first hit. A per-thread count keeps hits from
    // writing to shared memory.
    [ThreadStatic]
    private static int t_hitsUntilSample;

    private int _sampledThisBuild;

    internal DirectoryCacheRecheck(DirectoryCacheRecheckMode mode) => Mode = mode;

    internal DirectoryCacheRecheckMode Mode { get; }

    /// <summary>
    /// The mode <c>MSBUILDDIRECTORYCACHEVERIFY</c> selects for a build manager's or worker node's cache.
    /// </summary>
    internal static DirectoryCacheRecheckMode ModeFromEnvironment() => Traits.Instance.DirectoryCacheVerify switch
    {
        "1" => DirectoryCacheRecheckMode.Always,
        "0" => DirectoryCacheRecheckMode.Off,
        _ => DirectoryCacheRecheckMode.Sampled,
    };

    /// <summary>
    /// Starts a build of the cache's owner, which may check <see cref="MaximumSampledPerBuild"/> sampled hits again.
    /// </summary>
    internal void BeginBuild() => Volatile.Write(ref _sampledThisBuild, 0);

    /// <summary>
    /// Whether the hit that was just found should be checked against the disk.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ShouldRecheck() => Mode switch
    {
        DirectoryCacheRecheckMode.Off => false,
        DirectoryCacheRecheckMode.Always => true,
        _ => IsSampled(),
    };

    private bool IsSampled()
    {
        int left = t_hitsUntilSample;
        left = (left == 0 ? SampleInterval : left) - 1;
        if (left > 0)
        {
            t_hitsUntilSample = left;
            return false;
        }

        t_hitsUntilSample = SampleInterval;
        return Interlocked.Increment(ref _sampledThisBuild) <= MaximumSampledPerBuild;
    }

    /// <summary>
    /// Why a hit whose answer differs from the disk was stale, from the stamp its answer was stored with and the folder's stamp
    /// read now.
    /// </summary>
    /// <param name="status">Whether the folder's stamp could be read now.</param>
    /// <param name="current">The folder's stamp now.</param>
    /// <param name="stored">The stamp the answer was stored with.</param>
    /// <param name="utcNow">The time now.</param>
    internal static DirectoryCacheCounter Classify(DirectoryStampStatus status, DirectoryChangeStamp current, DirectoryChangeStamp stored, DateTime utcNow)
    {
        // The folder changed after the hit was checked: a race with another process, not a blind spot of the stamps.
        if (status != DirectoryStampStatus.Available || current != stored)
        {
            return DirectoryCacheCounter.StaleChangedAfterCheck;
        }

        // Only Linux and macOS stamps have a mode, the folder's file type and permissions; Windows stamps come from the journal.
        if (stored.Mode != 0)
        {
            if (IsLater(stored.Value, stored.Nanoseconds, utcNow) || IsLater(stored.ModifiedSeconds, stored.ModifiedNanoseconds, utcNow))
            {
                return DirectoryCacheCounter.StaleClockSteppedBack;
            }

            if (stored.Nanoseconds == 0 && stored.ModifiedNanoseconds == 0)
            {
                return DirectoryCacheCounter.StaleCoarseTimestamps;
            }
        }

        return DirectoryCacheCounter.StaleStampUnchanged;
    }

    /// <summary>
    /// Whether two answers list the same paths, in any order.
    /// </summary>
    internal static bool SameEntries(IReadOnlyList<string> cached, IReadOnlyList<string> fresh)
    {
        if (cached.Count != fresh.Count)
        {
            return false;
        }

        var remaining = new HashSet<string>(cached, StringComparer.Ordinal);
        foreach (string entry in fresh)
        {
            if (!remaining.Remove(entry))
            {
                return false;
            }
        }

        return remaining.Count == 0;
    }

    /// <summary>
    /// Describes how a stale answer differs from the disk, naming a few paths of each side.
    /// </summary>
    internal static string Describe(IReadOnlyList<string> cached, IReadOnlyList<string> fresh)
    {
        var onDisk = new HashSet<string>(fresh, StringComparer.Ordinal);
        var inCache = new HashSet<string>(cached, StringComparer.Ordinal);
        var builder = new StringBuilder();
        Append(builder, "only cached", cached, onDisk);
        builder.Append("; ");
        Append(builder, "only on disk", fresh, inCache);
        return builder.ToString();

        static void Append(StringBuilder builder, string label, IReadOnlyList<string> entries, HashSet<string> other)
        {
            var only = new List<string>();
            int count = 0;
            foreach (string entry in entries)
            {
                if (!other.Contains(entry) && count++ < MaximumDescribedEntries)
                {
                    only.Add(entry);
                }
            }

            builder.Append(label).Append(" (").Append(count).Append("): ").Append(string.Join(", ", only));
        }
    }

    private static bool IsLater(long seconds, uint nanoseconds, DateTime utcNow)
    {
        long nowSeconds = Math.DivRem(utcNow.Ticks - UnixEpochTicks, TimeSpan.TicksPerSecond, out long remainderTicks);
        return seconds > nowSeconds || (seconds == nowSeconds && nanoseconds > remainderTicks * NanosecondsPerTick);
    }
}
