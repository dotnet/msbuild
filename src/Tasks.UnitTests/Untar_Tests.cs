// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Untar relies on System.Formats.Tar which is only available on .NET (not .NET Framework).
#if NET

using System;
using System.Formats.Tar;
using System.IO;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Tasks.UnitTests
{
    public class Untar_Tests
    {
        private readonly MockEngine _mockEngine = new MockEngine();

        [Theory]
        [InlineData(TarDirectory.TarCompression.None)]
        [InlineData(TarDirectory.TarCompression.GZip)]
        [InlineData(TarDirectory.TarCompression.ZStandard)]
        public void CanUntar(TarDirectory.TarCompression compression)
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "F1.txt", "F1");
                testEnvironment.CreateFile(sourceFolder, "F2.txt", "F2");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder, compression);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeTrue(_mockEngine.Log);

                File.ReadAllText(Path.Combine(destination.Path, "F1.txt")).ShouldBe("F1");
                File.ReadAllText(Path.Combine(destination.Path, "F2.txt")).ShouldBe("F2");
            }
        }

        /// <summary>
        /// Regression test for https://github.com/dotnet/msbuild/issues/15331: Yield() and Reacquire() must be called on
        /// the same thread even when the asynchronous extraction resumes on a thread-pool thread.
        /// </summary>
        [Fact]
        public void YieldAndReacquireOnSameThread()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            File.WriteAllBytes(Path.Combine(sourceFolder.Path, "large.bin"), new byte[1024 * 1024]);

            string tarFilePath = CreateTar(testEnvironment, sourceFolder);

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            Untar untar = new Untar
            {
                BuildEngine = _mockEngine,
                DestinationFolder = new TaskItem(destination.Path),
                SkipUnchangedFiles = false,
                SourceFiles = [new TaskItem(tarFilePath)],
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            TarDirectory_Tests.ExecuteOnDedicatedThread(untar).ShouldBeTrue(_mockEngine.Log);

            new FileInfo(Path.Combine(destination.Path, "large.bin")).Length.ShouldBe(1024 * 1024);
        }

        [Fact]
        public void CanUntarWithIncludeFilter()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "included.txt", "included");
                testEnvironment.CreateFile(sourceFolder, "excluded.txt", "excluded");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    Include = "included.txt",
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeTrue(_mockEngine.Log);

                File.Exists(Path.Combine(destination.Path, "included.txt")).ShouldBeTrue(_mockEngine.Log);
                File.Exists(Path.Combine(destination.Path, "excluded.txt")).ShouldBeFalse(_mockEngine.Log);
            }
        }

        [Fact]
        public void CanUntarWithExcludeFilter()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "kept.txt", "kept");
                testEnvironment.CreateFile(sourceFolder, "dropped.txt", "dropped");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    Exclude = "dropped.txt",
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeTrue(_mockEngine.Log);

                File.Exists(Path.Combine(destination.Path, "kept.txt")).ShouldBeTrue(_mockEngine.Log);
                File.Exists(Path.Combine(destination.Path, "dropped.txt")).ShouldBeFalse(_mockEngine.Log);
            }
        }

        [Fact]
        public void SkipsUnchangedFiles()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "unchanged.txt", "unchanged");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar CreateTask() => new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = true,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                CreateTask().Execute().ShouldBeTrue(_mockEngine.Log);

                // A second extraction should skip the unchanged file.
                CreateTask().Execute().ShouldBeTrue(_mockEngine.Log);

                _mockEngine.Log.ShouldContain(nameof(Untar.SkipUnchangedFiles), customMessage: _mockEngine.Log);
            }
        }

        [Fact]
        public void CanOverwriteExistingFile()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "file.txt", "new-content");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(destination, "file.txt", "old-content");

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeTrue(_mockEngine.Log);

                File.ReadAllText(Path.Combine(destination.Path, "file.txt")).ShouldBe("new-content");
            }
        }

        [Fact]
        public void LogsErrorIfSourceFileDoesNotExist()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SourceFiles = [new TaskItem(Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "missing.tar"))],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4332", customMessage: _mockEngine.Log);
            }
        }

        [Fact]
        public void LogsErrorForCorruptArchive()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder folder = testEnvironment.CreateFolder(createFolder: true);
                TransientTestFile corrupt = testEnvironment.CreateFile(folder, "corrupt.tar", "this is not a tar archive");

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SourceFiles = [new TaskItem(corrupt.Path)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4333", customMessage: _mockEngine.Log);
            }
        }

        [Fact]
        public void LogsErrorIfIncludeContainsPropertyReferences()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "file.txt", "file");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SourceFiles = [new TaskItem(tarFilePath)],
                    Include = "$(Include)",
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4338", customMessage: _mockEngine.Log);
            }
        }

        [Fact]
        public void FailIfNotIncrementalLogsError()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
                testEnvironment.CreateFile(sourceFolder, "file.txt", "file");

                string tarFilePath = CreateTar(testEnvironment, sourceFolder);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    FailIfNotIncremental = true,
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4339", customMessage: _mockEngine.Log);
            }
        }

        [Fact]
        public void RejectsTarSlipEntryOutsideDestination()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                // Craft a malicious archive whose entry name traverses out of the destination directory.
                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "malicious.tar");
                string maliciousEntryName = $"..{Path.DirectorySeparatorChar}escaped.txt";

                using (FileStream tarStream = new FileStream(tarFilePath, FileMode.Create, FileAccess.Write))
                using (System.Formats.Tar.TarWriter writer = new System.Formats.Tar.TarWriter(tarStream, System.Formats.Tar.TarEntryFormat.Pax))
                {
                    System.Formats.Tar.PaxTarEntry entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, maliciousEntryName)
                    {
                        DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("pwned")),
                    };
                    writer.WriteEntry(entry);
                }

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeFalse(_mockEngine.Log);

                // The traversal target must not have been written outside the destination directory.
                string escapedPath = Path.GetFullPath(Path.Combine(destination.Path, maliciousEntryName));
                File.Exists(escapedPath).ShouldBeFalse();

                // The failure must surface the dedicated "outside destination directory" error (MSB4334),
                // not a generic "could not open file" (MSB4333).
                _mockEngine.Log.ShouldContain("MSB4334");
            }
        }

        [UnixOnlyFact]
        public void MasksSpecialPermissionBitsByDefault()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                string tarFilePath = CreateTarWithMode(testEnvironment, "F1.txt", "F1", UnixFileMode.SetGroup | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

                TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

                Untar untar = new Untar
                {
                    BuildEngine = _mockEngine,
                    DestinationFolder = new TaskItem(destination.Path),
                    SkipUnchangedFiles = false,
                    SourceFiles = [new TaskItem(tarFilePath)],
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                untar.Execute().ShouldBeTrue(_mockEngine.Log);

#pragma warning disable CA1416 // Validate platform compatibility — guarded by [UnixOnlyFact]
                UnixFileMode extractedMode = File.GetUnixFileMode(Path.Combine(destination.Path, "F1.txt"));
#pragma warning restore CA1416

                // The setgid bit and any other special bits must be dropped when preserving is off.
                (extractedMode & UnixFileMode.SetGroup).ShouldBe(UnixFileMode.None);
                (extractedMode & UnixFileMode.SetUser).ShouldBe(UnixFileMode.None);
                (extractedMode & UnixFileMode.StickyBit).ShouldBe(UnixFileMode.None);
            }
        }

        [Theory]
        [InlineData("shared/a/*", null)]
        [InlineData("./shared/a/*", null)]
        [InlineData("shared/a/*;missing", null)]
        [InlineData(null, "other.txt")]
        public void FiltersMatchEntriesPrefixedWithCurrentDirectory(string? include, string? exclude)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            // Archives created from "." (for example, with "tar -czf archive.tar.gz .") prefix every entry with "./".
            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                new PaxTarEntry(TarEntryType.Directory, "./"),
                CreateFileEntry("./other.txt", "other"),
                CreateFileEntry("./shared/a/x.txt", "x"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            Untar untar = CreateUntar(tarFilePath, destination);
            untar.Include = include;
            untar.Exclude = exclude;

            untar.Execute().ShouldBeTrue(_mockEngine.Log);

            File.ReadAllText(Path.Combine(destination.Path, "shared", "a", "x.txt")).ShouldBe("x");
            File.Exists(Path.Combine(destination.Path, "other.txt")).ShouldBeFalse(_mockEngine.Log);
        }

        [Fact]
        public void ExtractsHardLinks()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateFileEntry("./dir/original.txt", "content"),
                CreateLinkEntry(TarEntryType.HardLink, "./dir/link.txt", "./dir/original.txt"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            CreateUntar(tarFilePath, destination).Execute().ShouldBeTrue(_mockEngine.Log);

            string originalPath = Path.Combine(destination.Path, "dir", "original.txt");
            string linkPath = Path.Combine(destination.Path, "dir", "link.txt");
            File.ReadAllText(linkPath).ShouldBe("content");

            // Both names refer to the same file.
            File.AppendAllText(originalPath, "+");
            File.ReadAllText(linkPath).ShouldBe("content+");
        }

        [Theory]
        [InlineData("../outside.txt", "MSB4340")]
        [InlineData("missing.txt", "MSB4336")]
        public void LogsErrorForInvalidHardLinkTarget(string linkName, string expectedCode)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateLinkEntry(TarEntryType.HardLink, "link.txt", linkName));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            CreateUntar(tarFilePath, destination).Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain(expectedCode, customMessage: _mockEngine.Log);
            File.Exists(Path.Combine(destination.Path, "link.txt")).ShouldBeFalse();
        }

        [RequiresSymbolicLinksFact]
        public void ExtractsSymbolicLinks()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateLinkEntry(TarEntryType.SymbolicLink, "nested/up-link.txt", "../dir/file.txt"),
                CreateFileEntry("dir/file.txt", "content"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "dir/file-link.txt", "file.txt"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "dir-link", "dir"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            // Extracting again must replace or keep the existing links rather than fail on them.
            CreateUntar(tarFilePath, destination).Execute().ShouldBeTrue(_mockEngine.Log);
            CreateUntar(tarFilePath, destination).Execute().ShouldBeTrue(_mockEngine.Log);
            Untar skippingUntar = CreateUntar(tarFilePath, destination);
            skippingUntar.SkipUnchangedFiles = true;
            skippingUntar.Execute().ShouldBeTrue(_mockEngine.Log);

            new FileInfo(Path.Combine(destination.Path, "dir", "file-link.txt")).LinkTarget.ShouldBe("file.txt");
            new FileInfo(Path.Combine(destination.Path, "nested", "up-link.txt")).LinkTarget.ShouldBe(Path.Combine("..", "dir", "file.txt"));
            File.ReadAllText(Path.Combine(destination.Path, "dir", "file-link.txt")).ShouldBe("content");
            File.ReadAllText(Path.Combine(destination.Path, "nested", "up-link.txt")).ShouldBe("content");
            File.ReadAllText(Path.Combine(destination.Path, "dir-link", "file.txt")).ShouldBe("content");
        }

        [RequiresSymbolicLinksFact]
        public void RejectsSymbolicLinksThatResolveOutsideDestination()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder outside = testEnvironment.CreateFolder(createFolder: true);

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateLinkEntry(TarEntryType.SymbolicLink, "relative-escape", "../outside"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "absolute-escape", outside.Path),
                CreateLinkEntry(TarEntryType.SymbolicLink, "a", "."),
                // Through the "a" link this is created next to "a", so ".." refers to the destination's parent.
                CreateLinkEntry(TarEntryType.SymbolicLink, "a/b", ".."),
                // This only escapes once the following "y" link exists.
                CreateLinkEntry(TarEntryType.SymbolicLink, "x", "y/.."),
                CreateLinkEntry(TarEntryType.SymbolicLink, "y", "."));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            CreateUntar(tarFilePath, destination).Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4340", customMessage: _mockEngine.Log);

            foreach (string rejectedLink in new[] { "relative-escape", "absolute-escape", "b", "x" })
            {
                new FileInfo(Path.Combine(destination.Path, rejectedLink)).LinkTarget.ShouldBeNull(rejectedLink);
            }

            new FileInfo(Path.Combine(destination.Path, "a")).LinkTarget.ShouldBe(".");
            new FileInfo(Path.Combine(destination.Path, "y")).LinkTarget.ShouldBe(".");
        }

        [RequiresSymbolicLinksFact]
        public void ExtractsLinkToLaterDirectoryLinkAsDirectory()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            // "first" only points to a directory once "second" exists. Windows can open files through a file link to a
            // directory, but can't use the link itself as a directory, so check that it can be enumerated.
            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                new PaxTarEntry(TarEntryType.Directory, "target"),
                CreateFileEntry("target/file.txt", "content"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "first", "second"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "second", "target"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            CreateUntar(tarFilePath, destination).Execute().ShouldBeTrue(_mockEngine.Log);

            string firstPath = Path.Combine(destination.Path, "first");
            new DirectoryInfo(firstPath).LinkTarget.ShouldBe("second");
            Directory.Exists(firstPath).ShouldBeTrue();
            Directory.GetFiles(firstPath).ShouldBe([Path.Combine(firstPath, "file.txt")]);
            File.ReadAllText(Path.Combine(firstPath, "file.txt")).ShouldBe("content");
        }

        [RequiresSymbolicLinksFact]
        public void RevalidatesSymbolicLinksFromEarlierArchives()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            // Each archive is harmless on its own: "x" only escapes once the second archive turns "y" into a link to ".",
            // and the third archive would then write through "x".
            string firstTarFilePath = CreateTarWithEntries(testEnvironment, CreateLinkEntry(TarEntryType.SymbolicLink, "x", "y/.."));
            string secondTarFilePath = CreateTarWithEntries(testEnvironment, CreateLinkEntry(TarEntryType.SymbolicLink, "y", "."));
            string thirdTarFilePath = CreateTarWithEntries(testEnvironment, CreateFileEntry("x/escaped.txt", "content"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            Untar untar = CreateUntar(firstTarFilePath, destination);
            untar.SourceFiles = [new TaskItem(firstTarFilePath), new TaskItem(secondTarFilePath), new TaskItem(thirdTarFilePath)];

            untar.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4340", customMessage: _mockEngine.Log);
            File.Exists(Path.Combine(Path.GetDirectoryName(destination.Path)!, "escaped.txt")).ShouldBeFalse();
            new DirectoryInfo(Path.Combine(destination.Path, "x")).LinkTarget.ShouldBeNull();
            File.ReadAllText(Path.Combine(destination.Path, "x", "escaped.txt")).ShouldBe("content");
        }

        [RequiresSymbolicLinksFact]
        public void RejectsSymbolicLinksThatLeaveDestinationUnderWindowsRules()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            // On Linux and macOS, "l -> a/../.." leads to the destination, because ".." applies to "sub/deep" that "a" leads
            // to. Windows removes "a/.." textually instead, so there "l" leads to the destination's parent.
            string firstTarFilePath = CreateTarWithEntries(
                testEnvironment,
                new PaxTarEntry(TarEntryType.Directory, "sub/deep/"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "a", "sub/deep"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "l", "a/../.."));
            string secondTarFilePath = CreateTarWithEntries(testEnvironment, CreateFileEntry("l/escaped.txt", "content"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            Untar untar = CreateUntar(firstTarFilePath, destination);
            untar.SourceFiles = [new TaskItem(firstTarFilePath), new TaskItem(secondTarFilePath)];

            untar.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4340", customMessage: _mockEngine.Log);
            File.Exists(Path.Combine(Path.GetDirectoryName(destination.Path)!, "escaped.txt")).ShouldBeFalse();
            new DirectoryInfo(Path.Combine(destination.Path, "l")).LinkTarget.ShouldBeNull();
            new DirectoryInfo(Path.Combine(destination.Path, "a")).LinkTarget.ShouldNotBeNull();
        }

        [RequiresSymbolicLinksFact]
        public void RevalidatesSymbolicLinksWhenCreatingALinkFails()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            // "x" only escapes once "y" exists, and the invalid target of "n" must not prevent "x" from being removed.
            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateLinkEntry(TarEntryType.SymbolicLink, "x", "y/.."),
                CreateLinkEntry(TarEntryType.SymbolicLink, "y", "."),
                CreateLinkEntry(TarEntryType.SymbolicLink, "n", "a\0b"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            CreateUntar(tarFilePath, destination).Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4336", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain("MSB4340", customMessage: _mockEngine.Log);
            new FileInfo(Path.Combine(destination.Path, "x")).LinkTarget.ShouldBeNull();
        }

        [RequiresSymbolicLinksFact]
        public void RejectsAbsoluteSymbolicLinkTargetsOutsideDestinationWithoutFollowingThem()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: true);

            // The target is outside the destination as written, even though following it would lead back inside.
            TransientTestFolder outside = testEnvironment.CreateFolder(createFolder: true);
            string outsideLinkPath = Path.Combine(outside.Path, "back");
            Directory.CreateSymbolicLink(outsideLinkPath, destination.Path);

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateLinkEntry(TarEntryType.SymbolicLink, "l", outsideLinkPath));

            CreateUntar(tarFilePath, destination).Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4340", customMessage: _mockEngine.Log);
            new FileInfo(Path.Combine(destination.Path, "l")).LinkTarget.ShouldBeNull();
        }

        [RequiresSymbolicLinksFact]
        public void ReportsSymbolicLinkCyclesAsUnresolvable()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateLinkEntry(TarEntryType.SymbolicLink, "a", "b"),
                CreateLinkEntry(TarEntryType.SymbolicLink, "b", "a"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);

            CreateUntar(tarFilePath, destination).Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4336", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldNotContain("MSB4340", customMessage: _mockEngine.Log);
        }

        [Fact]
        public void RetainsPreviousBehaviorWhenChangeWaveIsDisabled()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_15.ToString());
            ChangeWaves.ResetStateForTests();

            string tarFilePath = CreateTarWithEntries(
                testEnvironment,
                CreateFileEntry("./dir/original.txt", "content"),
                CreateLinkEntry(TarEntryType.HardLink, "./dir/link.txt", "./dir/original.txt"));

            TransientTestFolder destination = testEnvironment.CreateFolder(createFolder: false);
            CreateUntar(tarFilePath, destination).Execute().ShouldBeTrue(_mockEngine.Log);

            File.Exists(Path.Combine(destination.Path, "dir", "original.txt")).ShouldBeTrue();
            File.Exists(Path.Combine(destination.Path, "dir", "link.txt")).ShouldBeFalse();

            TransientTestFolder filteredDestination = testEnvironment.CreateFolder(createFolder: false);
            Untar filteredUntar = CreateUntar(tarFilePath, filteredDestination);
            filteredUntar.Include = "dir/*;missing";
            filteredUntar.Execute().ShouldBeTrue(_mockEngine.Log);

            File.Exists(Path.Combine(filteredDestination.Path, "dir", "original.txt")).ShouldBeFalse();
        }

        private Untar CreateUntar(string tarFilePath, TransientTestFolder destination) => new Untar
        {
            BuildEngine = _mockEngine,
            DestinationFolder = new TaskItem(destination.Path),
            SkipUnchangedFiles = false,
            SourceFiles = [new TaskItem(tarFilePath)],
            TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
        };

        private static PaxTarEntry CreateFileEntry(string entryName, string content) => new PaxTarEntry(TarEntryType.RegularFile, entryName)
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
        };

        private static PaxTarEntry CreateLinkEntry(TarEntryType entryType, string entryName, string linkName) => new PaxTarEntry(entryType, entryName)
        {
            LinkName = linkName,
        };

        private static string CreateTarWithEntries(TestEnvironment testEnvironment, params TarEntry[] entries)
        {
            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "entries.tar");

            using FileStream tarStream = new FileStream(tarFilePath, FileMode.Create, FileAccess.Write);
            using TarWriter writer = new TarWriter(tarStream);

            foreach (TarEntry entry in entries)
            {
                writer.WriteEntry(entry);
            }

            return tarFilePath;
        }

        private string CreateTarWithMode(TestEnvironment testEnvironment, string entryName, string content, UnixFileMode mode)
        {
            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "modes.tar");

            using (FileStream tarStream = new FileStream(tarFilePath, FileMode.Create, FileAccess.Write))
            using (System.Formats.Tar.TarWriter writer = new System.Formats.Tar.TarWriter(tarStream))
            {
                System.Formats.Tar.UstarTarEntry entry = new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, entryName)
                {
                    Mode = mode,
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
                };

                writer.WriteEntry(entry);
            }

            return tarFilePath;
        }

        private string CreateTar(TestEnvironment testEnvironment, TransientTestFolder sourceFolder, TarDirectory.TarCompression compression = TarDirectory.TarCompression.None)
        {
            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                Compression = compression.ToString(),
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            return tarFilePath;
        }
    }
}

#endif


