# Shared directory cache

MSBuild reuses directory answers across evaluations and builds in the same process. Each answer is checked against the directories it depends on before reuse; when that can't be proven, evaluation enumerates or probes the filesystem as usual.

The cache is part of change wave 18.15. Set `MSBUILDDISABLEFEATURESFROMVERSION=18.15` to turn it off.

## What is shared

| Answer | Depends on |
|---|---|
| Directory listing (files, directories, or both) | The directory's stamp |
| Glob result | Every listing, existence check and missing path the glob read |
| Missing path (`Exists()` conditions, `[MSBuild]::FileExists`, `[MSBuild]::DirectoryExists`, `[System.IO.File]::Exists`, `[System.IO.Directory]::Exists`, upward searches) | The stamp of the nearest existing ancestor |

File contents, file timestamps and whole evaluations are not shared. The build manager and each worker node own one cache. An evaluation reads each directory's stamp for its listings once, and once more after listing the directory to store the listing. A missing path is checked against its folder's current stamp the first time the evaluation asks about it. Within an evaluation, each existence function remembers its answers, and an `Exists()` condition also reuses a file or directory found by the others. A reused glob result leaves the evaluation the view of its folders that expanding it would: for the rest of the evaluation, the folders it listed exist and the missing folders it checked don't. Evaluations outside a build, evaluations that bring their own `EvaluationContext`, and builds with `-reportFileAccesses` don't use the shared cache.

Retention: when a build starts, the owner drops entries that the last 3 builds didn't use. Listings and glob results are also limited to about 100 MB in total, counting their keys, the characters of their paths (listing entries, glob result files and glob dependencies) and a fixed overhead per entry, and missing paths to 65,536. The build manager, the MSBuild server and each reused worker node keep their own cache for as long as they live, so each can use that much. When the cache is full, new answers are used without being stored. `BuildParameters.ResetCaches` doesn't clear it. `BuildManager.ResetCaches()` and disposing the build manager clear the build manager's cache; a worker node that won't be reused clears its own cache when it exits.

## Keys

A stored answer is reused only for the same question, asked the same way:

- A listing is keyed by the directory, spelled exactly as asked, and the kind of entries. Every listing is read the same way: unfiltered, from the real filesystem. Evaluations whose `IFileSystem` isn't the real filesystem don't use the cache.
- A glob result is keyed like the evaluation's own glob cache, by the project directory, the file spec and the excludes, and by every setting that changes how a glob is matched: the matcher implementation (change wave 18.11), the case folding (`MSBUILDUSELEGACYCULTURESENSITIVEFILEGLOBS`, change wave 18.11) and, for culture-sensitive case folding, the current culture. `MsBuildSkipEagerWildCardEvaluationRegexes` decides whether a glob runs at all, and `MSBUILDFAILONDRIVEENUMERATINGWILDCARD` how a drive-enumerating glob is reported; neither changes a stored result, because such globs aren't stored.
- A missing path is keyed by its full path. It answers every kind of existence check, because it records that nothing exists at the path.
- An upward search is remembered only by the evaluation's own file system, by its full starting directory and file name.

No other state of the process changes these answers. A stamp identifies the folder as well as its state, so a path that names another folder after a change of the current directory, a drive mapping, a mount or a link above it fails validation.

## Windows: USN journal

- Supported on fixed NTFS and ReFS volumes with an active change journal, read with `FSCTL_READ_UNPRIVILEGED_USN_JOURNAL`. MSBuild never creates, enables or reconfigures a journal. Other volumes, UNC paths, `subst` drives that map to a folder, and paths through junctions, symbolic links or other reparse points, such as ProjFS or cloud placeholder folders, aren't cached. Such a path is remembered until the cache is cleared, so later reads don't open it again; a path that stops going through a link stays uncached until then.
- A stamp is the journal epoch, the folder's file ID and a version. Tracking follows [BuildXL's tracked-path and parent-membership strategy](https://github.com/microsoft/BuildXL/blob/bb47829d070db954ea03c1bac9f524c5c175fe41/Public/Src/Utilities/Storage/ChangeTracking/FileChangeTrackingSet.cs): creating, deleting or renaming an entry changes its parent's version; deleting, renaming, replacing or changing the security of a tracked folder invalidates it and everything below it.
- Reading starts at the journal's current position. A gap in the journal, a replaced journal or an unsupported record drops everything tracked on the volume, and the next read starts again at the journal's current position, so no earlier stamp matches. An error that won't go away, such as an inactive journal or lost access to it, turns sharing off for the drive until the cache is cleared. Each read catches up at most 16 MiB of records; anything left over defers reuse.
- A folder verified by a native read is reused by later evaluations without being reopened, as long as the journal reports no change to it or its ancestors. Each evaluation still confirms once per drive that the drive letter maps to the same volume. Verified folders are keyed by exact spelling, because names that differ only by case can be different folders. A path may spell a name in another case than the disk only where the folder that holds the name ignores case: in a case-sensitive folder, such as one WSL creates, the name could be a link next to the real folder, so such a path isn't cached.
- A native read checks the folder's path again after it is tracked and the journal has caught up, so a folder renamed and replaced during the read isn't recorded under the new folder's path.
- At most 16 journals stay open, each with a handle, a read buffer and its tracked folders. Folders on further volumes, such as many mounted disk images, get no stamp until a volume's journal is closed or the cache is cleared.

## Linux and macOS: directory metadata

- Supported on local ext2/3/4, XFS, Btrfs and tmpfs (`statx`, on Linux 5.8 or later, which reports the mount ID), and local APFS and HFS+ (`lstat`). A stamp holds the device, inode, mount or filesystem ID, size, mode, `ctime` and `mtime`.
- A listing or missing path is stored only when the directory's `ctime` and `mtime` are at least 1.05 s old, so later changes in the same timestamp tick are still detected.
- On filesystems with 1-second timestamps (ext2/3/4 with 128-byte inodes, HFS+), a clock stepped back into the second a cached folder last changed could reproduce its old stamp after another change. This risk is accepted: MSBuild already accepts clock-jump risk elsewhere, for example in timestamp-based incremental builds.
- Paths are normalized before they're stamped, so a `..` after a symbolic link names the same folder that enumeration lists.
- Listings that contain a symbolic link aren't stored, because the link is listed as a file or a directory according to its target, which the folder's stamp doesn't cover.

## Telemetry and diagnostics

Each cache owner (the build manager and each worker node) counts cache hits, misses with their reasons, and why directories couldn't be cached. At the end of each build the nodes send their counts to the build manager, which reports the totals as strings on the `build` telemetry event of every build; the .NET SDK sends them on for `dotnet build`. Where node telemetry is collected (`MSBuild.exe` and Visual Studio on .NET Framework), the totals are also in the `DirectoryCache` build insights property; see [VS telemetry data](../VS-Telemetry-Data.md#5-shared-directory-cache-telemetry). The opt-in `DirectoryCache` EventSource keyword writes each decision at `Verbose` level and each build's counters at `Informational` level; see [MSBuild EventSource tracing](event-source.md).

## Checking hits against the disk

Stamps can miss a change (a blind spot, such as a clock set back on a filesystem with whole-second timestamps), and a counter can't tell a wrong hit from a right one. So a build manager and each worker node check a sample of hits against the disk: they list the folder, expand the glob without the cache, or probe the path, and compare.

- **Sample:** one hit in 1,000 on each thread, at most 5 per build of each owner, so a build pays for a few listings or probes at most.
- **Verify mode:** `MSBUILDDIRECTORYCACHEVERIFY=1` checks every hit, to find the exact stale folder on one machine. `MSBUILDDIRECTORYCACHEVERIFY=0` checks none. The variable is read when the build manager or node creates its cache.
- **On a mismatch:** the build uses the answer from the disk, the stale entry is dropped, and the hit is counted by kind (`StaleListingHits`, `StaleGlobHits`, `StaleMissingPathHits`) and cause:
  - `StaleChangedAfterCheck`: the folder's stamp changed since the hit was checked, so something changed the folder meanwhile, such as another process. That is a race, not a cache defect.
  - `StaleStampUnchanged`: the stamp didn't change although the entries did, a blind spot.
  - `StaleCoarseTimestamps`: the same on Linux or macOS with whole-second timestamps.
  - `StaleClockSteppedBack`: the same with the stamp's time later than the clock.
- **Stale globs:** a stale glob result also drops the listings and missing paths it was computed from, both from the cache and from the evaluation that reused it, so later globs read those folders again.
- **Same matching:** the check lists whole folders and matches names the way a glob over cached listings does, so it doesn't report a difference that only the matching makes, such as case on Linux. A check that can't list a folder or expand the glob is counted as `RecheckInconclusive` and keeps the hit.
- **Diagnostics:** telemetry carries only the counts. The `DirectoryCacheStaleHit` EventSource event names the folder, glob or path, and how the answers differ.

## Testing on real filesystems

Native tests run against a real volume. `MSBUILD_DIRECTORY_CACHE_TEST_<FS>_ROOT` names an existing folder on the filesystem `<FS>`: `NTFS`, `REFS`, `EXT2`, `EXT3`, `EXT4`, `XFS`, `BTRFS`, `TMPFS`, `APFS` or `HFS`. Without it, the NTFS, ext4 and APFS tests use the temporary folder when it is on that filesystem, as it is on the Windows, Linux and macOS CI agents, so CI runs them by default. Tests for the other filesystems are skipped without it.

`DirectoryCacheInvalidation_Tests` builds a project through one build manager while its folder tree changes, and checks after each change that every build matches an evaluation without the cache. Each scenario also checks that its second build reused the stored result of each of its globs, so the changes that follow meet a cached answer, or, for paths that must not be cached, that nothing was stored. The scenarios run in the temporary folder, or in `MSBUILD_DIRECTORY_CACHE_TEST_SCENARIO_ROOT` to cover another filesystem. Scenarios that need root (mounts, clock changes), WSL, or that churn the change journal for a minute or more run only when `MSBUILD_DIRECTORY_CACHE_TEST_SCENARIOS` selects them: scenario IDs or prefixes separated by commas, or `all`.
