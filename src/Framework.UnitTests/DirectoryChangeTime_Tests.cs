// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET
using System;
using System.IO;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public sealed class DirectoryChangeTime_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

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
