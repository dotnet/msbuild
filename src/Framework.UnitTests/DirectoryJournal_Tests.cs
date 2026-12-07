// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Ioctl;
using Xunit;

namespace Microsoft.Build.UnitTests;

[SupportedOSPlatform("windows6.1")]
public sealed class DirectoryJournal_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;
    public static bool WindowsSymbolicLinksAvailable =>
        Microsoft.Build.Framework.NativeMethods.IsWindows && new RequiresSymbolicLinksFactAttribute().Skip is null;
    public static bool WindowsJournalAndSymbolicLinksAvailable =>
        WindowsJournalAvailable && WindowsSymbolicLinksAvailable;
    public static bool WindowsJournalAvailable
    {
        get
        {
            if (!Microsoft.Build.Framework.NativeMethods.IsWindows) { return false; }
            var journal = new DirectoryJournal();
            try { return journal.ReadStamp(Path.GetTempPath(), out _) == DirectoryStampStatus.Available; }
            finally { journal.Clear(); }
        }
    }

    [WindowsOnlyTheory]
    [InlineData("NTFS")]
    [InlineData("ReFS")]
    public void NativeVolumeAdmissionPreservesInactiveJournalFallback(string fileSystem)
    {
        string fixtureRoot = NativeFileSystemFixture.GetRoot(fileSystem);
        using TestEnvironment env = TestEnvironment.Create(_output);
        string path = env.CreateFolder(Path.Combine(fixtureRoot, "msbuild-journal-" + Guid.NewGuid().ToString("N"))).Path;
        var journal = new DirectoryJournal();
        try
        {
            DirectoryStampStatus status = journal.ReadStamp(path, out _);
            status.ShouldNotBe(DirectoryStampStatus.Missing);
            journal.CanStamp(path).ShouldBe(status == DirectoryStampStatus.Available,
                "An inactive or inaccessible journal disables sharing on the volume until the cache is cleared.");
            journal.Clear();
            journal.CanStamp(path).ShouldBeTrue();
            _output.WriteLine($"Native {fileSystem} admission: {status}.");
        }
        finally { journal.Clear(); }
    }

    [WindowsOnlyFact]
    public void FoldersOnVolumesPastTheLimitGetNoStamp()
    {
        if (!WindowsJournalAvailable)
        {
            Assert.Skip("The temporary folder's volume has no active journal.");
        }

        var journal = new DirectoryJournal { MaximumOpenVolumes = 0 };
        try
        {
            journal.ReadStamp(Path.GetTempPath(), out _).ShouldBe(DirectoryStampStatus.Unavailable);
            journal.OpenVolumes.ShouldBeEmpty();
            journal.CanStamp(Path.GetTempPath()).ShouldBeTrue("The drive isn't rejected, only left without stamps.");
        }
        finally { journal.Clear(); }
    }

    [WindowsOnlyTheory]
    [InlineData("NTFS")]
    [InlineData("ReFS")]
    public void NativeJournalInvalidatesCreateRenameAndDelete(string fileSystem)
    {
        string fixtureRoot = NativeFileSystemFixture.GetRoot(fileSystem);
        using TestEnvironment env = TestEnvironment.Create(_output);
        string path = env.CreateFolder(Path.Combine(fixtureRoot, "msbuild-journal-" + Guid.NewGuid().ToString("N"))).Path;
        var journal = new DirectoryJournal();
        try
        {
            if (journal.ReadStamp(path, out _) != DirectoryStampStatus.Available)
            {
                Assert.Skip($"Native {fileSystem} journal is not accessible and active.");
            }
            void CheckMutation(Action mutate)
            {
                journal.ReadStamp(path, out DirectoryChangeStamp before).ShouldBe(DirectoryStampStatus.Available);
                mutate();
                journal.ReadStamp(path, out DirectoryChangeStamp after).ShouldBe(DirectoryStampStatus.Available);
                after.ShouldNotBe(before);
            }
            string first = Path.Combine(path, "first.cs");
            string second = Path.Combine(path, "second.cs");
            CheckMutation(() => File.WriteAllText(first, ""));
            CheckMutation(() => File.Move(first, second));
            CheckMutation(() => File.Delete(second));
        }
        finally { journal.Clear(); }
    }

    [WindowsOnlyFact]
    public void RenameInvalidatesOldAndNewParentsIncludingTheFirstUsn()
    {
        var state = CreateState();
        FileId oldParent = new(10);
        FileId newParent = new(20);
        FileId file = new(30);
        state.Folders.Track(@"C:\old", oldParent);
        state.Folders.Track(@"C:\new", newParent);
        state.Folders.TryGetVersion(@"C:\old", out long oldVersion).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\new", out long newVersion).ShouldBeTrue();

        state.ApplyBuffer(Buffer(128,
            Entry(0, file, oldParent, PInvoke.USN_REASON_RENAME_OLD_NAME),
            Entry(64, file, newParent, PInvoke.USN_REASON_RENAME_NEW_NAME | PInvoke.USN_REASON_CLOSE))).ShouldBeTrue();

        state.Folders.TryGetVersion(@"C:\old", out long currentOld).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\new", out long currentNew).ShouldBeTrue();
        currentOld.ShouldNotBe(oldVersion);
        currentNew.ShouldNotBe(newVersion);
    }

    [WindowsOnlyTheory]
    [InlineData(PInvoke.USN_REASON_HARD_LINK_CHANGE)]
    [InlineData(PInvoke.USN_REASON_SECURITY_CHANGE)]
    [InlineData(PInvoke.USN_REASON_REPARSE_POINT_CHANGE)]
    [InlineData(PInvoke.USN_REASON_RENAME_OLD_NAME)]
    [InlineData(PInvoke.USN_REASON_FILE_DELETE)]
    [InlineData(PInvoke.USN_REASON_FILE_CREATE)]
    public void UnrelatedChangesKeepTrackedFoldersUnchanged(uint reason)
    {
        var state = CreateState();
        FileId directory = new(10);
        state.Folders.Track(@"C:\fixture", directory);
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        ulong epoch = state.Folders.Epoch;

        state.ApplyBuffer(Buffer(64, Entry(0, new(20), new(30), reason))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out long after).ShouldBeTrue();
        after.ShouldBe(before);
        state.Folders.Epoch.ShouldBe(epoch);

        state.ApplyBuffer(Buffer(128, Entry(64, new(20), new(30), reason | PInvoke.USN_REASON_CLOSE))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out after).ShouldBeTrue();
        after.ShouldBe(before);
    }

    [WindowsOnlyTheory]
    [InlineData(PInvoke.USN_REASON_FILE_CREATE)]
    [InlineData(PInvoke.USN_REASON_FILE_DELETE)]
    [InlineData(PInvoke.USN_REASON_HARD_LINK_CHANGE)]
    [InlineData(PInvoke.USN_REASON_RENAME_OLD_NAME)]
    [InlineData(PInvoke.USN_REASON_RENAME_NEW_NAME)]
    public void EntryChangesChangeOnlyTheListedParentsVersion(uint reason)
    {
        var state = CreateState();
        FileId parent = new(10);
        state.Folders.Track(@"C:\", new(1), listed: false);
        state.Folders.Track(@"C:\fixture", parent);
        state.Folders.Track(@"C:\fixture\child", new(11));
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture\child", out long childBefore).ShouldBeTrue();

        state.ApplyBuffer(Buffer(64, Entry(0, new(20), new(1), reason))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out long after).ShouldBeTrue();
        after.ShouldBe(before, "The root is tracked only as an ancestor, so a change in it changes no version.");
        state.ApplyBuffer(Buffer(128, Entry(64, new(20), parent, reason))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out after).ShouldBeTrue();
        after.ShouldNotBe(before);
        state.Folders.TryGetVersion(@"C:\fixture\child", out long childAfter).ShouldBeTrue();
        childAfter.ShouldBe(childBefore, "Parent membership changes do not replace the child directory.");
    }

    [WindowsOnlyTheory]
    [InlineData(PInvoke.USN_REASON_FILE_DELETE)]
    [InlineData(PInvoke.USN_REASON_REPARSE_POINT_CHANGE)]
    [InlineData(PInvoke.USN_REASON_SECURITY_CHANGE)]
    [InlineData(PInvoke.USN_REASON_RENAME_OLD_NAME)]
    public void DirectAncestorChangesInvalidateOnlyTheirTrackedSubtree(uint reason)
    {
        var state = CreateState();
        state.Folders.Track(@"C:\", new(1), listed: false);
        state.Folders.Track(@"C:\fixture", new(10), listed: false);
        state.Folders.Track(@"C:\fixture\child", new(11));
        state.Folders.Track(@"C:\unrelated", new(12));
        state.Folders.TryGetVersion(@"C:\unrelated", out long before).ShouldBeTrue();
        state.Folders.MarkTrackedToRoot(@"C:\fixture\child").ShouldBeTrue();
        state.Folders.IsTrackedToRoot(@"C:\fixture", new(10)).ShouldBeTrue();
        state.ApplyBuffer(Buffer(64, Entry(0, new(10), new(1), reason))).ShouldBeTrue();
        state.Folders.IsTrackedToRoot(@"C:\fixture", new(10)).ShouldBeFalse();
        state.Folders.TryGetVersion(@"C:\fixture\child", out _).ShouldBeFalse();
        state.Folders.TryGetVersion(@"C:\unrelated", out long after).ShouldBeTrue();
        after.ShouldBe(before);
    }

    [WindowsOnlyTheory]
    [InlineData(PInvoke.USN_REASON_DATA_OVERWRITE)]
    [InlineData(PInvoke.USN_REASON_DATA_EXTEND)]
    [InlineData(PInvoke.USN_REASON_DATA_TRUNCATION)]
    [InlineData(PInvoke.USN_REASON_STREAM_CHANGE)]
    [InlineData(PInvoke.USN_REASON_HARD_LINK_CHANGE)]
    public void ChangesThatDoNotReplaceAFolderKeepItTracked(uint reason)
    {
        // Contents and named streams don't appear in a listing, and folders can't have hard links.
        var state = CreateState();
        state.Folders.Track(@"C:\fixture", new(10));
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        state.ApplyBuffer(Buffer(64, Entry(0, new(10), new(1), reason))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out long after).ShouldBeTrue();
        after.ShouldBe(before);
    }

    [WindowsOnlyFact]
    public void ChangesUpToTheTrackedUsnDoNotInvalidateTheFolder()
    {
        var state = CreateState();
        state.Folders.Track(@"C:\fixture", new(10), usn: 64);
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        state.ApplyBuffer(Buffer(128,
            Entry(0, new(10), new(1), PInvoke.USN_REASON_REPARSE_POINT_CHANGE),
            Entry(64, new(10), new(1), PInvoke.USN_REASON_REPARSE_POINT_CHANGE))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out long after).ShouldBeTrue();
        after.ShouldBe(before);
        state.ApplyBuffer(Buffer(192, Entry(128, new(10), new(1), PInvoke.USN_REASON_REPARSE_POINT_CHANGE))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out _).ShouldBeFalse();
    }

    [WindowsOnlyFact]
    public void AFolderOpenedAtUsnZeroIsInvalidatedByAChangeAtUsnZero()
    {
        // A folder that has no journal record yet reports USN 0, and a brand-new journal's first record is at USN 0.
        var state = CreateState();
        state.Folders.Track(@"C:\fixture", new(10), usn: 0, listed: false);
        state.Folders.Track(@"C:\fixture\child", new(11), usn: 0);
        state.Folders.TryGetVersion(@"C:\fixture\child", out _).ShouldBeTrue();
        state.ApplyBuffer(Buffer(64, Entry(0, new(10), new(1), PInvoke.USN_REASON_REPARSE_POINT_CHANGE))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture\child", out _).ShouldBeFalse();
    }

    [WindowsOnlyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedTrackingDoesNotMarkAncestorsTrackedToRoot(bool queriesSucceed)
    {
        const string parent = @"C:\r\p";
        const string child = @"C:\r\p\q";
        var state = CreateState();
        var journal = new DirectoryJournal();
        var reader = new FakeReader { QuerySucceeds = _ => queriesSucceed };
        bool failAtRoot = true;
        List<string> visited = [];
        bool ReadAncestor(string path, out JournalRecord record)
        {
            visited.Add(path);
            record = path switch
            {
                @"C:\r\p" => new(64, new(30), new(20), 0, 0, (uint)FileAttributes.Directory),
                @"C:\r" => new(64, new(20), new(1), 0, 0, (uint)FileAttributes.Directory),
                @"C:\" => new(64, new(1), new(1), 0, 0, (uint)FileAttributes.Directory),
                _ => throw new InvalidOperationException(path),
            };
            return !failAtRoot || path != @"C:\";
        }
        bool WalkParent(string path) => DirectoryJournal.TrackAncestors(path, new(20), state.Folders, ReadAncestor);
        bool WalkChild(string path) => DirectoryJournal.TrackAncestors(path, new(30), state.Folders, ReadAncestor);

        journal.TryTrackWithAncestors(parent, Guid.Empty, new(30), state, reader, WalkParent, out _, out _, usn: 0)
            .ShouldBeFalse();
        state.Folders.IsTrackedToRoot(parent, new(30)).ShouldBeFalse();
        state.Folders.IsTrackedToRoot(@"C:\r", new(20)).ShouldBeFalse();

        visited.Clear();
        reader.QuerySucceeds = _ => true;
        failAtRoot = false;
        journal.TryTrackWithAncestors(child, Guid.Empty, new(40), state, reader, WalkChild, out _, out _, usn: 0)
            .ShouldBeTrue();
        visited.ShouldBe([parent, @"C:\r", @"C:\"]);
        state.Folders.IsTrackedToRoot(parent, new(30)).ShouldBeTrue();
        state.Folders.IsTrackedToRoot(child, new(40)).ShouldBeTrue();

        state.ApplyBuffer(Buffer(128, Entry(64, new(20), new(1), PInvoke.USN_REASON_RENAME_OLD_NAME))).ShouldBeTrue();
        state.Folders.IsTrackedToRoot(child, new(40)).ShouldBeFalse();
        state.Folders.TryGetVersion(child, out _).ShouldBeFalse();
    }

    [WindowsOnlyFact]
    public void RetrackingAReplacedPathInvalidatesTheFoldersBelowIt()
    {
        var state = CreateState();
        state.Folders.Track(@"C:\fixture", new(10), listed: false);
        state.Folders.Track(@"C:\fixture\child", new(11));
        state.Folders.TryGetVersion(@"C:\fixture\child", out long before).ShouldBeTrue();
        state.Folders.Track(@"C:\fixture", new(20), usn: 128, listed: false);
        state.Folders.TryGetVersion(@"C:\fixture\child", out _).ShouldBeFalse();
        state.Folders.Track(@"C:\fixture\child", new(21), usn: 128);
        state.Folders.TryGetVersion(@"C:\fixture\child", out long after).ShouldBeTrue();
        after.ShouldNotBe(before);
    }

    [WindowsOnlyFact]
    public void CheckedFolderIsReusedUntilItsVersionChanges()
    {
        var journal = new DirectoryJournal();
        var state = CreateState();
        var reader = new FakeReader { Head = _ => new() { UsnJournalID = 1, NextUsn = state.Cursor } };
        int walks = 0;
        bool Walk(string _) { walks++; return true; }
        bool Check() => journal.TryTrackWithAncestors(@"C:\fixture", Guid.Empty, new(10), state, reader, Walk, out _, out _);

        Check().ShouldBeTrue();
        Check().ShouldBeTrue();
        walks.ShouldBe(1);
        state.ApplyBuffer(Buffer(64, Entry(0, new(20), new(30), PInvoke.USN_REASON_SECURITY_CHANGE | PInvoke.USN_REASON_CLOSE))).ShouldBeTrue();
        Check().ShouldBeTrue();
        walks.ShouldBe(1);
        state.ApplyBuffer(Buffer(128, Entry(64, new(20), new(10), PInvoke.USN_REASON_FILE_CREATE | PInvoke.USN_REASON_CLOSE))).ShouldBeTrue();
        Check().ShouldBeTrue();
        walks.ShouldBe(2);
    }

    [WindowsOnlyFact]
    public void FolderInvalidatedDuringTheAncestorWalkIsNotRemembered()
    {
        var journal = new DirectoryJournal();
        var state = CreateState();
        long head = state.Cursor;
        var reader = new FakeReader
        {
            Head = _ => new() { UsnJournalID = 1, NextUsn = head },

            // While the folders above are walked, the folder is turned into a link; the journal reports it at the next USN.
            ReadBuffer = start => Buffer(start + 64, Entry(start, new(10), new(30), PInvoke.USN_REASON_REPARSE_POINT_CHANGE)),
        };
        int walks = 0;
        bool Walk(string _)
        {
            if (++walks == 1)
            {
                head += 64;
            }

            return true;
        }
        bool Check() => journal.TryTrackWithAncestors(@"C:\fixture", Guid.Empty, new(10), state, reader, Walk, out _, out _);

        Check().ShouldBeFalse("The catch-up after the walk must see that the folder was invalidated meanwhile.");
        Check().ShouldBeTrue();
        walks.ShouldBe(2, "A folder invalidated during the walk must not be remembered as checked.");
        Check().ShouldBeTrue();
        walks.ShouldBe(2);
    }

    [WindowsOnlyFact]
    public void FailedAncestorWalkIsNotRemembered()
    {
        var journal = new DirectoryJournal();
        var state = CreateState();
        var reader = new FakeReader();
        int walks = 0;
        bool Walk(string _) => ++walks > 1;
        bool Check() => journal.TryTrackWithAncestors(@"C:\fixture", Guid.Empty, new(10), state, reader, Walk, out _, out _);
        Check().ShouldBeFalse();
        Check().ShouldBeTrue();
        walks.ShouldBe(2);
    }

    [WindowsOnlyFact]
    public void CheckedFoldersAtANonzeroStartupCursorAreReusedUntilEntriesChange()
    {
        var journal = new DirectoryJournal();
        var state = new JournalState(new()
        {
            UsnJournalID = 1,
            FirstUsn = 64,
            NextUsn = 128,
        });
        var reader = new FakeReader
        {
            Head = _ => new() { UsnJournalID = 1, FirstUsn = 64, NextUsn = state.Cursor },
        };
        int walks = 0;
        bool Walk(string _) { walks++; return true; }
        bool Check() => journal.TryTrackWithAncestors(@"C:\fixture", Guid.Empty, new(10), state, reader, Walk, out _, out _);

        Check().ShouldBeTrue();
        Check().ShouldBeTrue();
        walks.ShouldBe(1);

        state.ApplyBuffer(Buffer(192, Entry(128, new(20), new(10), PInvoke.USN_REASON_FILE_CREATE))).ShouldBeTrue();
        Check().ShouldBeTrue();
        walks.ShouldBe(2);
        Check().ShouldBeTrue();
        walks.ShouldBe(2);
    }

    [WindowsOnlyFact]
    public void BasicInformationChangesDoNotInvalidateNameOnlyListings()
    {
        var state = CreateState();
        FileId directory = new(10);
        state.Folders.Track(@"C:\fixture", directory);
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        ulong epoch = state.Folders.Epoch;
        const uint basicInfoChange = 0x00008000;
        state.ApplyBuffer(Buffer(64, Entry(0, new(20), directory, basicInfoChange))).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out long version).ShouldBeTrue();
        version.ShouldBe(before);
        state.Folders.Epoch.ShouldBe(epoch);
    }

    [WindowsOnlyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZeroStartReplayRejectsConcurrentTrimmingIncludingAfterAnEmptyJournal(bool initiallyEmpty)
    {
        // Reading from USN 0 silently skips records Windows has already trimmed, so a replay from 0 is complete only while the
        // journal still starts at 0. Each query below reports the journal's head; FirstUsn 32 means records were trimmed.
        var state = CreateState();
        var reader = new FakeReader();
        if (initiallyEmpty)
        {
            reader.Head = _ => new() { UsnJournalID = 1 };
            TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Available);
        }
        int firstQuery = reader.Queries;
        reader.Head = query => new()
        {
            UsnJournalID = 1,
            NextUsn = 128,
            FirstUsn = query == firstQuery + 1 ? 0 : 32,
        };
        reader.ReadBuffer = _ => Buffer(128, Entry(64, new(20), new(10), PInvoke.USN_REASON_CLOSE));
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Unavailable);
        state.Disabled.ShouldBeTrue();
    }

    [WindowsOnlyFact]
    public void ZeroStartCompletenessRequirementSurvivesTransientPostQueryFailure()
    {
        // As above; the second query fails, and by the third the journal was trimmed (FirstUsn 32).
        var state = CreateState();
        var reader = new FakeReader
        {
            Head = query => new() { UsnJournalID = 1, NextUsn = 64, FirstUsn = query <= 2 ? 0 : 32 },
            QuerySucceeds = query => query != 2,
        };
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Unavailable);
        state.Cursor.ShouldBe(64);
        state.Disabled.ShouldBeFalse();
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Unavailable);
        state.Disabled.ShouldBeTrue();
    }

    [WindowsOnlyTheory]
    [InlineData(0)]
    [InlineData(128)]
    public void IdleCatchUpQueriesTheHeadOnlyOnce(long checkpoint)
    {
        USN_JOURNAL_DATA_V0 info = new() { UsnJournalID = 1, NextUsn = checkpoint };
        var state = new JournalState(info);
        var reader = new FakeReader
        {
            Head = _ => info,
            ReadBuffer = _ => throw new InvalidOperationException("An up-to-date checkpoint must not replay records."),
        };

        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _)
            .ShouldBe(DirectoryStampStatus.Available);
        reader.Queries.ShouldBe(1);
    }

    [WindowsOnlyFact]
    public void ACatchUpReadsUpToWhereTheJournalEndedWhenItStarted()
    {
        var state = CreateState();
        state.Folders.Track(@"C:\fixture", new(10));
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        var reader = new FakeReader
        {
            // A busy volume: the journal gains a record in the folder before every query.
            Head = query => new() { UsnJournalID = 1, NextUsn = query * 64 },
            ReadBuffer = start => Buffer(start + 64, Entry(start, new(20), new(10), PInvoke.USN_REASON_FILE_CREATE)),
        };
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out long first).ShouldBe(DirectoryStampStatus.Available,
            "Records written while catching up must not keep the catch-up from finishing.");
        state.Cursor.ShouldBe(64);
        reader.Queries.ShouldBe(2, "One query for where to stop, and one to confirm nothing was trimmed meanwhile.");
        first.ShouldBeGreaterThan(before);

        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out long second).ShouldBe(DirectoryStampStatus.Available);
        state.Cursor.ShouldBe(192);
        state.Disabled.ShouldBeFalse();
        second.ShouldBeGreaterThan(first, "The records written during the first catch-up are applied by the next one.");
    }

    [WindowsOnlyFact]
    public void ReplayBudgetsDeferWithoutPoisoningTheVolume()
    {
        // A budget of 72 bytes fits one buffer: the 8-byte USN to continue from and one 64-byte record.
        var state = CreateState();
        var reader = new FakeReader
        {
            Head = _ => new() { UsnJournalID = 1, NextUsn = 128 },
            ReadBuffer = start => Buffer(start + 64,
                Entry(start, new(20), new(10), PInvoke.USN_REASON_FILE_CREATE | PInvoke.USN_REASON_CLOSE)),
        };
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _, maximumReadBytes: 72).ShouldBe(DirectoryStampStatus.Unavailable);
        state.Cursor.ShouldBe(64);
        state.Disabled.ShouldBeFalse();
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _, maximumReadBytes: 72).ShouldBe(DirectoryStampStatus.Available);
        state.Cursor.ShouldBe(128);
    }

    [WindowsOnlyFact]
    public void AnEmptyNonProgressingReadDefersWithoutDisablingTracking()
    {
        var state = CreateState();
        var reader = new FakeReader
        {
            Head = _ => new() { UsnJournalID = 1, NextUsn = 64 },
            ReadBuffer = start => Buffer(start),
        };
        FileId directory = new(10);
        TrackAndCatchUp(state, reader, @"C:\fixture", directory, out _).ShouldBe(DirectoryStampStatus.Unavailable);
        state.Cursor.ShouldBe(0);
        state.Disabled.ShouldBeFalse();
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();

        reader.ReadBuffer = _ => Buffer(64, Entry(0, new(20), directory,
            PInvoke.USN_REASON_FILE_CREATE | PInvoke.USN_REASON_CLOSE));
        TrackAndCatchUp(state, reader, @"C:\fixture", directory, out long version).ShouldBe(DirectoryStampStatus.Available);
        version.ShouldBeGreaterThan(before, "The deferred record must still be applied.");
    }

    [WindowsOnlyTheory]
    [InlineData(64, 0)]
    [InlineData(0, 64)]
    [InlineData(64, 64)]
    public void RetainedStartupHistoryTracksOnlyChangesAfterTheCurrentCheckpoint(long firstUsn, long lowestUsn)
    {
        USN_JOURNAL_DATA_V0 info = new()
        {
            UsnJournalID = 1,
            FirstUsn = firstUsn,
            LowestValidUsn = lowestUsn,
            NextUsn = 128,
        };
        var state = new JournalState(info);
        state.Disabled.ShouldBeFalse();
        state.Cursor.ShouldBe(128);
        var reader = new FakeReader
        {
            Head = _ => info,
            ReadBuffer = _ => throw new InvalidOperationException("Historical records must not be replayed at startup."),
        };
        FileId directory = new(10);
        TrackAndCatchUp(state, reader, @"C:\fixture", directory, out long before).ShouldBe(DirectoryStampStatus.Available);

        info.NextUsn = 192;
        reader.ReadBuffer = _ => Buffer(192, Entry(128, new(20), directory,
            PInvoke.USN_REASON_FILE_CREATE | PInvoke.USN_REASON_CLOSE));
        TrackAndCatchUp(state, reader, @"C:\fixture", directory, out long after).ShouldBe(DirectoryStampStatus.Available);
        after.ShouldBeGreaterThan(before);
    }

    [WindowsOnlyFact]
    public void TrimmingBeforeTheCurrentCheckpointIsAllowedButLosingUnreadChangesIsNot()
    {
        var state = new JournalState(new()
        {
            UsnJournalID = 1,
            FirstUsn = 64,
            NextUsn = 128,
        });
        var reader = new FakeReader
        {
            Head = _ => new() { UsnJournalID = 1, FirstUsn = 96, LowestValidUsn = 64, NextUsn = 128 },
        };
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Available);
        reader.Head = _ => new() { UsnJournalID = 1, FirstUsn = 129, NextUsn = 192 };
        TrackAndCatchUp(state, reader, @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Unavailable);
        state.Disabled.ShouldBeTrue();
    }

    [WindowsOnlyTheory]
    [InlineData(-1, 0, 128)]
    [InlineData(0, -1, 128)]
    [InlineData(129, 0, 128)]
    [InlineData(0, 129, 128)]
    public void InvalidStartupCheckpointsCannotSeedSnapshots(long firstUsn, long lowestUsn, long nextUsn)
    {
        var state = new JournalState(new()
        {
            UsnJournalID = 1,
            FirstUsn = firstUsn,
            LowestValidUsn = lowestUsn,
            NextUsn = nextUsn,
        });
        state.Disabled.ShouldBeTrue();
        TrackAndCatchUp(state, new FakeReader(), @"C:\fixture", new(10), out _).ShouldBe(DirectoryStampStatus.Unavailable);
    }

    [WindowsOnlyFact]
    public void JournalReplacementTruncationAndRewindAreRejected()
    {
        var state = CreateState();
        state.ApplyBuffer(Buffer(64)).ShouldBeTrue();
        USN_JOURNAL_DATA_V0 info = new() { UsnJournalID = 1, NextUsn = 128 };
        state.IsContinuous(info).ShouldBeTrue();

        info.UsnJournalID = 2;
        state.IsContinuous(info).ShouldBeFalse();
        info.UsnJournalID = 1;
        info.FirstUsn = 65;
        state.IsContinuous(info).ShouldBeFalse();
        info.FirstUsn = 0;
        info.LowestValidUsn = 65;
        state.IsContinuous(info).ShouldBeFalse();
        info.LowestValidUsn = 0;
        info.NextUsn = 63;
        state.IsContinuous(info).ShouldBeFalse();

        state.Disable();
        info.NextUsn = 128;
        state.IsContinuous(info).ShouldBeFalse();
    }

    [WindowsOnlyTheory]
    [InlineData("YAAAAAMAAAD1CQAAAAABAAAAAAAAAAAABQAAAAAABQAAAAAAAAAAAFhcPeIDAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAARAAAADgBMAFcAaQBuAGQAbwB3AHMAAAAAAAAA")]
    [InlineData("UAAAAAIAAAD1CQAAAAABAAUAAAAAAAUAWFw94gMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABEAAAAOADwAVwBpAG4AZABvAHcAcwAAAAAAAAA=")]
    public void RecordParserReadsCapturedNtfsV2AndV3Records(string fixture)
    {
        // Captured with FSCTL_READ_FILE_USN_DATA, not the synthetic journal encoder below.
        JournalRecord.TryParse(Convert.FromBase64String(fixture), out JournalRecord record).ShouldBeTrue();
        record.Id.ShouldBe(new(0x10000000009f5));
        record.ParentId.ShouldBe(new(0x5000000000005));
        record.Usn.ShouldBe(16680574040);
        record.Reason.ShouldBe(0u);
        record.Attributes.ShouldBe((uint)(FileAttributes.Directory | FileAttributes.ReadOnly));
    }

    [WindowsOnlyFact]
    public void RecordParserPreservesCaptured128BitRefsIdentities()
    {
        byte[] fixture = Convert.FromBase64String("UAAAAAMAAAAAAAAAAAAAAAAGAAAAAAAAAAAAAAAAAAAABgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAgBMAC4AAAA=");
        JournalRecord.TryParse(fixture, out JournalRecord record).ShouldBeTrue();
        record.Id.ShouldBe(new(0, 0x600));
        record.ParentId.ShouldBe(record.Id);
        record.Attributes.ShouldBe((uint)FileAttributes.Directory);
    }

    [WindowsOnlyFact]
    public void RefsMembershipChangesDistinguishTheHighBitsOfParentIdentities()
    {
        var state = CreateState();
        FileId parent = new(10, 0x600);
        FileId otherParent = new(10, 0x601);
        state.Folders.Track(@"Q:\fixture", parent);
        state.Folders.Track(@"Q:\other", otherParent);
        state.Folders.TryGetVersion(@"Q:\fixture", out long before).ShouldBeTrue();
        state.Folders.TryGetVersion(@"Q:\other", out long otherBefore).ShouldBeTrue();

        state.ApplyBuffer(Buffer(128,
            Entry(0, new(20, 0x700), parent, PInvoke.USN_REASON_FILE_CREATE | PInvoke.USN_REASON_CLOSE, major: 3))).ShouldBeTrue();

        state.Folders.TryGetVersion(@"Q:\fixture", out long after).ShouldBeTrue();
        state.Folders.TryGetVersion(@"Q:\other", out long otherAfter).ShouldBeTrue();
        after.ShouldBeGreaterThan(before);
        otherAfter.ShouldBe(otherBefore);
    }

    [WindowsOnlyFact]
    public void UnprivilegedRecordsWithoutNamesInvalidateTheirParent()
    {
        // Captured from our file's CREATE|CLOSE record; identifying fields are normalized.
        byte[] fixture = Convert.FromBase64String("UAAAAAMAAAAKAAAAAAAAAAAAAAAAAAAAFAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAQCAAAAAAAAAAAAgAAAAAABMAAAAAAA=");
        JournalRecord.TryParse(fixture, out JournalRecord record).ShouldBeTrue();
        FileId parent = new(20);
        record.ParentId.ShouldBe(parent);
        var state = CreateState();
        state.Folders.Track(@"C:\fixture", parent);
        state.Folders.TryGetVersion(@"C:\fixture", out long before).ShouldBeTrue();
        state.ApplyBuffer(Buffer(128, fixture)).ShouldBeTrue();
        state.Folders.TryGetVersion(@"C:\fixture", out long after).ShouldBeTrue();
        after.ShouldBeGreaterThan(before);
    }

    [WindowsOnlyFact]
    public void MalformedAndNonProgressingJournalBuffersAreRejected()
    {
        byte[] entry = Entry(0, new(10), new(20), PInvoke.USN_REASON_FILE_CREATE);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(58), 1000);
        CreateState().ApplyBuffer(Buffer(64, entry)).ShouldBeFalse();

        entry = Entry(0, new(10), new(20), PInvoke.USN_REASON_FILE_CREATE);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), 4);
        CreateState().ApplyBuffer(Buffer(64, entry)).ShouldBeFalse();
        CreateState().ApplyBuffer(Buffer(0)).ShouldBeFalse();
        CreateState().ApplyBuffer(Buffer(64, Entry(64, new(10), new(20), PInvoke.USN_REASON_FILE_CREATE))).ShouldBeFalse();
        CreateState().ApplyBuffer(Buffer(128,
            Entry(64, new(10), new(20), PInvoke.USN_REASON_FILE_CREATE),
            Entry(32, new(30), new(20), PInvoke.USN_REASON_FILE_CREATE))).ShouldBeFalse();
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeUnrelatedRenamePreservesSharedGlobButMembershipAndAncestorChangesInvalidateIt()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(input, "child")).FullName;
        string unrelated = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
        File.WriteAllText(Path.Combine(child, "Old.cs"), "");
        string external = Path.Combine(unrelated, "external.txt");
        File.WriteAllText(external, "");
        var cache = new DirectoryListingCache();
        var enumerator = new CountingDirectoryEnumerator();
        string[] Query() => enumerator.CreateMatcher(cache).GetFiles(child, "*.cs").FileList;

        try
        {
            Query().Length.ShouldBe(1);
            int warmedEnumerations = enumerator.Count;
            GlobResultCache.Entry stored = cache.GlobResults.Values.Single();
            Query().Length.ShouldBe(1);
            enumerator.Count.ShouldBe(warmedEnumerations);
            cache.GlobResults.Values.Single().ShouldBeSameAs(stored);

            File.Move(external, Path.Combine(unrelated, "renamed.txt"));
            Query().Length.ShouldBe(1);
            enumerator.Count.ShouldBe(warmedEnumerations, "An unrelated rename outside the input must not invalidate its listing.");
            cache.GlobResults.Values.Single().ShouldBeSameAs(stored, "An unrelated rename outside the input must not invalidate its glob.");

            File.WriteAllText(Path.Combine(child, "New.cs"), "");
            Query().Length.ShouldBe(2);
            enumerator.Count.ShouldBeGreaterThan(warmedEnumerations);

            Directory.Move(input, input + "-old");
            Directory.CreateDirectory(child);
            File.WriteAllText(Path.Combine(child, "Replacement.cs"), "");
            string[] actual = Query();
            actual.Length.ShouldBe(1);
            Path.GetFileName(actual[0]).ShouldBe("Replacement.cs");
        }
        finally
        {
            cache.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeUnchangedDirectoriesReuseTheirAncestorWalk()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string path = env.CreateFolder().Path;
        var journal = new DirectoryJournal();
        try
        {
            journal.ReadStamp(path, out DirectoryChangeStamp before).ShouldBe(DirectoryStampStatus.Available);
            long walks = journal.AncestorWalks;
            walks.ShouldBeGreaterThan(0);
            journal.ReadStamp(path, out DirectoryChangeStamp after).ShouldBe(DirectoryStampStatus.Available);
            after.ShouldBe(before);
            journal.AncestorWalks.ShouldBe(walks);

            File.WriteAllText(Path.Combine(path, "New.cs"), "");
            journal.ReadStamp(path, out after).ShouldBe(DirectoryStampStatus.Available);
            after.ShouldNotBe(before);
            journal.AncestorWalks.ShouldBeGreaterThan(walks);
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeReadsReopenAJournalThatMayHaveMissedRecordsButRejectALastingError()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string path = env.CreateFolder().Path;
        var binding = new DriveLetterVolumes();
        var journal = new DirectoryJournal();
        try
        {
            journal.ReadStamp(path, out DirectoryChangeStamp before, binding).ShouldBe(DirectoryStampStatus.Available);

            // As when the journal was trimmed past what was read, for example by a large checkout between builds.
            journal.OpenVolumes.Single().State.Disable();
            journal.ReadStamp(path, out DirectoryChangeStamp after, binding).ShouldBe(DirectoryStampStatus.Available,
                "A gap in the journal must not turn the drive off for the life of the process.");
            after.ShouldNotBe(before, "Tracking starts over, so no stamp issued before the gap may match.");
            journal.CanStamp(path).ShouldBeTrue();

            journal.OpenVolumes.Single().DisableOnLastingError((int)WIN32_ERROR.ERROR_INVALID_FUNCTION);
            journal.ReadStamp(path, out _, binding).ShouldBe(DirectoryStampStatus.Unavailable);
            journal.CanStamp(path).ShouldBeFalse("A journal that can't be read is not opened again on every read.");
        }
        finally
        {
            journal.Clear();
        }
    }

#if FEATURE_SYMLINK_TARGET
    [Fact(Skip = "Requires an accessible NTFS or ReFS journal and Windows symbolic links.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAndSymbolicLinksAvailable))]
    public void NativeReadsRejectALinkedAncestorAfterTheFolderWasChecked()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(input, "child")).FullName;
        string target = Path.Combine(root, "target");
        var journal = new DirectoryJournal();
        try
        {
            journal.ReadStamp(child, out DirectoryChangeStamp before).ShouldBe(DirectoryStampStatus.Available);
            journal.ReadStamp(child, out _).ShouldBe(DirectoryStampStatus.Available);
            Directory.Move(input, target);
            journal.ReadStamp(Path.Combine(target, "child"), out DirectoryChangeStamp moved).ShouldBe(DirectoryStampStatus.Available);
            moved.IdentityLow.ShouldBe(before.IdentityLow);
            moved.IdentityHigh.ShouldBe(before.IdentityHigh);

            Directory.CreateSymbolicLink(input, target);
            journal.ReadStamp(child, out _).ShouldNotBe(DirectoryStampStatus.Available, "A matching directory ID must not bypass the resolved-path check.");
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS journal and Windows symbolic links.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAndSymbolicLinksAvailable))]
    public void NativeVerifiedFoldersAreReusedUntilTheJournalOrDriveBindingChanges()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(input, "child")).FullName;
        var binding = new DriveLetterVolumes();
        var journal = new DirectoryJournal();
        try
        {
            journal.ReadStamp(child, out DirectoryChangeStamp before, binding).ShouldBe(DirectoryStampStatus.Available);
            long reads = journal.FoldersOpened;
            journal.ReadStamp(child, out DirectoryChangeStamp reused, binding).ShouldBe(DirectoryStampStatus.Available);
            reused.ShouldBe(before);
            journal.FoldersOpened.ShouldBe(reads, "An unchanged verified folder does not need another native read.");

            journal.ReadStamp(child, out _, new DriveLetterVolumes(_ => Guid.NewGuid())).ShouldBe(DirectoryStampStatus.Available);
            journal.FoldersOpened.ShouldBe(reads + 1, "A changed drive binding requires a native read.");

            File.WriteAllText(Path.Combine(child, "New.cs"), "");
            journal.ReadStamp(child, out DirectoryChangeStamp changed, binding).ShouldBe(DirectoryStampStatus.Available);
            changed.ShouldNotBe(before);

            string target = Path.Combine(root, "target");
            Directory.Move(input, target);
            Directory.CreateSymbolicLink(input, target);
            journal.ReadStamp(child, out _, binding).ShouldNotBe(DirectoryStampStatus.Available,
                "An ancestor replaced by a link must not reuse the verified folder.");
        }
        finally
        {
            journal.Clear();
        }
    }

#endif

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeVerifiedFoldersAreReusedOnlyForTheSameSpelling()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string folder = Directory.CreateDirectory(Path.Combine(root, "Folder")).FullName;
        string otherCase = Path.Combine(root, "folder");
        var binding = new DriveLetterVolumes();
        var journal = new DirectoryJournal();
        try
        {
            journal.ReadStamp(folder, out DirectoryChangeStamp stamp, binding).ShouldBe(DirectoryStampStatus.Available);
            long reads = journal.FoldersOpened;

            // In a case-sensitive folder, "Folder" and "folder" can be different directories.
            journal.ReadStamp(otherCase, out DirectoryChangeStamp other, binding).ShouldBe(DirectoryStampStatus.Available);
            journal.FoldersOpened.ShouldBe(reads + 1, "A verified folder must not vouch for another spelling.");
            other.ShouldBe(stamp, "Here both spellings open the same case-insensitive folder.");

            journal.ReadStamp(otherCase, out _, binding).ShouldBe(DirectoryStampStatus.Available);
            journal.FoldersOpened.ShouldBe(reads + 1, "Each spelling is reused once verified.");
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeHardLinksChangeTheStampOfTheFolderTheyAreIn()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        string file = Path.Combine(source, "a.cs");
        string link = Path.Combine(target, "a.cs");
        File.WriteAllText(file, "");
        var journal = new DirectoryJournal();
        try
        {
            journal.ReadStamp(target, out DirectoryChangeStamp before).ShouldBe(DirectoryStampStatus.Available);

            // The Copy task creates hard links this way.
            ((bool)PInvoke.CreateHardLink(link, file)).ShouldBeTrue();
            journal.ReadStamp(target, out DirectoryChangeStamp linked).ShouldBe(DirectoryStampStatus.Available);
            linked.ShouldNotBe(before, "A new hard link adds an entry to its folder.");

            File.Delete(link);
            journal.ReadStamp(target, out DirectoryChangeStamp unlinked).ShouldBe(DirectoryStampStatus.Available);
            unlinked.ShouldNotBe(linked, "Deleting one of two hard links removes an entry from its folder.");
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeReadsDontOpenALinkedPathAgain()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "child"));
        string link = Path.Combine(root, "link");
        RunnerUtilities.RunProcessAndGetOutput("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"", out bool linked, outputHelper: _output);
        linked.ShouldBeTrue();
        string[] paths = [link, Path.Combine(link, "child")];
        var journal = new DirectoryJournal();
        try
        {
            foreach (string path in paths)
            {
                journal.ReadStamp(path, out _).ShouldBe(DirectoryStampStatus.Unavailable);
                long opened = journal.FoldersOpened;
                journal.ReadStamp(path, out _).ShouldBe(DirectoryStampStatus.Unavailable);
                journal.FoldersOpened.ShouldBe(opened, $"'{path}' is or goes through a link, which a later read knows without opening it.");
            }
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeRenamesThroughOneHandleChangeEveryFolderInvolved()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
        string third = Directory.CreateDirectory(Path.Combine(root, "third")).FullName;
        string file = Path.Combine(first, "a.cs");
        File.WriteAllText(file, "");
        var journal = new DirectoryJournal();

        // Windows writes a journal record when a change adds a new reason to the file's open, so renaming twice through one
        // handle is the case where a second record could be left out.
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFileW(file, Delete | Synchronize, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        handle.IsInvalid.ShouldBeFalse();
        try
        {
            journal.ReadStamp(second, out DirectoryChangeStamp secondBefore).ShouldBe(DirectoryStampStatus.Available);
            journal.ReadStamp(third, out DirectoryChangeStamp thirdBefore).ShouldBe(DirectoryStampStatus.Available);

            Rename(handle, Path.Combine(second, "b.cs"));
            journal.ReadStamp(second, out DirectoryChangeStamp secondAfterFirst).ShouldBe(DirectoryStampStatus.Available);
            secondAfterFirst.ShouldNotBe(secondBefore);

            Rename(handle, Path.Combine(third, "c.cs"));
            journal.ReadStamp(second, out DirectoryChangeStamp secondAfterSecond).ShouldBe(DirectoryStampStatus.Available);
            journal.ReadStamp(third, out DirectoryChangeStamp thirdAfter).ShouldBe(DirectoryStampStatus.Available);
            secondAfterSecond.ShouldNotBe(secondAfterFirst, "The second rename through the same handle removes the entry again.");
            thirdAfter.ShouldNotBe(thirdBefore, "The second rename through the same handle adds an entry.");
        }
        finally
        {
            journal.Clear();
        }

        static void Rename(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string target)
        {
            // FILE_RENAME_INFO: a 4-byte flag, the root directory handle (pointer-aligned), the name's length in bytes, the name.
            int rootOffset = IntPtr.Size;
            int lengthOffset = rootOffset + IntPtr.Size;
            int nameOffset = lengthOffset + sizeof(int);
            byte[] info = new byte[nameOffset + ((target.Length + 1) * sizeof(char))];
            BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(lengthOffset), target.Length * sizeof(char));
            for (int i = 0; i < target.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(nameOffset + (i * sizeof(char))), target[i]);
            }

            SetFileInformationByHandle(handle, FileRenameInfo, info, info.Length).ShouldBeTrue();
        }
    }

    private const uint Delete = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint ShareAll = 7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    private const uint OpenExisting = 3;
    private const int FileRenameInfo = 3;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int informationClass, byte[] information, int size);

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeReadsRejectALinkSpelledLikeATrackedFolderInACaseSensitiveFolder()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        MakeCaseSensitiveOrSkip(root);
        string real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(real, "child")).FullName;
        string link = Path.Combine(root, "REAL");
        RunnerUtilities.RunProcessAndGetOutput("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"", out bool linked, outputHelper: _output);
        linked.ShouldBeTrue();
        var journal = new DirectoryJournal();
        try
        {
            // Tracking the real folder first means the link's spelling finds it tracked.
            journal.ReadStamp(child, out _).ShouldBe(DirectoryStampStatus.Available);
            journal.ReadStamp(Path.Combine(link, "child"), out _).ShouldBe(DirectoryStampStatus.Unavailable,
                "In a case-sensitive folder, a name that differs from the real folder's only by case can be a link.");
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeReadsRejectAFolderRenamedByCaseBeforeItIsTracked()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        MakeCaseSensitiveOrSkip(root);
        string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        var journal = new DirectoryJournal();
        try
        {
            journal.AfterPathCheck = opened =>
            {
                journal.AfterPathCheck = null;
                // .NET Framework refuses to rename a folder to a name that differs only by case, so go through another name.
                string moved = Path.Combine(root, "moved");
                Directory.Move(input, moved);
                Directory.Move(moved, Path.Combine(root, "INPUT"));
                Directory.CreateDirectory(input);
                // Another read catches up past the rename before the renamed folder is tracked.
                journal.ReadStamp(root, out _).ShouldBe(DirectoryStampStatus.Available);
            };
            journal.ReadStamp(input, out _).ShouldNotBe(DirectoryStampStatus.Available,
                "The opened folder is now INPUT, so its identity must not be recorded for input.");
        }
        finally
        {
            journal.Clear();
        }
    }

    [Fact(Skip = "Requires an accessible NTFS or ReFS change journal.", SkipType = typeof(DirectoryJournal_Tests), SkipUnless = nameof(WindowsJournalAvailable))]
    public void NativeReadsRejectAFolderReplacedBeforeItIsTracked()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        var binding = new DriveLetterVolumes();
        var journal = new DirectoryJournal();
        try
        {
            journal.AfterPathCheck = opened =>
            {
                journal.AfterPathCheck = null;
                Directory.Move(input, Path.Combine(root, "previous"));
                Directory.CreateDirectory(input);
                // Another read catches up past the rename before the replaced folder is tracked.
                journal.ReadStamp(root, out _).ShouldBe(DirectoryStampStatus.Available);
            };
            journal.ReadStamp(input, out _, binding).ShouldNotBe(DirectoryStampStatus.Available,
                "The opened folder is no longer at the path, so its identity must not be recorded for it.");

            journal.ReadStamp(input, out DirectoryChangeStamp replacement, binding).ShouldBe(DirectoryStampStatus.Available);
            File.WriteAllText(Path.Combine(input, "New.cs"), "");
            journal.ReadStamp(input, out DirectoryChangeStamp changed, binding).ShouldBe(DirectoryStampStatus.Available);
            changed.ShouldNotBe(replacement, "A change in the replacement folder must change its stamp.");
        }
        finally
        {
            journal.Clear();
        }
    }

    private static JournalState CreateState()
        => new(new USN_JOURNAL_DATA_V0 { UsnJournalID = 1 });

    /// <summary>
    /// Makes an empty folder case-sensitive, like the folders WSL creates, or skips the test when Windows can't.
    /// </summary>
    private void MakeCaseSensitiveOrSkip(string folder)
    {
        // fsutil exits with 0 even when it fails, so check the result: a case-sensitive folder doesn't find "PROBE" as "probe".
        RunnerUtilities.RunProcessAndGetOutput("fsutil.exe", $"file setCaseSensitiveInfo \"{folder}\" enable", out _, outputHelper: _output);
        string probe = Directory.CreateDirectory(Path.Combine(folder, "probe")).FullName;
        bool caseSensitive = !Directory.Exists(Path.Combine(folder, "PROBE"));
        Directory.Delete(probe);
        if (!caseSensitive)
        {
            Assert.Skip("Windows can't make this folder case-sensitive.");
        }
    }

    /// <summary>
    /// Tracks a folder and reads the journal up to its end, as a stamp read would.
    /// </summary>
    private static DirectoryStampStatus TrackAndCatchUp(JournalState state, IJournalReader reader, string path, FileId id, out long version,
        int maximumReadBytes = JournalState.MaximumCatchUpBytes)
    {
        state.Folders.Track(path, id);
        version = 0;
        return state.CatchUp(reader, ref maximumReadBytes) && state.Folders.TryGetVersion(path, out version)
            ? DirectoryStampStatus.Available : DirectoryStampStatus.Unavailable;
    }

    private sealed class FakeReader : IJournalReader
    {
        internal int Queries;
        // Gets the number of the query, starting at 1.
        internal Func<int, USN_JOURNAL_DATA_V0> Head = _ => new() { UsnJournalID = 1 };
        internal Func<int, bool> QuerySucceeds = _ => true;
        internal Func<long, byte[]> ReadBuffer = start => Buffer(start + 64);
        public bool Query(out USN_JOURNAL_DATA_V0 info) { info = Head(++Queries); return QuerySucceeds(Queries); }
        public bool Read(long start, out ReadOnlyMemory<byte> data) { data = ReadBuffer(start); return true; }
    }

    /// <summary>
    /// Builds what <c>FSCTL_READ_UNPRIVILEGED_USN_JOURNAL</c> returns: the 8-byte USN to continue from, then the records.
    /// </summary>
    private static byte[] Buffer(long nextUsn, params byte[][] entries)
    {
        int length = sizeof(long);
        foreach (byte[] entry in entries)
        {
            length += entry.Length;
        }

        byte[] buffer = new byte[length];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, nextUsn);
        int offset = sizeof(long);
        foreach (byte[] entry in entries)
        {
            entry.CopyTo(buffer, offset);
            offset += entry.Length;
        }

        return buffer;
    }

    /// <summary>
    /// Builds a <c>USN_RECORD_V2</c> (64 bytes), or with <paramref name="major"/> 3 a <c>USN_RECORD_V3</c> (80 bytes), for an
    /// item named "x". The record's size is why the USNs in these tests go up in steps of 64.
    /// </summary>
    private static byte[] Entry(long usn, FileId file, FileId parent, uint reason, ushort major = 2)
    {
        // V3's file IDs are 128 bits, 16 bytes more than V2's, so every field after them moves by that much.
        int extra = major == 3 ? 16 : 0;
        byte[] data = new byte[64 + extra];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)data.Length); // RecordLength
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), major); // MajorVersion
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), file.Low); // FileReferenceNumber
        if (major == 3)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), file.High);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32), parent.High);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16 + extra / 2), parent.Low); // ParentFileReferenceNumber
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24 + extra), usn); // Usn
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(40 + extra), reason); // Reason
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(56 + extra), 2); // FileNameLength: one character
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(58 + extra), (ushort)(60 + extra)); // FileNameOffset
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(60 + extra), 'x'); // FileName
        return data;
    }
}
#endif
