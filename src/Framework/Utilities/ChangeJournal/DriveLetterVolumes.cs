// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Collections.Concurrent;
using System.Runtime.Versioning;

namespace Microsoft.Build.Shared;

/// <summary>
/// The volume behind each drive letter, looked up at most once per project evaluation.
/// </summary>
/// <remarks>
/// <see cref="DirectoryJournal"/> stamps a folder it checked before without opening it again. If a drive letter has since
/// been given to another volume (in Disk Management, or by detaching one virtual disk and attaching another), the same
/// path names a different folder. So each evaluation confirms each drive letter's volume once. Evaluations can list folders
/// on several threads, so lookups may run in parallel.
/// </remarks>
/// <param name="lookUpVolume">Finds a drive letter's volume; tests replace it. Defaults to asking Windows.</param>
[SupportedOSPlatform("windows6.1")]
internal sealed class DriveLetterVolumes(Func<char, Guid>? lookUpVolume = null)
{
    private readonly ConcurrentDictionary<char, Guid> _volumes = new();
    private readonly Func<char, Guid> _lookUpVolume = lookUpVolume ?? LookUpWithWindows;

    /// <summary>
    /// Whether <paramref name="driveLetter"/> (in upper case) refers to <paramref name="volume"/>.
    /// </summary>
    internal bool RefersTo(char driveLetter, Guid volume)
    {
        // Two threads may both look up the same drive letter; they get the same answer.
        Guid current = _volumes.GetOrAdd(driveLetter, _lookUpVolume);

        // An empty GUID means the lookup failed, which never confirms anything.
        return current != Guid.Empty && current == volume;
    }

    private static Guid LookUpWithWindows(char driveLetter)
        => NativeFolder.TryGetDriveVolume(driveLetter, out Guid volume) ? volume : Guid.Empty;
}
#endif
