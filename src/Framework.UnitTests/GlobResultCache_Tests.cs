// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class GlobResultCache_Tests(ITestOutputHelper output)
{
    private const string Key = "glob";
    private const string DirectoryPath = "scope";
    private readonly ITestOutputHelper _output = output;

    // A stamp may be stored once its times are 1.05 s (10,500,000 ticks) old.
    [Theory]
    [InlineData(0, 10_499_999, false)]
    [InlineData(0, 10_500_000, true)]
    [InlineData(123_000_000, 10_499_999, false)]
    [InlineData(123_000_000, 10_500_000, true)]
    [InlineData(123_456_700, 10_499_999, false)]
    [InlineData(123_456_700, 10_500_000, true)]
    [InlineData(123_456_700, -1, false)]
    [InlineData(999_000_000, 10_499_999, false)]
    [InlineData(999_000_000, 10_500_000, true)]
    public void UnixTimestampAdmissionUsesAConservativeAgeWindow(int nanoseconds, int elapsedTicks, bool expected)
    {
        DateTime second = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const long unixEpochTicks = 621355968000000000; // DateTime ticks at 1970-01-01
        var stamp = new DirectoryChangeStamp(0, 0, 0,
            (second.Ticks - unixEpochTicks) / TimeSpan.TicksPerSecond, (uint)nanoseconds);

        stamp.IsOldEnoughToCache(second.AddTicks(nanoseconds / 100 + elapsedTicks)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IoFailureDropsACachedGlobWhoseListingIsNoLongerStored(bool aggregateException)
    {
        // The glob's listing isn't in the listing cache, so a failed check can't be retried later: the glob is dropped.
        // IoFailureRetainsASharedGlobWhoseSnapshotStillExists covers a listing that is still stored.
        GlobResultCache globs = CreateCachedGlob();
        Exception failure = new DirectoryNotFoundException("The cached dependency disappeared.");
        if (aggregateException)
        {
            failure = new AggregateException(failure);
        }

        int listingCalls = 0;
        GlobResultCache.SnapshotValidator unavailableEntries = (_, _, _) =>
        {
            listingCalls++;
            throw failure;
        };

        globs.TryGet(Key, unavailableEntries, _ => true, out string[] files).ShouldBeFalse();
        files.ShouldBeEmpty();
        listingCalls.ShouldBe(1);

        globs.TryGet(Key, unavailableEntries, _ => true, out files).ShouldBeFalse();
        listingCalls.ShouldBe(1, "The invalid glob must be evicted instead of probing it again.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NonIoValidationFailurePropagates(bool aggregateException)
    {
        GlobResultCache globs = CreateCachedGlob();
        Exception failure = new InvalidOperationException("Unexpected validation failure.");
        if (aggregateException)
        {
            failure = new AggregateException(new DirectoryNotFoundException(), failure);
        }

        Exception? actual = Record.Exception(() =>
        {
            globs.TryGet(Key, (_, _, _) => throw failure, _ => true, out _);
        });

        actual.ShouldBeSameAs(failure);
    }

    [Fact]
    public void UnsupportedExistenceDependenciesCannotSeedSharedGlobs()
    {
        GlobResultCache globs = new GlobResultCache(new DirectoryListingCache());
        var collector = new GlobResultCache.Collector();
        globs.RecordExistence(collector, "missing", false, fileSystem: null);
        collector.Rejection.ShouldNotBeNull();
        globs.Store(Key, [], FileMatcher.SearchAction.ReturnEmptyList, null, collector);
        globs.TryGet(Key, (_, _, _) => DirectorySnapshotStatus.Valid, _ => false, out _).ShouldBeFalse();
    }

    [WindowsOnlyFact]
    public void PathsTheJournalCannotParseAreNotShared()
    {
        GlobResultCache globs = new GlobResultCache(new DirectoryListingCache());
        var collector = new GlobResultCache.Collector();
        globs.RecordExistence(collector, "C:\\a\0b", false, FileSystems.Default);
        collector.Rejection.ShouldBe(DirectoryCacheCounter.GlobNotStoredUnsupportedPath);
    }

    [Fact]
    public void EntriesUnusedForSeveralBuildsAreDroppedWhenABuildStarts()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        DirectoryChangeStamp stamp = new(1, 2, 3, 1);
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp current)
        {
            current = stamp;
            return DirectoryStampStatus.Available;
        }

        var cache = new DirectoryListingCache(Read);
        const FileMatcher.FileSystemEntity files = FileMatcher.FileSystemEntity.Files;
        string usedMissing = Path.Combine(root, "used.txt");
        string idleMissing = Path.Combine(root, "idle.txt");
        cache.BeginBuild();
        cache.Store("used", files, ["a.cs"], stamp);
        IReadOnlyList<string> idle = cache.Store("idle", files, ["b.cs"], stamp);
        cache.TryAddGlobResult("used", new GlobResultCache.Entry(["a.cs"], [])).ShouldBeTrue();
        cache.TryAddGlobResult("idle", new GlobResultCache.Entry(["b.cs"], [])).ShouldBeTrue();
        cache.TryRecordMissingPath(usedMissing, FileSystems.Default).ShouldBeTrue();
        cache.TryRecordMissingPath(idleMissing, FileSystems.Default).ShouldBeTrue();
        long stored = cache.CachedBytes;

        for (int build = 0; build < DirectoryListingCache.MaximumIdleBuilds; build++)
        {
            cache.BeginBuild();
            cache.TryGet("used", files, out _).ShouldBeTrue();
            cache.MarkUsed(cache.GlobResults["used"]);
            cache.ValidateMissingPath(usedMissing).ShouldBe(DirectorySnapshotStatus.Valid);
        }

        cache.TryGetVersion("idle", files, idle, out _).ShouldBeTrue("Entries are kept until they miss the last builds.");
        cache.BeginBuild();

        cache.TryGetVersion("idle", files, idle, out _).ShouldBeFalse();
        cache.GlobResults.ContainsKey("idle").ShouldBeFalse();
        cache.ValidateMissingPath(idleMissing).ShouldBe(DirectorySnapshotStatus.Mismatch);
        cache.TryGet("used", files, out _).ShouldBeTrue();
        cache.GlobResults.ContainsKey("used").ShouldBeTrue();
        cache.ValidateMissingPath(usedMissing).ShouldBe(DirectorySnapshotStatus.Valid);
        // The used and the idle entries are the same size.
        cache.CachedBytes.ShouldBe(stored / 2, "Only the used listing and glob result are counted.");
    }

    [Fact]
    public void MissingPathsAreCheckedAgainstTheFolderAsItIsNow()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string missing = Path.Combine(root, "later.props");
        long version = 1;
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp stamp)
        {
            stamp = new(1, 2, 3, version);
            return DirectoryStampStatus.Available;
        }

        var cache = new DirectoryListingCache(Read);
        cache.CreateEvaluationCache().TryRecordMissingPath(missing, FileSystems.Default).ShouldBeTrue();

        // An evaluation reads the folder's stamp, for example to list it, and then another node creates the file.
        DirectoryListingCache evaluation = cache.CreateEvaluationCache();
        evaluation.TryReadStamp(root, out _).ShouldBeTrue();
        File.WriteAllText(missing, "");
        version++;
        evaluation.ValidateMissingPath(missing).ShouldBe(DirectorySnapshotStatus.Mismatch,
            "The folder changed after the evaluation first read its stamp, so the path may exist now.");
    }

    [Fact]
    public void ListingsAndGlobResultsStayWithinTheMemoryBudget()
    {
        DirectoryChangeStamp stamp = new(1, 2, 3, 1);
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp current)
        {
            current = stamp;
            return DirectoryStampStatus.Available;
        }

        const FileMatcher.FileSystemEntity files = FileMatcher.FileSystemEntity.Files;
        string[] entries = ["a.cs", "b.cs"];
        var measure = new DirectoryListingCache(Read);
        measure.TryStore("first", files, entries, stamp, out _).ShouldBeTrue();
        long budget = measure.CachedBytes * 3 / 2;

        // Room for one such listing, not two.
        var cache = new DirectoryListingCache(Read, budget);
        cache.TryStore("first", files, entries, stamp, out _).ShouldBeTrue();
        cache.TryStore("second", files, entries, stamp, out IReadOnlyList<string> notStored).ShouldBeFalse();
        notStored.ShouldBeSameAs(entries, "A listing that doesn't fit is used without being cached.");
        cache.TryGet("second", files, out _).ShouldBeFalse();
        cache.TryAddGlobResult(Key, new GlobResultCache.Entry(entries, [])).ShouldBeFalse();
        cache.CachedBytes.ShouldBeLessThanOrEqualTo(budget);

        stamp = new(1, 2, 3, 2);
        cache.TryGet("first", files, out _).ShouldBeFalse();
        cache.CachedBytes.ShouldBe(0, "An invalidated listing releases its share of the budget.");
        cache.TryStore("second", files, [new string('a', 100), new string('b', 100)], stamp, out _)
            .ShouldBeFalse("The budget counts the paths' characters, not just the number of paths.");
        cache.TryStore("second", files, entries, stamp, out _).ShouldBeTrue();
    }

#if NET
    // statx reports the mount ID since Linux 5.8.
    public static bool LinuxTmpfsAvailable =>
        Microsoft.Build.Framework.NativeMethods.IsLinux && Environment.OSVersion.Version >= new Version(5, 8) && Directory.Exists("/dev/shm");

    [Fact(Skip = "Requires Linux 5.8 or newer with /dev/shm available.", SkipType = typeof(GlobResultCache_Tests), SkipUnless = nameof(LinuxTmpfsAvailable))]
    public void LinuxTmpfsProducesAnIdentityAndChangeTimeStamp()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder(Path.Combine("/dev/shm", "msbuild-glob-" + Guid.NewGuid().ToString("N"))).Path;
        DirectoryChangeTime.Read(root, out DirectoryChangeStamp stamp, out _).ShouldBe(DirectoryStampStatus.Available);
        stamp.IdentityLow.ShouldNotBe(0ul);
    }

    [LinuxOnlyFact]
    public void UnsupportedLinuxFilesystemDoesNotProduceAReusableStamp()
    {
        DirectoryChangeTime.Read("/proc", out _, out _).ShouldNotBe(DirectoryStampStatus.Available);
        var cache = new DirectoryListingCache();
        cache.TryReadStamp("/proc", out _).ShouldBeFalse();
        cache.CanAttemptSharing("/proc").ShouldBeFalse();
        cache.Clear();
        cache.CanAttemptSharing("/proc").ShouldBeTrue();
    }

    [UnixOnlyFact]
    public void UnixListingsWithSymbolicLinksAreNotStored()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string plain = env.CreateFolder().Path;
        string linked = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(plain, "a.cs"), "");
        File.WriteAllText(Path.Combine(linked, "a.cs"), "");
        File.CreateSymbolicLink(Path.Combine(linked, "link.cs"), Path.Combine(plain, "a.cs"));
        DirectoryStampStatus Read(string directory, out DirectoryChangeStamp stamp)
        {
            stamp = new(1, 2, 3, 1);
            return DirectoryStampStatus.Available;
        }

        var cache = new DirectoryListingCache(Read);
        DirectoryListingCache evaluation = cache.CreateEvaluationCache();
        var matcher = new FileMatcher(new CachingFileSystemWrapper(FileSystems.Default, evaluation),
            new ConcurrentDictionary<string, IReadOnlyList<string>>(), directoryListingCache: evaluation);
        matcher.GetFiles(plain, "*.cs").FileList.Length.ShouldBe(1);
        matcher.GetFiles(linked, "*.cs").FileList.Length.ShouldBe(2);

        cache.TryGet(plain, FileMatcher.FileSystemEntity.Files, out _).ShouldBeTrue();
        cache.TryGet(linked, FileMatcher.FileSystemEntity.Files, out _).ShouldBeFalse(
            "Replacing a link's target changes how the link is listed without changing the folder's stamp.");
        cache.Statistics.Peek(DirectoryCacheCounter.ListingNotStoredSymbolicLink).ShouldBeGreaterThan(0);
    }

    [UnixOnlyFact]
    public void UnixEvaluationsLookForSymbolicLinksOncePerDirectoryAndStamp()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string directory = env.CreateFolder().Path;
        DirectoryChangeStamp stamp = new(1, 2, 3, 1);
        DirectoryListingCache evaluation = new DirectoryListingCache().CreateEvaluationCache();
        evaluation.ContainsSymbolicLink(directory, stamp).ShouldBeFalse();

        File.CreateSymbolicLink(Path.Combine(directory, "link.cs"), directory);
        evaluation.ContainsSymbolicLink(directory, stamp).ShouldBeFalse("The answer at an unchanged stamp is reused.");
        evaluation.ContainsSymbolicLink(directory, new DirectoryChangeStamp(1, 2, 3, 2)).ShouldBeTrue("A new stamp is looked at again.");
    }
#endif

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void MissingProjectDirectoryPreservesUncachedGlobBehavior(string? projectDirectory)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        env.SetCurrentDirectory(root);
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        var source = new StampSource();
        var matcher = new FileMatcher(FileSystems.Default, new ConcurrentDictionary<string, IReadOnlyList<string>>(),
            directoryListingCache: new DirectoryListingCache(source.Read));
        var expected = new FileMatcher(FileSystems.Default).GetFiles(projectDirectory, "*.cs");
        var actual = matcher.GetFiles(projectDirectory, "*.cs");
        actual.FileList.ShouldBe(expected.FileList);
        actual.Action.ShouldBe(expected.Action);
    }

    [WindowsOnlyTheory]
    [InlineData(@"\\bad|server\share\*.cs")]
    [InlineData(@"\\bad<server\share\*.cs")]
    [InlineData("bad\0*.cs")]
    public void InvalidGlobPreservesTheReturnedFileSpecAndAction(string filespec)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        var matcher = new FileMatcher(FileSystems.Default, new ConcurrentDictionary<string, IReadOnlyList<string>>(),
            directoryListingCache: cache);
        var expected = new FileMatcher(FileSystems.Default).GetFiles(root, filespec);
        var actual = matcher.GetFiles(root, filespec);
        actual.FileList.ShouldBe(expected.FileList);
        actual.Action.ShouldBe(expected.Action);
        cache.GlobResults.ShouldBeEmpty("A stored result would come back without its action.");
    }

    [Fact]
    public void IoFailureRetainsASharedGlobWhoseSnapshotStillExists()
    {
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        source.Read(DirectoryPath, out var stamp);
        IReadOnlyList<string> entries = cache.Store(DirectoryPath, FileMatcher.FileSystemEntity.Files, ["Old.cs"], stamp);
        GlobResultCache globs = new GlobResultCache(cache);
        var collector = new GlobResultCache.Collector();
        globs.RecordListing(collector, DirectoryPath, FileMatcher.FileSystemEntity.Files, entries);
        globs.Store(Key, ["Old.cs"], FileMatcher.SearchAction.RunSearch, null, collector);
        globs.TryGet(Key, (_, _, _) => throw new IOException("Temporary validation failure."), _ => true, out _).ShouldBeFalse();
        globs.TryGet(Key, (_, _, _) => DirectorySnapshotStatus.Valid, _ => true, out string[] files).ShouldBeTrue();
        files.ShouldBe(["Old.cs"]);
    }

    [Fact]
    public void IoFailureOnAnExistenceCheckRetainsTheSharedGlob()
    {
        GlobResultCache globs = new GlobResultCache(new DirectoryListingCache(new StampSource().Read));
        var collector = new GlobResultCache.Collector();
        globs.RecordExistence(collector, DirectoryPath, exists: true, FileSystems.Default);
        globs.Store(Key, [], FileMatcher.SearchAction.ReturnEmptyList, null, collector);
        globs.TryGet(Key, (_, _, _) => DirectorySnapshotStatus.Valid, _ => throw new IOException("Temporary failure."), out _).ShouldBeFalse();
        globs.TryGet(Key, (_, _, _) => DirectorySnapshotStatus.Valid, _ => true, out _).ShouldBeTrue();
    }

    [Fact]
    public void AGlobOverAListedDirectoryDependsOnlyOnTheListing()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "a.cs"), "");
        var cache = new DirectoryListingCache(new StampSource().Read);

        new CountingDirectoryEnumerator().CreateMatcher(cache).GetFiles(root, Path.Combine("sub", "*.cs")).FileList.ShouldHaveSingleItem();
        cache.GlobResults.Values.Single().Dependencies.ShouldAllBe(dependency => dependency.IsListing,
            "The stored listing of the directory already proves that it exists.");
    }

    [Fact]
    public void GlobsThroughAShortNamePartAreNotShared()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        Directory.CreateDirectory(Path.Combine(root, "a~1"));
        File.WriteAllText(Path.Combine(root, "a~1", "a.cs"), "");
        var cache = new DirectoryListingCache(new StampSource().Read);

        new CountingDirectoryEnumerator().CreateMatcher(cache).GetFiles(root, Path.Combine("a~1", "*.cs")).FileList.ShouldHaveSingleItem();
        cache.GlobResults.ShouldBeEmpty("Resolving the '~' part reads listings the glob doesn't record.");
    }

    [Fact]
    public void CachedGlobsDoNotKeepReplacedListingsAlive()
    {
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        WeakReference replaced = StoreGlobOverListing(cache, source);
        source.Change(DirectoryPath);
        source.Read(DirectoryPath, out DirectoryChangeStamp newer);
        cache.Store(DirectoryPath, FileMatcher.FileSystemEntity.Files, ["New.cs"], newer);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        cache.GlobResults.ContainsKey(Key).ShouldBeTrue("The old glob stays until it is looked up again or ages out.");
        replaced.IsAlive.ShouldBeFalse("The size budget no longer counts a replaced listing, so nothing may keep it alive.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference StoreGlobOverListing(DirectoryListingCache cache, StampSource source)
    {
        source.Read(DirectoryPath, out DirectoryChangeStamp stamp);
        IReadOnlyList<string> entries = cache.Store(DirectoryPath, FileMatcher.FileSystemEntity.Files, ["Old.cs"], stamp);
        var globs = new GlobResultCache(cache);
        var collector = new GlobResultCache.Collector();
        globs.RecordListing(collector, DirectoryPath, FileMatcher.FileSystemEntity.Files, entries);
        globs.Store(Key, ["Old.cs"], FileMatcher.SearchAction.RunSearch, null, collector);
        return new WeakReference(entries);
    }

    [Fact]
    public void RealGlobsRetainSnapshotsDuringTemporaryDeferralAndInvalidateChangedOrMissingDirectories()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        var enumerator = new CountingDirectoryEnumerator();
        string[] Query() => enumerator.CreateMatcher(cache).GetFiles(root, "*.cs").FileList.Select(Path.GetFileName).OrderBy(name => name).ToArray()!;

        Query().ShouldBe(["Old.cs"]);
        cache.TryGet(root, FileMatcher.FileSystemEntity.Files, out var snapshot).ShouldBeTrue();
        GlobResultCache.Entry stored = cache.GlobResults.Values.Single();
        int firstEnumerations = enumerator.Count;
        int reads = source.Reads;
        Query().ShouldBe(["Old.cs"]);
        enumerator.Count.ShouldBe(firstEnumerations);
        source.Reads.ShouldBe(reads + 1, "A shared glob validates its directory only once per evaluation.");
        cache.GlobResults.Values.Single().ShouldBeSameAs(stored);

        // While stamps are unavailable, a changed directory is listed again; once they are back, the old glob is reused.
        source.Status = DirectoryStampStatus.Unavailable;
        File.WriteAllText(Path.Combine(root, "New.cs"), "");
        Query().ShouldBe(["New.cs", "Old.cs"]);
        enumerator.Count.ShouldBeGreaterThan(firstEnumerations);
        cache.TryGetVersion(root, FileMatcher.FileSystemEntity.Files, snapshot!, out _).ShouldBeTrue();
        File.Delete(Path.Combine(root, "New.cs"));
        source.Status = DirectoryStampStatus.Available;
        int deferredEnumerations = enumerator.Count;
        Query().ShouldBe(["Old.cs"]);
        enumerator.Count.ShouldBe(deferredEnumerations);
        cache.GlobResults.Values.Single().ShouldBeSameAs(stored, "Temporary deferral must retain the old shared glob.");

        File.WriteAllText(Path.Combine(root, "New.cs"), "");
        source.Change(root);
        Query().ShouldBe(["New.cs", "Old.cs"]);
        cache.TryGetVersion(root, FileMatcher.FileSystemEntity.Files, snapshot!, out _).ShouldBeFalse();

        Directory.Delete(root, recursive: true);
        source.Status = DirectoryStampStatus.Missing;
        Query().ShouldBeEmpty();
        Query().ShouldBeEmpty();
    }

    [Fact]
    public void OneEvaluationValidatesEachDirectoryOnceAcrossListingKindsAndGlobs()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "Source.cs"), "");
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        FileMatcher Matcher() => new(FileSystems.Default,
            new ConcurrentDictionary<string, IReadOnlyList<string>>(), directoryListingCache: cache);
        FileMatcher warmup = Matcher();
        warmup.GetFiles(root, "**/*.cs").FileList.Length.ShouldBe(1);
        warmup.GetFiles(root, "**/*.json").FileList.ShouldBeEmpty();

        int reads = source.Reads;
        FileMatcher evaluation = Matcher();
        evaluation.GetFiles(root, "**/*.cs").FileList.Length.ShouldBe(1);
        evaluation.GetFiles(root, "**/*.json").FileList.ShouldBeEmpty();
        source.Reads.ShouldBe(reads + 2, "Files and directories use one shared stamp per directory in this evaluation.");

        Matcher().GetFiles(root, "**/*.cs").FileList.Length.ShouldBe(1);
        source.Reads.ShouldBe(reads + 4, "A new evaluation must validate the directories again.");
    }

    [Fact]
    public void MatcherWithoutAnEvaluationLocalCacheStillRevalidatesSharedListings()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        var matcher = new FileMatcher(FileSystems.Default, directoryListingCache: cache);
        matcher.GetFiles(root, "*.cs").FileList.Length.ShouldBe(1);

        File.WriteAllText(Path.Combine(root, "New.cs"), "");
        source.Change(root);
        matcher.GetFiles(root, "*.cs").FileList.Length.ShouldBe(2);
    }

    [Fact]
    public void GlobSettingsFromTheEnvironmentKeepSeparateSharedResults()
    {
        TestEnvironment env = TestEnvironment.Create(_output);
        try
        {
            string root = env.CreateFolder().Path;
            File.WriteAllText(Path.Combine(root, "Old.cs"), "");
            var cache = new DirectoryListingCache(new StampSource().Read);
            void Query() => new FileMatcher(FileSystems.Default, new ConcurrentDictionary<string, IReadOnlyList<string>>(),
                directoryListingCache: cache).GetFiles(root, "*.cs").FileList.Length.ShouldBe(1);

            env.SetEnvironmentVariable("MSBUILDUSELEGACYCULTURESENSITIVEFILEGLOBS", null);
            Microsoft.Build.Framework.Traits.UpdateFromEnvironment();
            Query();
            cache.GlobResults.Count.ShouldBe(1);

            // A reused node can see another setting in a later build and must not reuse results matched the other way.
            env.SetEnvironmentVariable("MSBUILDUSELEGACYCULTURESENSITIVEFILEGLOBS", "1");
            Microsoft.Build.Framework.Traits.UpdateFromEnvironment();
            Query();
            cache.GlobResults.Count.ShouldBe(2);
        }
        finally
        {
            env.Dispose();
            Microsoft.Build.Framework.Traits.UpdateFromEnvironment();
        }
    }

    [Fact]
    public void MissingPathProofsAreSharedButRevalidatedAfterAncestorChanges()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string parent = Path.Combine(root, "missing");
        string path = Path.Combine(parent, "marker");
        var source = new StampSource { MissingWhenAbsent = true };
        var cache = new DirectoryListingCache(source.Read);
        var first = new CachingFileSystemWrapper(FileSystems.Default, cache.CreateEvaluationCache());
        first.FileExists(path).ShouldBeFalse();
        int firstReads = source.Reads;

        var second = new CachingFileSystemWrapper(FileSystems.Default, cache.CreateEvaluationCache());
        second.FileOrDirectoryExists(path).ShouldBeFalse();
        second.DirectoryExists(path).ShouldBeFalse();
        source.Reads.ShouldBe(firstReads + 2, "Each kind of check validates the proof once, against the nearest existing ancestor's current stamp.");

        source.Status = DirectoryStampStatus.Unavailable;
        cache.CreateEvaluationCache().ValidateMissingPath(path).ShouldBe(DirectorySnapshotStatus.Unavailable);
        source.Status = DirectoryStampStatus.Available;
        cache.CreateEvaluationCache().ValidateMissingPath(path).ShouldBe(DirectorySnapshotStatus.Valid);

        // One folder changes per step. Probing in between proves the path missing by the new nearest ancestor.
        Directory.CreateDirectory(parent);
        source.Change(root);
        new CachingFileSystemWrapper(FileSystems.Default, cache.CreateEvaluationCache()).FileExists(path).ShouldBeFalse();
        File.WriteAllText(path, "");
        source.Change(parent);
        var third = new CachingFileSystemWrapper(FileSystems.Default, cache.CreateEvaluationCache());
        third.FileExists(path).ShouldBeTrue();
        third.FileOrDirectoryExists(path).ShouldBeTrue();
    }

    [Fact]
    public void StaleEvaluationStampCannotStoreAListingThatChangedWhileRead()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Source.cs"), "");
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        DirectoryListingCache oldEvaluation = cache.CreateEvaluationCache();
        int enumerations = 0;
        IReadOnlyList<string> Enumerate(FileMatcher.FileSystemEntity kind, string path, out bool succeeded)
        {
            succeeded = true;
            if (++enumerations == 1)
            {
                oldEvaluation.TryReadStamp(path, out _).ShouldBeTrue();
                source.Change(path);
            }
            return Directory.GetFiles(path);
        }
        FileMatcher Matcher(DirectoryListingCache directoryCache) => new(FileSystems.Default,
            (kind, path, _, _, _) => Enumerate(kind, path, out _),
            new ConcurrentDictionary<string, IReadOnlyList<string>>(),
            directoryListingCache: directoryCache, getFileSystemEntriesWithStatus: Enumerate);

        Matcher(cache).GetFiles(root, "*.cs").FileList.Length.ShouldBe(1);
        Matcher(oldEvaluation).GetFiles(root, "*.cs").FileList.Length.ShouldBe(1);
        enumerations.ShouldBe(2, "A listing that raced a change must not be published under the pre-race stamp.");
        Matcher(cache).GetFiles(root, "*.cs").FileList.Length.ShouldBe(1);
        enumerations.ShouldBe(3);
        Matcher(cache).GetFiles(root, "*.cs").FileList.Length.ShouldBe(1);
        enumerations.ShouldBe(3);
    }

    [Fact]
    public void MissingPathProofsIgnoreTheStampsAnEvaluationReadEarlier()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string path = Path.Combine(root, "missing");
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        DirectoryListingCache evaluation = cache.CreateEvaluationCache();
        evaluation.TryReadStamp(root, out _).ShouldBeTrue();

        File.WriteAllText(path, "");
        source.Change(root);
        File.Delete(path);
        source.Change(root);
        evaluation.TryRecordMissingPath(path, FileSystems.Default).ShouldBeTrue();
        evaluation.ValidateMissingPath(path).ShouldBe(DirectorySnapshotStatus.Valid);
        cache.CreateEvaluationCache().ValidateMissingPath(path).ShouldBe(DirectorySnapshotStatus.Valid,
            "The proof was recorded against the folder's current stamp, not the one the evaluation read before the folder changed.");
    }

    [Fact]
    public void WrongFileKindsDoNotCreateMissingPathProofs()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string directory = Directory.CreateDirectory(Path.Combine(root, "directory")).FullName;
        string file = Path.Combine(root, "file");
        File.WriteAllText(file, "");
        var source = new StampSource();
        var cache = new DirectoryListingCache(source.Read);
        DirectoryListingCache evaluation = cache.CreateEvaluationCache();
        var fileSystem = new CachingFileSystemWrapper(FileSystems.Default, evaluation);
        fileSystem.FileExists(directory).ShouldBeFalse();
        evaluation.ValidateMissingPath(directory).ShouldBe(DirectorySnapshotStatus.Mismatch);
        fileSystem.DirectoryExists(directory).ShouldBeTrue();
        fileSystem.DirectoryExists(file).ShouldBeFalse();
        evaluation.ValidateMissingPath(file).ShouldBe(DirectorySnapshotStatus.Mismatch);
        fileSystem.FileExists(file).ShouldBeTrue();
    }

    [Fact]
    public void GlobsUnderAMissingDirectoryResumeAfterDeferralAndInvalidateAfterCreation()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string imports = Path.Combine(root, "imports");
        var source = new StampSource { MissingWhenAbsent = true };
        var cache = new DirectoryListingCache(source.Read);
        string[] Query()
        {
            DirectoryListingCache evaluation = cache.CreateEvaluationCache();
            var fileSystem = new CachingFileSystemWrapper(FileSystems.Default, evaluation);
            var matcher = new FileMatcher(fileSystem, new ConcurrentDictionary<string, IReadOnlyList<string>>(),
                directoryListingCache: evaluation);
            return matcher.GetFiles(root, Path.Combine("imports", "*.props")).FileList;
        }

        Query().ShouldBeEmpty();
        GlobResultCache.Entry stored = cache.GlobResults.Values.Single();
        Query().ShouldBeEmpty();
        cache.GlobResults.Values.Single().ShouldBeSameAs(stored);

        source.Status = DirectoryStampStatus.Unavailable;
        Query().ShouldBeEmpty();
        source.Status = DirectoryStampStatus.Available;
        Query().ShouldBeEmpty();
        cache.GlobResults.Values.Single().ShouldBeSameAs(stored, "Temporary deferral must retain the shared glob.");

        // One folder changes per step. Querying in between makes the glob depend on the new folder's listing.
        Directory.CreateDirectory(imports);
        source.Change(root);
        Query().ShouldBeEmpty();
        File.WriteAllText(Path.Combine(imports, "New.props"), "<Project />");
        source.Change(imports);
        Query().Select(Path.GetFileName).ShouldBe(["New.props"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReusedGlobLeavesItsEvaluationTheFoldersItSaw(bool folderExists)
    {
        // Within one evaluation, a reused glob must leave the same view of its folders as expanding it would: a later glob
        // over a folder that changed meanwhile still sees the folder as the first glob did.
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string folder = Path.Combine(root, "folder");
        if (folderExists)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "a.cs"), "");
            File.WriteAllText(Path.Combine(folder, "b.txt"), "");
        }

        var source = new StampSource { MissingWhenAbsent = true };
        var cache = new DirectoryListingCache(source.Read);
        FileMatcher CreateEvaluation()
        {
            DirectoryListingCache evaluation = cache.CreateEvaluationCache();
            return new FileMatcher(new CachingFileSystemWrapper(FileSystems.Default, evaluation),
                new ConcurrentDictionary<string, IReadOnlyList<string>>(), directoryListingCache: evaluation);
        }

        string[] expected = folderExists ? ["a.cs"] : [];
        CreateEvaluation().GetFiles(root, Path.Combine("folder", "*.cs")).FileList.Select(Path.GetFileName).ShouldBe(expected);
        GlobResultCache.Entry stored = cache.GlobResults.Values.Single();
        int storedInBuild = stored.LastUsedBuild;
        cache.BeginBuild();
        FileMatcher matcher = CreateEvaluation();
        matcher.GetFiles(root, Path.Combine("folder", "*.cs")).FileList.Select(Path.GetFileName).ShouldBe(expected);
        stored.LastUsedBuild.ShouldBeGreaterThan(storedInBuild, "The second evaluation must reuse the stored glob.");

        if (folderExists)
        {
            Directory.Delete(folder, recursive: true);
        }
        else
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "b.txt"), "");
        }

        source.Change(root);
        source.Change(folder);
        string[] expectedLater = folderExists ? ["b.txt"] : [];
        matcher.GetFiles(root, Path.Combine("folder", "*.txt")).FileList.Select(Path.GetFileName).ShouldBe(expectedLater);
    }

    [Fact]
    public void SampledRechecksTakeOneHitInAThousandAndAtMostFivePerBuild()
    {
        var recheck = new DirectoryCacheRecheck(DirectoryCacheRecheckMode.Sampled);
        int Rechecks(int hits)
        {
            int rechecks = 0;
            for (int i = 0; i < hits; i++)
            {
                rechecks += recheck.ShouldRecheck() ? 1 : 0;
            }

            return rechecks;
        }

        Rechecks(10 * DirectoryCacheRecheck.SampleInterval).ShouldBe(DirectoryCacheRecheck.MaximumSampledPerBuild);
        recheck.BeginBuild();
        Rechecks(2 * DirectoryCacheRecheck.SampleInterval).ShouldBe(2);
    }

    [Fact]
    public void VerifyModeReplacesAGlobResultTheStampsMissed()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        string[] Query(DirectoryListingCache cache)
            => new CountingDirectoryEnumerator().CreateMatcher(cache).GetFiles(root, "*.cs").FileList.Select(Path.GetFileName).OrderBy(name => name).ToArray()!;

        // The fake stamps never change, so they miss the new file like a blind spot of the invalidation would.
        var plain = new DirectoryListingCache(new StampSource().Read);
        var verified = new DirectoryListingCache(new StampSource().Read, recheck: DirectoryCacheRecheckMode.Always);
        Query(plain).ShouldBe(["Old.cs"]);
        Query(verified).ShouldBe(["Old.cs"]);
        Query(verified).ShouldBe(["Old.cs"]);
        verified.Statistics.Peek(DirectoryCacheCounter.RecheckedHits).ShouldBe(1);
        File.WriteAllText(Path.Combine(root, "New.cs"), "");

        Query(plain).ShouldBe(["Old.cs"], "Without a check, the hit returns the stale result.");
        Query(verified).ShouldBe(["New.cs", "Old.cs"]);
        verified.Statistics.Peek(DirectoryCacheCounter.RecheckedHits).ShouldBe(2);
        verified.Statistics.Peek(DirectoryCacheCounter.StaleGlobHits).ShouldBe(1);
        verified.Statistics.Peek(DirectoryCacheCounter.StaleStampUnchanged).ShouldBe(1);
        verified.GlobResults.ShouldBeEmpty("The stale result is dropped.");
    }

    [Fact]
    public void VerifyModeDropsTheListingsAStaleGlobWasComputedFrom()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        var cache = new DirectoryListingCache(new StampSource().Read, recheck: DirectoryCacheRecheckMode.Always);
        var enumerator = new CountingDirectoryEnumerator();
        enumerator.CreateMatcher(cache).GetFiles(root, "*.cs").FileList.ShouldHaveSingleItem();
        File.WriteAllText(Path.Combine(root, "New.cs"), "");
        File.WriteAllText(Path.Combine(root, "New.txt"), "");

        // In one evaluation, the check corrects the first glob. The second must not use the listing the first was computed
        // from, which the evaluation kept when it reused the first glob.
        FileMatcher evaluation = enumerator.CreateMatcher(cache);
        evaluation.GetFiles(root, "*.cs").FileList.Select(Path.GetFileName).OrderBy(name => name).ShouldBe(["New.cs", "Old.cs"]);
        evaluation.GetFiles(root, "*.txt").FileList.Select(Path.GetFileName).ShouldBe(["New.txt"]);
    }

    [Fact]
    public void VerifyModeMatchesNamesLikeTheCachedGlob()
    {
        // A glob over cached listings matches names without regard to case. On Linux, a pattern passed to the file system
        // matches case-sensitively, so a check that passed it would find A.CS missing from *.cs.
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "A.CS"), "");
        var cache = new DirectoryListingCache(new StampSource().Read, recheck: DirectoryCacheRecheckMode.Always);
        var enumerator = new CountingDirectoryEnumerator();
        enumerator.CreateMatcher(cache).GetFiles(root, "*.cs").FileList.Select(Path.GetFileName).ShouldBe(["A.CS"]);

        enumerator.CreateMatcher(cache).GetFiles(root, "*.cs").FileList.Select(Path.GetFileName).ShouldBe(["A.CS"]);
        cache.Statistics.Peek(DirectoryCacheCounter.RecheckedHits).ShouldBe(1);
        cache.Statistics.Peek(DirectoryCacheCounter.StaleGlobHits).ShouldBe(0);
    }

    [Fact]
    public void ACheckThatCannotListTheFolderKeepsTheCachedListing()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        var cache = new DirectoryListingCache(new StampSource().Read, recheck: DirectoryCacheRecheckMode.Always);
        bool folderGone = false;
        IReadOnlyList<string> Enumerate(FileMatcher.FileSystemEntity kind, string path, out bool succeeded)
        {
            succeeded = true;
            return folderGone ? throw new DirectoryNotFoundException(path) : Directory.GetFiles(path);
        }

        FileMatcher CreateMatcher() => new(FileSystems.Default, (kind, path, _, _, _) => Enumerate(kind, path, out _),
            new ConcurrentDictionary<string, IReadOnlyList<string>>(), directoryListingCache: cache, getFileSystemEntriesWithStatus: Enumerate);
        CreateMatcher().GetFiles(root, "*.cs").FileList.ShouldHaveSingleItem();
        folderGone = true;

        // Another glob reuses the stored listing; the check can't list the folder, so the hit stands rather than the glob failing.
        var result = CreateMatcher().GetFiles(root, "*.txt");
        result.GlobFailure.ShouldBeNull();
        result.FileList.ShouldBeEmpty();
        cache.Statistics.Peek(DirectoryCacheCounter.RecheckInconclusive).ShouldBe(1);
    }

    [Fact]
    public void VerifyModeReplacesAListingTheStampsMissed()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "Old.cs"), "");
        var cache = new DirectoryListingCache(new StampSource().Read, recheck: DirectoryCacheRecheckMode.Always);
        var enumerator = new CountingDirectoryEnumerator();
        enumerator.CreateMatcher(cache).GetFiles(root, "*.cs").FileList.ShouldHaveSingleItem();
        File.WriteAllText(Path.Combine(root, "New.txt"), "");

        // Another glob reuses the folder's stored listing, which the fake stamps keep valid; the check finds the new file.
        enumerator.CreateMatcher(cache).GetFiles(root, "*.txt").FileList.Select(Path.GetFileName).ShouldBe(["New.txt"]);
        cache.Statistics.Peek(DirectoryCacheCounter.StaleListingHits).ShouldBe(1);
        cache.Statistics.Peek(DirectoryCacheCounter.StaleStampUnchanged).ShouldBe(1);
        cache.TryGet(root, FileMatcher.FileSystemEntity.Files, out _).ShouldBeFalse("The stale listing is dropped.");
    }

    [Fact]
    public void VerifyModeReplacesAMissingPathTheStampsMissed()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string probe = Path.Combine(env.CreateFolder().Path, "later.props");
        var cache = new DirectoryListingCache(new StampSource().Read, recheck: DirectoryCacheRecheckMode.Always);
        new CachingFileSystemWrapper(FileSystems.Default, cache).FileExists(probe).ShouldBeFalse();
        new CachingFileSystemWrapper(FileSystems.Default, cache).FileExists(probe).ShouldBeFalse();
        cache.Statistics.Peek(DirectoryCacheCounter.RecheckedHits).ShouldBe(1);
        File.WriteAllText(probe, "");

        new CachingFileSystemWrapper(FileSystems.Default, cache).FileExists(probe).ShouldBeTrue();
        cache.Statistics.Peek(DirectoryCacheCounter.StaleMissingPathHits).ShouldBe(1);
        cache.Statistics.Peek(DirectoryCacheCounter.StaleStampUnchanged).ShouldBe(1);
        cache.ValidateMissingPath(probe).ShouldBe(DirectorySnapshotStatus.Mismatch, "The stale record is dropped.");
    }

    [Fact]
    public void StaleHitsAreAttributedToTheirCause()
    {
        DateTime now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        long seconds = (now.Ticks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks) / TimeSpan.TicksPerSecond;
        var journal = new DirectoryChangeStamp(1, 2, 3, 4);

        // Linux and macOS stamps have a mode; 0x41ED is a folder with permissions 755.
        var metadata = new DirectoryChangeStamp(1, 2, 3, seconds - 60, Nanoseconds: 5, ModifiedSeconds: seconds - 60, ModifiedNanoseconds: 5, Mode: 0x41ED);
        DirectoryCacheCounter Cause(DirectoryChangeStamp stored, DirectoryChangeStamp current, DirectoryStampStatus status = DirectoryStampStatus.Available)
            => DirectoryCacheRecheck.Classify(status, current, stored, now);

        Cause(journal, journal with { Value = 5 }).ShouldBe(DirectoryCacheCounter.StaleChangedAfterCheck);
        Cause(journal, default, DirectoryStampStatus.Unavailable).ShouldBe(DirectoryCacheCounter.StaleChangedAfterCheck);
        Cause(journal, journal).ShouldBe(DirectoryCacheCounter.StaleStampUnchanged);
        Cause(metadata, metadata).ShouldBe(DirectoryCacheCounter.StaleStampUnchanged);
        DirectoryChangeStamp coarse = metadata with { Nanoseconds = 0, ModifiedNanoseconds = 0 };
        Cause(coarse, coarse).ShouldBe(DirectoryCacheCounter.StaleCoarseTimestamps);
        DirectoryChangeStamp ahead = metadata with { Value = seconds + 60 };
        Cause(ahead, ahead).ShouldBe(DirectoryCacheCounter.StaleClockSteppedBack);
    }

    /// <summary>
    /// Gives each folder its own version, so changing one folder can't invalidate what was recorded against another.
    /// </summary>
    private sealed class StampSource
    {
        private readonly Dictionary<string, long> _versions = new(StringComparer.Ordinal);
        internal DirectoryStampStatus Status = DirectoryStampStatus.Available;

        /// <summary>Reports folders that don't exist as <see cref="DirectoryStampStatus.Missing"/>.</summary>
        internal bool MissingWhenAbsent;
        internal int Reads;

        internal void Change(string directory) => _versions[Key(directory)] = Version(directory) + 1;

        internal DirectoryStampStatus Read(string path, out DirectoryChangeStamp stamp)
        {
            Reads++;
            stamp = new(1, 2, 3, Version(path));
            return Status == DirectoryStampStatus.Available && MissingWhenAbsent && !Directory.Exists(path)
                ? DirectoryStampStatus.Missing : Status;
        }

        private long Version(string directory) => _versions.TryGetValue(Key(directory), out long version) ? version : 1;

        private static string Key(string directory) => directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static GlobResultCache CreateCachedGlob()
    {
        GlobResultCache globs = new GlobResultCache(new DirectoryListingCache());

        string[] entries = ["Old.cs"];
        var collector = new GlobResultCache.Collector();
        collector.Record(GlobResultCache.Dependency.Listing(DirectoryPath, FileMatcher.FileSystemEntity.Files, version: 1));
        globs.Store(Key, entries, FileMatcher.SearchAction.RunSearch, null, collector);

        globs.TryGet(Key, (_, _, _) => DirectorySnapshotStatus.Valid, _ => true, out string[] files).ShouldBeTrue();
        files.ShouldBeSameAs(entries);
        return globs;
    }
}

/// <summary>
/// Enumerates real directories for a <see cref="FileMatcher"/> backed by a <see cref="DirectoryListingCache"/> and counts the enumerations.
/// </summary>
internal sealed class CountingDirectoryEnumerator
{
    internal int Count;

    internal IReadOnlyList<string> Enumerate(FileMatcher.FileSystemEntity kind, string path, out bool succeeded)
    {
        Count++;
        succeeded = Directory.Exists(path);
        if (!succeeded) { return []; }
        return kind switch
        {
            FileMatcher.FileSystemEntity.Files => Directory.GetFiles(path),
            FileMatcher.FileSystemEntity.Directories => Directory.GetDirectories(path),
            _ => Directory.GetFileSystemEntries(path),
        };
    }

    internal FileMatcher CreateMatcher(DirectoryListingCache cache) => new(FileSystems.Default,
        (kind, path, _, _, _) => Enumerate(kind, path, out _),
        new ConcurrentDictionary<string, IReadOnlyList<string>>(),
        directoryListingCache: cache, getFileSystemEntriesWithStatus: Enumerate);
}
