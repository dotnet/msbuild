// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.Build.Shared;

/// <summary>
/// The result of reading a folder's stamp.
/// </summary>
internal enum DirectoryStampStatus
{
    /// <summary>The folder's stamp can't be read, so nothing about the folder can be cached.</summary>
    Unavailable,

    /// <summary>The stamp was read.</summary>
    Available,

    /// <summary>The folder doesn't exist.</summary>
    Missing,
}

/// <summary>
/// Whether something cached from a folder still matches the folder.
/// </summary>
internal enum DirectorySnapshotStatus
{
    /// <summary>It couldn't be checked right now; keep it, but don't use it this time.</summary>
    Unavailable,

    /// <summary>It still matches.</summary>
    Valid,

    /// <summary>The folder changed or is gone; drop it.</summary>
    Mismatch,
}

/// <summary>
/// Reads a folder's stamp. Tests use it to replace the native reads.
/// </summary>
internal delegate DirectoryStampStatus DirectoryStampReader(string path, out DirectoryChangeStamp stamp);

/// <summary>
/// A value that changes whenever a folder's list of entries may have changed. Two stamps of the same folder are equal only if
/// nothing was added to, removed from or renamed in the folder between the two reads.
/// </summary>
/// <remarks>
/// Windows stamps come from the change journal; see <c>DirectoryJournal</c>. Linux and macOS stamps are the folder's
/// metadata, which the system updates on every entry change; see <see cref="DirectoryChangeTime"/>.
/// </remarks>
/// <param name="VolumeOrDevice">Windows: the journal tracking epoch, unique per volume. Linux and macOS: the device.</param>
/// <param name="IdentityLow">Windows: the folder's file ID (its low half on ReFS). Linux and macOS: the inode number.</param>
/// <param name="IdentityHigh">Windows: the high half of a ReFS file ID. Linux: the mount ID. macOS: the volume ID.</param>
/// <param name="Value">Windows: the folder's version. Linux and macOS: the seconds of its change time (ctime).</param>
/// <param name="Nanoseconds">The nanoseconds of the change time (Linux and macOS).</param>
/// <param name="ModifiedSeconds">The seconds of the modification time, mtime (Linux and macOS).</param>
/// <param name="ModifiedNanoseconds">The nanoseconds of the modification time (Linux and macOS).</param>
/// <param name="Size">The folder's size (Linux and macOS).</param>
/// <param name="Mode">The folder's file type and permissions (Linux and macOS).</param>
/// <param name="Generation">The inode's generation, which changes when an inode number is reused (macOS).</param>
internal readonly record struct DirectoryChangeStamp(
    ulong VolumeOrDevice,
    ulong IdentityLow,
    ulong IdentityHigh,
    long Value,
    uint Nanoseconds = 0,
    long ModifiedSeconds = 0,
    uint ModifiedNanoseconds = 0,
    long Size = 0,
    uint Mode = 0,
    uint Generation = 0)
{
    private const long NanosecondsPerSecond = 1_000_000_000;
    private const long NanosecondsPerTick = 100;

    /// <summary>
    /// <see cref="DateTime.Ticks"/> at 1970-01-01, where Unix time starts.
    /// </summary>
    private const long UnixEpochTicks = 621355968000000000;

    /// <summary>
    /// How old a Linux or macOS stamp must be; see <see cref="IsOldEnoughToCache"/>. One second, plus a margin for the
    /// granularity of the clock the system takes the times from.
    /// </summary>
    private const long MinimumAgeTicks = TimeSpan.TicksPerSecond + 50 * TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// Whether a Linux or macOS stamp is old enough that any later change to the folder gets a different stamp.
    /// </summary>
    /// <remarks>
    /// Systems often take a folder's times from a coarse clock, even when they store nanoseconds, and some filesystems keep
    /// whole seconds. Two changes close together can then get the same times, so something is cached only once both times
    /// are at least <see cref="MinimumAgeTicks"/> old.
    /// </remarks>
    internal bool IsOldEnoughToCache(DateTime utcNow)
    {
        if (Nanoseconds >= NanosecondsPerSecond || ModifiedNanoseconds >= NanosecondsPerSecond)
        {
            return false;
        }

        // The latest time, in Unix seconds and nanoseconds, that is old enough. Round down, so that times before 1970 work too.
        long cutoffSeconds = Math.DivRem(utcNow.Ticks - UnixEpochTicks - MinimumAgeTicks, TimeSpan.TicksPerSecond, out long remainderTicks);
        if (remainderTicks < 0)
        {
            cutoffSeconds--;
            remainderTicks += TimeSpan.TicksPerSecond;
        }

        long cutoffNanoseconds = remainderTicks * NanosecondsPerTick;
        return IsAtOrBefore(Value, Nanoseconds) && IsAtOrBefore(ModifiedSeconds, ModifiedNanoseconds);

        bool IsAtOrBefore(long seconds, uint nanoseconds)
            => seconds < cutoffSeconds || (seconds == cutoffSeconds && nanoseconds <= cutoffNanoseconds);
    }
}
