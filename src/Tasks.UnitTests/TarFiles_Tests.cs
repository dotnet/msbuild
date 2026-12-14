// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TarFiles relies on System.Formats.Tar which is only available on .NET (not .NET Framework).
#if NET

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using Microsoft.Build.UnitTests;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Tasks.UnitTests
{
    public class TarFiles_Tests
    {
        private readonly ITestOutputHelper _output;

        private readonly MockEngine _mockEngine;

        public TarFiles_Tests(ITestOutputHelper output)
        {
            _output = output;
            _mockEngine = new MockEngine(output);
        }

        [Fact]
        public void CanTarSourceFilesRelativeToSourceFilesRoot()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile package = testEnvironment.CreateFile(root, "a.nupkg", "package");
            TransientTestFile props = testEnvironment.CreateFile(root, "b.props", "props");
            testEnvironment.CreateFile(root, "c.txt", "not archived");
            TransientTestFolder subFolder = testEnvironment.CreateFolder(Path.Combine(root.Path, "sub"));
            TransientTestFile xml = testEnvironment.CreateFile(subFolder, "d.xml", "xml");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                // Inheriting ownership and specifying the same effective owner explicitly still produce one entry.
                SourceFiles = [new TaskItem(xml.Path), new TaskItem(package.Path), new TaskItem(props.Path), new TaskItem(xml.Path, new Dictionary<string, string> { ["OwnerId"] = "2001" })],
                OwnerId = "2001",
                SourceFilesRoot = new TaskItem(root.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

            List<TarEntry> entries = TarDirectory_Tests.ReadTarEntries(tarFilePath);
            entries.Select(entry => entry.Name).ShouldBe(["a.nupkg", "b.props", "sub/d.xml"]);
            entries[2].Uid.ShouldBe(2001);
            TarDirectory_Tests.ReadContent(entries[2]).ShouldBe("xml");
        }

        [Fact]
        public void UsesArchivePathMetadata()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile insideRoot = testEnvironment.CreateFile(root, "inside.txt", "inside");
            TransientTestFile outsideRoot = testEnvironment.CreateFile(testEnvironment.CreateFolder(createFolder: true), "outside.txt", "outside");
            TransientTestFolder directory = testEnvironment.CreateFolder(createFolder: true);

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceFiles =
                [
                    new TaskItem(insideRoot.Path, new Dictionary<string, string> { ["ArchivePath"] = "renamed/inside.txt" }),
                    // ArchivePath is a path inside the archive, so '\' is a separator on every platform.
                    new TaskItem(outsideRoot.Path, new Dictionary<string, string> { ["ArchivePath"] = "lib\\.\\outside.txt" }),
                    new TaskItem(directory.Path, new Dictionary<string, string> { ["ArchivePath"] = "empty" }),
                ],
                SourceFilesRoot = new TaskItem(root.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

            TarDirectory_Tests.ReadTarEntries(tarFilePath).Select(entry => (entry.Name, entry.EntryType)).ShouldBe(
            [
                ("empty/", TarEntryType.Directory),
                ("lib/outside.txt", TarEntryType.RegularFile),
                ("renamed/inside.txt", TarEntryType.RegularFile),
            ]);
        }

        [Fact]
        public void EntryNamePrefixIsAddedToEveryItem()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile package = testEnvironment.CreateFile(root, "a.nupkg", "package");
            TransientTestFile renamed = testEnvironment.CreateFile(root, "b.txt", "renamed");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                EntryNamePrefix = "./",
                SourceFiles =
                [
                    new TaskItem(package.Path),
                    new TaskItem(renamed.Path, new Dictionary<string, string> { ["ArchivePath"] = "lib/b.txt" }),
                ],
                SourceFilesRoot = new TaskItem(root.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

            // Like tar with explicit file operands, only the items are added: there's no entry for the prefix itself.
            TarDirectory_Tests.ReadTarEntries(tarFilePath).Select(entry => entry.Name).ShouldBe(["./a.nupkg", "./lib/b.txt"]);
        }

        [Theory]
        [InlineData("NoSourceFilesRoot")]
        [InlineData("OutsideSourceFilesRoot")]
        [InlineData("ArchivePathWithParentSegment")]
        [InlineData("RootedArchivePath")]
        [InlineData("ArchivePathWithDrive")]
        [InlineData("ArchivePathWithDriveAfterDotSegment")]
        [InlineData("InvalidUnixFileMode")]
        [InlineData("InvalidOwnerId")]
        [InlineData("MissingFile")]
        public void InvalidSourceFileLogsError(string scenario)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder folder = scenario == "OutsideSourceFilesRoot" ? testEnvironment.CreateFolder(createFolder: true) : root;
            string filePath = scenario == "MissingFile"
                ? Path.Combine(folder.Path, "missing.txt")
                : testEnvironment.CreateFile(folder, "file.txt", "content").Path;

            Dictionary<string, string> metadata = scenario switch
            {
                "ArchivePathWithParentSegment" => new() { ["ArchivePath"] = "../escape.txt" },
                "RootedArchivePath" => new() { ["ArchivePath"] = "/rooted.txt" },
                "ArchivePathWithDrive" => new() { ["ArchivePath"] = "C:/drive.txt" },
                "ArchivePathWithDriveAfterDotSegment" => new() { ["ArchivePath"] = "./C:/drive.txt" },
                "InvalidUnixFileMode" => new() { ["UnixFileMode"] = "999" },
                "InvalidOwnerId" => new() { ["OwnerId"] = "abc" },
                _ => [],
            };

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceFiles = [new TaskItem(filePath, metadata)],
                SourceFilesRoot = scenario == "NoSourceFilesRoot" ? null : new TaskItem(root.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4341", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain(filePath, customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MissingOrEmptySourceFilesLogsError(bool isNull)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            // MSBuild passes an empty array to a required item parameter whose item list is empty; null is only possible when
            // the task is created directly.
            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceFiles = isNull ? null! : [],
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4342", customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Theory]
        [InlineData("TwoFiles", "MSB4343")]
        [InlineData("FileAndDirectory", "MSB4343")]
        [InlineData("SameFileWithDifferentMode", "MSB4346")]
        [InlineData("SameFileWithDifferentOwner", "MSB4346")]
        [InlineData("FileInsideFile", "MSB4347")]
        [InlineData("FileNestedInsideFile", "MSB4347")]
        [InlineData("DirectoryInsideFile", "MSB4347")]
        public void ConflictingArchivePathsLogError(string scenario, string expectedCode)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFile first = testEnvironment.CreateFile(testEnvironment.CreateFolder(createFolder: true), "first.txt", "first");
            string secondPath = scenario switch
            {
                "FileAndDirectory" or "DirectoryInsideFile" => testEnvironment.CreateFolder(createFolder: true).Path,
                "SameFileWithDifferentMode" or "SameFileWithDifferentOwner" => first.Path,
                _ => testEnvironment.CreateFile(testEnvironment.CreateFolder(createFolder: true), "second.txt", "second").Path,
            };

            // A file and a directory at the same path are entries "same" and "same/", but extracting one replaces the other.
            // An entry inside the path of a file can't be extracted, because its parent directory can't be created.
            Dictionary<string, string> secondMetadata = scenario switch
            {
                "SameFileWithDifferentMode" => new() { ["ArchivePath"] = "same", ["UnixFileMode"] = "755" },
                "SameFileWithDifferentOwner" => new() { ["ArchivePath"] = "same", ["OwnerId"] = "1000" },
                "FileInsideFile" or "DirectoryInsideFile" => new() { ["ArchivePath"] = "same/inside" },
                "FileNestedInsideFile" => new() { ["ArchivePath"] = "same/nested/inside" },
                _ => new() { ["ArchivePath"] = "same" },
            };

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceFiles =
                [
                    new TaskItem(first.Path, new Dictionary<string, string> { ["ArchivePath"] = "same" }),
                    new TaskItem(secondPath, secondMetadata),
                ],
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain(expectedCode, customMessage: _mockEngine.Log);
            _mockEngine.Errors.ShouldBe(1, customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Fact]
        public void CaseOnlySourceNamesRespectTheSourceFileSystem()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder root = env.CreateFolder(createFolder: true);
            TransientTestFile first = env.CreateFile(root, "readme.txt", "first");
            string second = Path.Combine(root.Path, "README.txt");
            bool sameFile = File.Exists(second);
            if (!sameFile)
            {
                env.CreateFile(root, "README.txt", "second");
            }

            string archive = Path.Combine(env.CreateFolder(createFolder: true).Path, "test.tar");
            Dictionary<string, string> metadata = new() { ["ArchivePath"] = "readme" };
            TarFiles task = new()
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(archive),
                SourceFiles = [new TaskItem(first.Path, metadata), new TaskItem(second, metadata)],
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            task.Execute().ShouldBe(sameFile, customMessage: _mockEngine.Log);
            if (sameFile)
            {
                TarDirectory_Tests.ReadTarEntries(archive).ShouldHaveSingleItem().Name.ShouldBe("readme");
            }
            else
            {
                _mockEngine.Log.ShouldContain("MSB4343");
                File.Exists(archive).ShouldBeFalse();
            }
        }

        [UnixOnlyFact]
        public void RootRelativeDrivePrefixRequiresExplicitArchivePath()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder root = env.CreateFolder(createFolder: true);
            TransientTestFolder directory = env.CreateFolder(Path.Combine(root.Path, "C:"));
            TaskItem source = new(env.CreateFile(directory, "notes.txt", "notes").Path);
            string archive = Path.Combine(env.CreateFolder(createFolder: true).Path, "test.tar");
            bool CreateArchive() => new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(archive),
                SourceFilesRoot = new TaskItem(root.Path),
                SourceFiles = [source],
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            }.Execute();

            CreateArchive().ShouldBeFalse(_mockEngine.Log);
            _mockEngine.Log.ShouldContain("MSB4341");
            _mockEngine.Log.ShouldContain("C:/notes.txt");
            File.Exists(archive).ShouldBeFalse();

            source.SetMetadata("ArchivePath", "data/notes.txt");
            CreateArchive().ShouldBeTrue(_mockEngine.Log);
            TarDirectory_Tests.ReadTarEntries(archive).ShouldHaveSingleItem().Name.ShouldBe("data/notes.txt");
        }

        [Fact]
        public void DirectoryItemsCanContainOtherItems()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder directory = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile file = testEnvironment.CreateFile(testEnvironment.CreateFolder(createFolder: true), "file.txt", "content");
            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            // Only a file's own path is a conflict, not a path that merely starts with its name.
            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceFiles =
                [
                    new TaskItem(directory.Path, new Dictionary<string, string> { ["ArchivePath"] = "lib" }),
                    new TaskItem(file.Path, new Dictionary<string, string> { ["ArchivePath"] = "lib/nested/file.txt" }),
                    new TaskItem(file.Path, new Dictionary<string, string> { ["ArchivePath"] = "tool" }),
                    new TaskItem(file.Path, new Dictionary<string, string> { ["ArchivePath"] = "tools/file.txt" }),
                ],
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

            TarDirectory_Tests.ReadTarEntries(tarFilePath).Select(entry => entry.Name).ShouldBe(["lib/", "lib/nested/file.txt", "tool", "tools/file.txt"]);
        }

        [Fact]
        public void DoesNotAddTheArchiveToItself()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            // A glob over the folder that the archive is written to also matches the archive of a previous build.
            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile file = testEnvironment.CreateFile(root, "file.txt", "content");
            TransientTestFile previousArchive = testEnvironment.CreateFile(root, "archive.tar", "previous archive");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(previousArchive.Path),
                Overwrite = true,
                SourceFiles = [new TaskItem(previousArchive.Path), new TaskItem(file.Path)],
                SourceFilesRoot = new TaskItem(root.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

            TarDirectory_Tests.ReadTarEntries(previousArchive.Path).Select(entry => entry.Name).ShouldBe(["file.txt"]);
        }

        [RequiresSymbolicLinksFact]
        public void OverwriteSkipsThePreviousArchiveReachedThroughADirectoryLink()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder root = env.CreateFolder(createFolder: true);
            TransientTestFolder real = env.CreateFolder(Path.Combine(root.Path, "real"));
            TransientTestFolder nested = env.CreateFolder(Path.Combine(real.Path, "nested"));
            TransientTestFile archive = env.CreateFile(nested, "previous.tar", "old archive");
            env.CreateFile(env.CreateFolder(Path.Combine(nested.Path, "other")), "previous.tar", "keep me");
            string alias = Path.Combine(root.Path, "alias");
            Directory.CreateSymbolicLink(alias, real.Path);
            string aliasDirectory = Path.Combine(alias, "nested");

            TarFiles task = new()
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(archive.Path),
                Overwrite = true,
                SourceFiles = [new TaskItem(Path.Combine(aliasDirectory, "previous.tar")), new TaskItem(Path.Combine(aliasDirectory, "other", "previous.tar"))],
                SourceFilesRoot = new TaskItem(aliasDirectory),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            task.Execute().ShouldBeTrue(_mockEngine.Log);
            TarEntry entry = TarDirectory_Tests.ReadTarEntries(archive.Path).ShouldHaveSingleItem();
            entry.Name.ShouldBe("other/previous.tar");
            TarDirectory_Tests.ReadContent(entry).ShouldBe("keep me");
        }

        [Fact]
        public void ItemMetadataOverridesOwnershipAndMode()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile overridden = testEnvironment.CreateFile(root, "overridden.sh", "#!/bin/sh");
            TransientTestFile inherited = testEnvironment.CreateFile(root, "inherited.txt", "text");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarFiles tarFiles = new TarFiles
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceFiles =
                [
                    new TaskItem(overridden.Path, new Dictionary<string, string> { ["OwnerId"] = "1000", ["OwnerName"] = "builder", ["UnixFileMode"] = "0750" }),
                    new TaskItem(inherited.Path),
                ],
                SourceFilesRoot = new TaskItem(root.Path),
                GroupId = "2001",
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

            List<TarEntry> entries = TarDirectory_Tests.ReadTarEntries(tarFilePath);
            entries.Select(entry => entry.Name).ShouldBe(["inherited.txt", "overridden.sh"]);

            PosixTarEntry inheritedEntry = entries[0].ShouldBeAssignableTo<PosixTarEntry>()!;
            (inheritedEntry.Uid, inheritedEntry.Gid, inheritedEntry.UserName).ShouldBe((0, 2001, ""));

            PosixTarEntry overriddenEntry = entries[1].ShouldBeAssignableTo<PosixTarEntry>()!;
            (overriddenEntry.Uid, overriddenEntry.Gid, overriddenEntry.UserName).ShouldBe((1000, 2001, "builder"));
            overriddenEntry.Mode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }

        [RequiresSymbolicLinksFact]
        public void FollowSymbolicLinksStoresLinkTargets()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder realFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "real"));
            testEnvironment.CreateFile(realFolder, "file.txt", "content");
            string fileLinkPath = Path.Combine(sourceFolder.Path, "file-link.txt");
            string directoryLinkPath = Path.Combine(sourceFolder.Path, "dir-link");
            File.CreateSymbolicLink(fileLinkPath, Path.Combine("real", "file.txt"));
            Directory.CreateSymbolicLink(directoryLinkPath, "real");

            List<TarEntry> CreateArchive(bool followSymbolicLinks)
            {
                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarFiles tarFiles = new TarFiles
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceFiles = [new TaskItem(fileLinkPath), new TaskItem(directoryLinkPath)],
                    SourceFilesRoot = new TaskItem(sourceFolder.Path),
                    FollowSymbolicLinks = followSymbolicLinks,
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarFiles.Execute().ShouldBeTrue(_mockEngine.Log);

                return TarDirectory_Tests.ReadTarEntries(tarFilePath);
            }

            CreateArchive(followSymbolicLinks: false).Select(entry => (entry.Name, entry.EntryType)).ShouldBe(
            [
                ("dir-link", TarEntryType.SymbolicLink),
                ("file-link.txt", TarEntryType.SymbolicLink),
            ]);

            // A directory item adds a directory entry only, also when it's a followed link.
            List<TarEntry> followed = CreateArchive(followSymbolicLinks: true);
            followed.Select(entry => (entry.Name, entry.EntryType)).ShouldBe(
            [
                ("dir-link/", TarEntryType.Directory),
                ("file-link.txt", TarEntryType.RegularFile),
            ]);
            TarDirectory_Tests.ReadContent(followed[1]).ShouldBe("content");
        }
    }
}

#endif
