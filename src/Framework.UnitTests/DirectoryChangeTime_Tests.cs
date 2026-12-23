// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public sealed class DirectoryChangeTime_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Theory]
    [InlineData("ctime")]
    [InlineData("mtime")]
    [InlineData("size")]
    [InlineData("inode")]
    [InlineData("mount")]
    [InlineData("mode")]
    public void LinuxMetadataChangesInvalidateTheCachedListing(string changed)
    {
        var data = LinuxData();
        DirectoryChangeTime.CreateLinuxStamp(data, out DirectoryChangeStamp before).ShouldBe(DirectoryStampStatus.Available);
        switch (changed)
        {
            case "ctime": data.ChangeNanoseconds++; break;
            case "mtime": data.ModifiedNanoseconds++; break;
            case "size": data.Size++; break;
            case "inode": data.Identity++; break;
            case "mount": data.MountId++; break;
            case "mode": data.Mode = (DirectoryChangeTime.UnixFileType)((ushort)data.Mode ^ 0x80); break; // S_IWUSR, a permission bit
        }
        DirectoryChangeTime.CreateLinuxStamp(data, out DirectoryChangeStamp after).ShouldBe(DirectoryStampStatus.Available);
        AssertListingInvalidated(before, after);
    }

    [Theory]
    [InlineData("ctime")]
    [InlineData("mtime")]
    [InlineData("size")]
    [InlineData("inode")]
    [InlineData("device")]
    [InlineData("generation")]
    public void MacOSMetadataChangesInvalidateTheCachedListing(string changed)
    {
        var data = MacOSData();
        DirectoryChangeTime.CreateMacOSStamp(data, 7, out DirectoryChangeStamp before).ShouldBe(DirectoryStampStatus.Available);
        switch (changed)
        {
            case "ctime": data.ChangeNanoseconds++; break;
            case "mtime": data.ModifiedNanoseconds++; break;
            case "size": data.Size++; break;
            case "inode": data.Identity++; break;
            case "device": data.Device++; break;
            case "generation": data.Generation++; break;
        }
        DirectoryChangeTime.CreateMacOSStamp(data, 7, out DirectoryChangeStamp after).ShouldBe(DirectoryStampStatus.Available);
        AssertListingInvalidated(before, after);
    }

    [Theory]
    [InlineData((uint)DirectoryChangeTime.StatxFields.Type)]
    [InlineData((uint)DirectoryChangeTime.StatxFields.Mode)]
    [InlineData((uint)DirectoryChangeTime.StatxFields.Identity)]
    [InlineData((uint)DirectoryChangeTime.StatxFields.MountId)]
    [InlineData((uint)DirectoryChangeTime.StatxFields.ChangeTime)]
    [InlineData((uint)DirectoryChangeTime.StatxFields.ModificationTime)]
    [InlineData((uint)DirectoryChangeTime.StatxFields.Size)]
    public void IncompleteLinuxMetadataCannotProduceAStamp(uint missing)
    {
        var data = LinuxData();
        data.Fields &= ~(DirectoryChangeTime.StatxFields)missing;
        DirectoryChangeTime.CreateLinuxStamp(data, out _).ShouldBe(DirectoryStampStatus.Unavailable);
    }

    [Theory]
    [InlineData(0, (uint)DirectoryChangeTime.RequiredLinuxFields, false)]
    [InlineData(0, (uint)(DirectoryChangeTime.RequiredLinuxFields & ~DirectoryChangeTime.StatxFields.MountId), true)] // Linux before 5.8
    [InlineData(38, 0u, true)] // ENOSYS: the kernel lacks statx
    [InlineData(1, 0u, true)] // EPERM: a seccomp filter blocks statx
    [InlineData(2, 0u, false)] // ENOENT
    [InlineData(13, 0u, false)] // EACCES
    public void StatxTurnsOffLinuxStampsOnlyWhenNoFolderCouldGetOne(int error, uint fields, bool turnsOff)
        => DirectoryChangeTime.StatxCanNeverStamp(error, (DirectoryChangeTime.StatxFields)fields).ShouldBe(turnsOff);

    [Theory]
    [InlineData(-1)]
    [InlineData(1_000_000_000)]
    public void MacOSRejectsInvalidTimestampNanoseconds(long nanoseconds)
    {
        var data = MacOSData();
        data.ChangeNanoseconds = nanoseconds;
        DirectoryChangeTime.CreateMacOSStamp(data, 7, out _).ShouldBe(DirectoryStampStatus.Unavailable);
        data = MacOSData();
        data.ModifiedNanoseconds = nanoseconds;
        DirectoryChangeTime.CreateMacOSStamp(data, 7, out _).ShouldBe(DirectoryStampStatus.Unavailable);
    }

    [Fact]
    public void BothUnixBackendsRejectSymlinksInsteadOfFollowingTheirTargets()
    {
        const ushort symbolicLink = 0xA000; // S_IFLNK
        var linux = LinuxData();
        linux.Mode = (DirectoryChangeTime.UnixFileType)symbolicLink;
        DirectoryChangeTime.CreateLinuxStamp(linux, out _).ShouldBe(DirectoryStampStatus.Unavailable);
        var mac = MacOSData();
        mac.Mode = linux.Mode;
        DirectoryChangeTime.CreateMacOSStamp(mac, 7, out _).ShouldBe(DirectoryStampStatus.Unavailable);
    }

    [Fact]
    public void FutureModificationTimeCannotEnterTheCacheEvenWithAnOldCtime()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var stamp = new DirectoryChangeStamp(1, 2, 3, now - 60, ModifiedSeconds: now + 60);
        stamp.IsOldEnoughToCache(DateTime.UtcNow).ShouldBeFalse();
    }

    // A stamp may be stored once both its times are 1.05 s (10,500,000 ticks) old. The 1969 time puts the cutoff before 1970,
    // where the seconds round down.
    [Theory]
    [InlineData(2026, false)]
    [InlineData(2026, true)]
    [InlineData(1969, false)]
    [InlineData(1969, true)]
    public void EachTimeMustBeOnePointZeroFiveSecondsOld(int year, bool recentModifiedTime)
    {
        DateTime changed = (year == 1969 ? new DateTime(1969, 12, 31, 23, 59, 58, DateTimeKind.Utc) : new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            .AddTicks(1_234_567);
        (long recentSeconds, uint recentNanoseconds) = ToUnixTime(changed);
        (long oldSeconds, uint oldNanoseconds) = ToUnixTime(changed.AddSeconds(-10));
        var stamp = recentModifiedTime
            ? new DirectoryChangeStamp(1, 2, 3, oldSeconds, oldNanoseconds, recentSeconds, recentNanoseconds)
            : new DirectoryChangeStamp(1, 2, 3, recentSeconds, recentNanoseconds, oldSeconds, oldNanoseconds);

        stamp.IsOldEnoughToCache(changed.AddTicks(10_500_000)).ShouldBeTrue();
        stamp.IsOldEnoughToCache(changed.AddTicks(10_499_999)).ShouldBeFalse();

        static (long Seconds, uint Nanoseconds) ToUnixTime(DateTime time)
        {
            long ticks = time.Ticks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            long seconds = ticks / TimeSpan.TicksPerSecond;
            long remainder = ticks % TimeSpan.TicksPerSecond;
            return remainder < 0 ? (seconds - 1, (uint)((remainder + TimeSpan.TicksPerSecond) * 100)) : (seconds, (uint)(remainder * 100));
        }
    }

    [Theory]
    [InlineData("ext2")]
    [InlineData("ext3")]
    [InlineData("ext4")]
    [InlineData("xfs")]
    [InlineData("btrfs")]
    [InlineData("tmpfs")]
    [InlineData("apfs")]
    [InlineData("hfs")]
    public void NativeFilesystemInvalidatesMembershipAndReplacement(string fileSystem)
    {
        bool macOS = fileSystem is "apfs" or "hfs";
        if (macOS ? !OperatingSystem.IsMacOS() : !OperatingSystem.IsLinux())
        {
            Assert.Skip($"Requires a native {fileSystem} filesystem.");
        }
        string fixtureRoot = NativeFileSystemFixture.GetRoot(fileSystem);
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder(Path.Combine(fixtureRoot, "msbuild-metadata-" + Guid.NewGuid().ToString("N"))).Path;
        string input = Path.Combine(root, "input");
        Directory.CreateDirectory(input);
        var cache = new DirectoryListingCache();
        void CheckMutation(Action mutate)
        {
            DirectoryChangeTime.Read(input, out DirectoryChangeStamp before, out _).ShouldBe(DirectoryStampStatus.Available);
            // Wait until the stamp is old enough to store; see DirectoryChangeStamp.IsOldEnoughToCache.
            Thread.Sleep(1200); // Past the 1.05 s a stamp must age before it is stored.
            cache.CanStore(before, DateTime.UtcNow).ShouldBeTrue();
            cache.Store(input, FileMatcher.FileSystemEntity.Files, Directory.GetFiles(input), before);
            cache.TryGet(input, FileMatcher.FileSystemEntity.Files, out _).ShouldBeTrue();
            mutate();
            DirectoryChangeTime.Read(input, out DirectoryChangeStamp after, out _).ShouldBe(DirectoryStampStatus.Available);
            after.ShouldNotBe(before);
            cache.TryGet(input, FileMatcher.FileSystemEntity.Files, out _).ShouldBeFalse();
        }
        string first = Path.Combine(input, "first.cs");
        string second = Path.Combine(input, "second.cs");
        CheckMutation(() => File.WriteAllText(first, ""));
        CheckMutation(() => File.Move(first, second));
        CheckMutation(() => File.Delete(second));
        CheckMutation(() =>
        {
            Directory.Move(input, Path.Combine(root, "previous"));
            Directory.CreateDirectory(input);
        });
        _output.WriteLine($"Native create/rename/delete/replacement coverage passed on {fileSystem}: {fixtureRoot}");
    }

    [UnixOnlyFact]
    public void ASymbolicLinkIsNotStampedAsTheFolderItPointsTo()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        if (DirectoryChangeTime.Read(target, out _, out _) != DirectoryStampStatus.Available)
        {
            Assert.Skip($"The temporary folder's filesystem does not produce directory stamps: {root}");
        }

        string link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, target);
        DirectoryChangeTime.Read(link, out _, out _).ShouldBe(DirectoryStampStatus.Unavailable,
            "A change behind the link wouldn't change the link's own metadata.");
    }

    [UnixOnlyFact]
    public void ParentSegmentsAfterASymbolicLinkStampTheFolderThatIsEnumerated()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        string target = Directory.CreateDirectory(Path.Combine(root, "elsewhere", "project")).FullName;
        string shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "elsewhere", "shared"));
        string link = Path.Combine(root, "project");
        Directory.CreateSymbolicLink(link, target);
        if (DirectoryChangeTime.Read(shared, out DirectoryChangeStamp expected, out _) != DirectoryStampStatus.Available)
        {
            Assert.Skip($"The temporary folder's filesystem does not produce directory stamps: {root}");
        }

        DirectoryChangeTime.Read(Path.Combine(link, "..", "shared"), out DirectoryChangeStamp stamp, out _).ShouldBe(DirectoryStampStatus.Available);

        stamp.IdentityLow.ShouldBe(expected.IdentityLow, "Enumeration resolves '..' textually, so the stamp must come from the same folder.");
    }

    [UnixOnlyFact]
    public void ACachedTemporaryFolderListingIsNotReusedAfterAFileIsAdded()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string root = env.CreateFolder().Path;
        File.WriteAllText(Path.Combine(root, "first.cs"), "");
        if (DirectoryChangeTime.Read(root, out DirectoryChangeStamp stamp, out _) != DirectoryStampStatus.Available)
        {
            Assert.Skip($"The temporary folder's filesystem does not produce directory stamps: {root}");
        }

        var cache = new DirectoryListingCache();

        // Wait only until the folder may be cached; see DirectoryChangeStamp.IsOldEnoughToCache.
        SpinWait.SpinUntil(() => cache.CanStore(stamp, DateTime.UtcNow), TimeSpan.FromSeconds(10)).ShouldBeTrue();
        string[] Query() => [.. new FileMatcher(FileSystems.Default, new ConcurrentDictionary<string, IReadOnlyList<string>>(), directoryListingCache: cache)
            .GetFiles(root, "*.cs").FileList.Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

        Query().ShouldBe(["first.cs"]);
        cache.GlobResults.ShouldNotBeEmpty("The listing must be cached, or there is nothing stale to reuse.");

        File.WriteAllText(Path.Combine(root, "second.cs"), "");
        Query().ShouldBe(["first.cs", "second.cs"]);
    }

    private static void AssertListingInvalidated(DirectoryChangeStamp before, DirectoryChangeStamp after)
    {
        DirectoryChangeStamp current = before;
        DirectoryStampStatus Read(string _, out DirectoryChangeStamp stamp)
        {
            stamp = current;
            return DirectoryStampStatus.Available;
        }
        var cache = new DirectoryListingCache(Read);
        cache.Store("fixture", FileMatcher.FileSystemEntity.Files, ["old.cs"], before);
        cache.TryGet("fixture", FileMatcher.FileSystemEntity.Files, out _).ShouldBeTrue();
        current = after;
        cache.TryGet("fixture", FileMatcher.FileSystemEntity.Files, out _).ShouldBeFalse();
    }

    private static DirectoryChangeTime.StatxData LinuxData() => new()
    {
        Fields = DirectoryChangeTime.RequiredLinuxFields,
        Mode = DirectoryChangeTime.UnixFileType.Directory,
        Identity = 10,
        MountId = 20,
        ChangeSeconds = 1,
        ChangeNanoseconds = 123_456_700,
        ModifiedSeconds = 1,
        ModifiedNanoseconds = 123_456_700,
        Size = 4096,
        DeviceMajor = 8,
        DeviceMinor = 1,
    };

    private static DirectoryChangeTime.MacOSStatData MacOSData() => new()
    {
        Device = 8,
        Identity = 10,
        Mode = DirectoryChangeTime.UnixFileType.Directory,
        ChangeSeconds = 1,
        ChangeNanoseconds = 123_456_700,
        ModifiedSeconds = 1,
        ModifiedNanoseconds = 123_456_700,
        Size = 4096,
        Generation = 2,
    };
}
#endif
