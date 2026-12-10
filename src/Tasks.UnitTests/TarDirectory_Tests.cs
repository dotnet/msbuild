// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TarDirectory relies on System.Formats.Tar which is only available on .NET (not .NET Framework).
#if NET

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Build.Utilities;
using Microsoft.Build.UnitTests;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Tasks.UnitTests
{
    public class TarDirectory_Tests
    {
        private readonly ITestOutputHelper _output;

        private readonly MockEngine _mockEngine;

        public TarDirectory_Tests(ITestOutputHelper output)
        {
            _output = output;
            _mockEngine = new MockEngine(output);
        }

        [Theory]
        [InlineData(TarDirectory.TarCompression.None)]
        [InlineData(TarDirectory.TarCompression.GZip)]
        [InlineData(TarDirectory.TarCompression.ZStandard)]
        public void CanTarDirectory(TarDirectory.TarCompression compression)
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "6DE6060259C44DB6B145159376751C22.txt", "6DE6060259C44DB6B145159376751C22");
                testEnvironment.CreateFile(sourceFolder, "CDA3DD8C25A54A7CAC638A444CB1EAD0.txt", "CDA3DD8C25A54A7CAC638A444CB1EAD0");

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

                _mockEngine.Log.ShouldContain(sourceFolder.Path, customMessage: _mockEngine.Log);
                _mockEngine.Log.ShouldContain(tarFilePath, customMessage: _mockEngine.Log);

                // Should not contain any warnings in the TarDirectory bucket (MSB4321 - MSB4330).
                _mockEngine.Log.ShouldNotContain("MSB432", customMessage: _mockEngine.Log);

                GetTarEntryNames(tarFilePath, compression)
                    .ShouldBe(
                        [
                            "6DE6060259C44DB6B145159376751C22.txt",
                            "CDA3DD8C25A54A7CAC638A444CB1EAD0.txt"
                        ],
                        ignoreOrder: true);
            }
        }

        /// <summary>
        /// Regression test for https://github.com/dotnet/msbuild/issues/15331: Yield() and Reacquire() must be called on
        /// the same thread even when the asynchronous write resumes on a thread-pool thread.
        /// </summary>
        [Fact]
        public void YieldAndReacquireOnSameThread()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            File.WriteAllBytes(Path.Combine(sourceFolder.Path, "large.bin"), new byte[1024 * 1024]);

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            ExecuteOnDedicatedThread(tarDirectory).ShouldBeTrue(_mockEngine.Log);

            GetTarEntryNames(tarFilePath, TarDirectory.TarCompression.None).ShouldBe(["large.bin"]);
        }

        /// <summary>
        /// Runs <paramref name="task"/> on a dedicated (non-thread-pool) thread so that any asynchronous continuation is
        /// guaranteed to resume on a different thread than the one that started executing the task.
        /// </summary>
        internal static bool ExecuteOnDedicatedThread(Microsoft.Build.Framework.ITask task)
        {
            bool result = false;
            Exception? exception = null;

            Thread thread = new Thread(() =>
            {
                try
                {
                    result = task.Execute();
                }
                catch (Exception e)
                {
                    exception = e;
                }
            });

            thread.Start();
            thread.Join();

            exception.ShouldBeNull();

            return result;
        }

        [Fact]
        public void CanOverwriteExistingFile()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "F1C22D660B0D4DAAA296C1B980320B03.txt", "F1C22D660B0D4DAAA296C1B980320B03");
                testEnvironment.CreateFile(sourceFolder, "AA825D1CB154492BAA58E1002CE1DFEB.txt", "AA825D1CB154492BAA58E1002CE1DFEB");

                TransientTestFile file = testEnvironment.CreateFile(testEnvironment.DefaultTestDirectory, "test.tar", contents: "test");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(file.Path),
                    Overwrite = true,
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                _mockEngine.Log.ShouldContain(sourceFolder.Path, customMessage: _mockEngine.Log);
                _mockEngine.Log.ShouldContain(file.Path, customMessage: _mockEngine.Log);

                GetTarEntryNames(file.Path, TarDirectory.TarCompression.None)
                    .ShouldBe(
                        [
                            "F1C22D660B0D4DAAA296C1B980320B03.txt",
                            "AA825D1CB154492BAA58E1002CE1DFEB.txt"
                        ],
                        ignoreOrder: true);
            }
        }

        [Fact]
        public void LogsErrorIfDestinationExists()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder folder = testEnvironment.CreateFolder(createFolder: true);

                TransientTestFile file = testEnvironment.CreateFile("foo.tar", "foo");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(file.Path),
                    SourceDirectory = new TaskItem(folder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4322", customMessage: _mockEngine.Log);
            }
        }

        [Fact]
        public void CancelStopsBeforeWritingArchive()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "A9E8E0B7F0C24F3E8F7F1B2C3D4E5F60.txt", "A9E8E0B7F0C24F3E8F7F1B2C3D4E5F60");

                string tarFilePath = Path.Combine(testEnvironment.DefaultTestDirectory.Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                // Cancelling before Execute means the very first write-loop iteration observes cancellation and stops.
                tarDirectory.Cancel();

                tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

                // Cancellation is a clean stop, not a failure, so no error is logged.
                _mockEngine.Log.ShouldNotContain("MSB432", customMessage: _mockEngine.Log);

                // The partially-written archive is cleaned up so a later non-Overwrite build is not blocked.
                File.Exists(tarFilePath).ShouldBeFalse(_mockEngine.Log);
            }
        }

        [Fact]
        public void LogsErrorIfDirectoryDoesNotExist()
        {
            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "test.tar")),
                SourceDirectory = new TaskItem(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4321", customMessage: _mockEngine.Log);
        }

        [Theory]
        [InlineData(nameof(TarEntryFormat.Pax), TarEntryFormat.Pax)]
        [InlineData(nameof(TarEntryFormat.Gnu), TarEntryFormat.Gnu)]
        [InlineData(nameof(TarEntryFormat.Ustar), TarEntryFormat.Ustar)]
        [InlineData(nameof(TarEntryFormat.V7), TarEntryFormat.V7)]

        // The value is matched case-insensitively, and an empty value selects the Pax default.
        [InlineData("gnu", TarEntryFormat.Gnu)]
        [InlineData("", TarEntryFormat.Pax)]
        [InlineData(null, TarEntryFormat.Pax)]
        public void CanTarDirectoryWithFormat(string? format, TarEntryFormat expectedFormat)
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "3F6D2F2E3C1A4B5C8D9E0F1A2B3C4D5E.txt", "content");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    Format = format,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                GetTarEntryFormats(tarFilePath)
                    .ShouldAllBe(entryFormat => entryFormat == expectedFormat, _mockEngine.Log);

                GetTarEntryNames(tarFilePath, TarDirectory.TarCompression.None)
                    .ShouldBe(["3F6D2F2E3C1A4B5C8D9E0F1A2B3C4D5E.txt"]);
            }
        }

        [Fact]
        public void InvalidFormatLogsError()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "0F1E2D3C4B5A69788796A5B4C3D2E1F0.txt", "content");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    Format = "NotARealFormat",
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4326", customMessage: _mockEngine.Log);

                File.Exists(tarFilePath).ShouldBeFalse();
            }
        }

        [Fact]
        public void InvalidCompressionLogsError()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "5C4B3A29180716253443526170F1E2D3.txt", "content");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    Compression = "NotARealCompression",
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4327", customMessage: _mockEngine.Log);

                File.Exists(tarFilePath).ShouldBeFalse();
            }
        }

        [Theory]
        [InlineData(TarDirectory.TarCompression.GZip)]
        [InlineData(TarDirectory.TarCompression.ZStandard)]
        public void CompressionLevelIsApplied(TarDirectory.TarCompression compression)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            Random random = new(42);
            string[] words = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
            testEnvironment.CreateFile(sourceFolder, "words.txt", string.Join(" ", Enumerable.Range(0, 100_000).Select(_ => words[random.Next(words.Length)] + random.Next(100))));

            long CreateArchive(string? compressionLevel)
            {
                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    Compression = compression.ToString(),
                    CompressionLevel = compressionLevel,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);
                GetTarEntryNames(tarFilePath, compression).ShouldBe(["words.txt"]);

                return new FileInfo(tarFilePath).Length;
            }

            long optimal = CreateArchive(compressionLevel: null);
            CreateArchive("optimal").ShouldBe(optimal);
            CreateArchive(nameof(System.IO.Compression.CompressionLevel.SmallestSize)).ShouldBeLessThan(optimal);
            CreateArchive(nameof(System.IO.Compression.CompressionLevel.NoCompression)).ShouldBeGreaterThan(optimal);
        }

        [Theory]
        [InlineData("NotARealLevel")]
        [InlineData("1")]
        [InlineData("Optimal,Fastest")]
        public void InvalidCompressionLevelLogsError(string compressionLevel)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");
            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar.gz");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                Compression = nameof(TarDirectory.TarCompression.GZip),
                CompressionLevel = compressionLevel,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4349", customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Fact]
        public void UnknownFormatFallsBackToPax()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "1A2B3C4D5E6F70819AABBCCDDEEFF001.txt", "content");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,

                    // TarEntryFormat.Unknown is not a real archive format; the task falls back to the Pax default.
                    Format = nameof(TarEntryFormat.Unknown),
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                GetTarEntryFormats(tarFilePath)
                    .ShouldAllBe(entryFormat => entryFormat == TarEntryFormat.Pax, _mockEngine.Log);
            }
        }

        [Fact]
        public void WritesEntriesInDeterministicSortedOrder()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                // Create files and a nested directory in a deliberately non-sorted order to prove the task
                // reorders them rather than relying on the filesystem enumeration order.
                testEnvironment.CreateFile(sourceFolder, "zebra.txt", "z");
                testEnvironment.CreateFile(sourceFolder, "apple.txt", "a");
                TransientTestFolder nestedFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "middle"), createFolder: true);
                testEnvironment.CreateFile(nestedFolder, "inner.txt", "i");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                // Entries must be emitted in ordinal-sorted order, and a directory must always precede its
                // contents (its name ends in '/', which is a prefix of everything inside it).
                GetAllTarEntryNames(tarFilePath)
                    .ShouldBe(["apple.txt", "middle/", "middle/inner.txt", "zebra.txt"]);
            }
        }

        [Theory]
        [InlineData("1704067200")]
        [InlineData("2024-01-01T00:00:00Z")]
        public void DeterministicTimestampStampsEveryEntry(string deterministicTimestamp)
        {
            DateTimeOffset expected = DateTimeOffset.FromUnixTimeSeconds(1704067200);

            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "a.txt", "a");
                TransientTestFolder nestedFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "nested"), createFolder: true);
                testEnvironment.CreateFile(nestedFolder, "b.txt", "b");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DeterministicTimestamp = deterministicTimestamp,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                GetTarEntryModificationTimes(tarFilePath)
                    .ShouldAllBe(modificationTime => modificationTime == expected, _mockEngine.Log);
            }
        }

        [Fact]
        public void DeterministicTimestampProducesByteIdenticalArchives()
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "z.txt", "z");
                testEnvironment.CreateFile(sourceFolder, "a.txt", "a");
                TransientTestFolder nestedFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "nested"), createFolder: true);
                testEnvironment.CreateFile(nestedFolder, "b.txt", "b");

                byte[] first = TarWithDeterministicTimestamp(testEnvironment, sourceFolder.Path, "1704067200");
                byte[] second = TarWithDeterministicTimestamp(testEnvironment, sourceFolder.Path, "1704067200");

                second.ShouldBe(first);
            }
        }

        [Theory]
        [InlineData("not-a-timestamp")]
        [InlineData("-62135596801")] // one second below DateTimeOffset.MinValue
        [InlineData("253402300800")] // one second above DateTimeOffset.MaxValue
        [InlineData("99999999999999")] // grossly out of range
        [InlineData("1704067200000")] // Unix milliseconds mistaken for seconds
        public void LogsErrorForInvalidDeterministicTimestamp(string deterministicTimestamp)
        {
            using (TestEnvironment testEnvironment = TestEnvironment.Create())
            {
                TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);

                testEnvironment.CreateFile(sourceFolder, "a.txt", "a");

                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DeterministicTimestamp = deterministicTimestamp,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

                _mockEngine.Log.ShouldContain("MSB4324", customMessage: _mockEngine.Log);
                File.Exists(tarFilePath).ShouldBeFalse(_mockEngine.Log);
            }
        }

        private byte[] TarWithDeterministicTimestamp(TestEnvironment testEnvironment, string sourceDirectory, string deterministicTimestamp)
        {
            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DeterministicTimestamp = deterministicTimestamp,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceDirectory),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            return File.ReadAllBytes(tarFilePath);
        }

        [Theory]
        [InlineData("2001", "2001", null, null, 2001, 2001, "", "")]
        [InlineData(null, null, "root", "root", 0, 0, "root", "root")]
        [InlineData("1000", null, "builder", null, 1000, 0, "builder", "")]
        public void RecordsSpecifiedOwnershipOnEveryEntry(string? ownerId, string? groupId, string? ownerName, string? groupName, int expectedUid, int expectedGid, string expectedUserName, string expectedGroupName)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFile file = testEnvironment.CreateFile(sourceFolder, "file.txt", "content");
            TransientTestFolder subFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "sub"));
            testEnvironment.CreateFile(subFolder, "nested.txt", "nested");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                OwnerId = ownerId,
                GroupId = groupId,
                OwnerName = ownerName,
                GroupName = groupName,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            List<PosixTarEntry> entries = [];
            using (FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (TarReader reader = new TarReader(stream))
            {
                for (TarEntry? entry = reader.GetNextEntry(); entry is not null; entry = reader.GetNextEntry())
                {
                    entries.Add(entry.ShouldBeAssignableTo<PosixTarEntry>()!);
                }
            }

            entries.Select(entry => entry.Name).ShouldBe(["file.txt", "sub/", "sub/nested.txt"]);
            entries.ShouldAllBe(entry => entry.Uid == expectedUid && entry.Gid == expectedGid && entry.UserName == expectedUserName && entry.GroupName == expectedGroupName);

            // Overriding the ownership must not stamp the entries like DeterministicTimestamp does.
            entries[0].ModificationTime.ShouldBe(new DateTimeOffset(File.GetLastWriteTimeUtc(file.Path)), TimeSpan.FromSeconds(1));
        }

        [Theory]
        [InlineData(nameof(TarDirectory.OwnerId), "-1")]
        [InlineData(nameof(TarDirectory.OwnerId), "root")]
        [InlineData(nameof(TarDirectory.GroupId), "99999999999")]
        public void InvalidOwnershipIdLogsError(string parameterName, string value)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                OwnerId = parameterName == nameof(TarDirectory.OwnerId) ? value : null,
                GroupId = parameterName == nameof(TarDirectory.GroupId) ? value : null,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4328", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain(parameterName, customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Fact]
        public void OwnershipNamesAreNotSupportedWithV7Format()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                Format = nameof(TarEntryFormat.V7),
                GroupName = "root",
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4329", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain(nameof(TarDirectory.GroupName), customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Fact]
        public void OwnershipDoesNotChangeEntryModes()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");
            testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "sub"));

            List<UnixFileMode> GetModes(string? ownerId)
            {
                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    OwnerId = ownerId,
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                List<UnixFileMode> modes = [];
                using FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using TarReader reader = new TarReader(stream);
                for (TarEntry? entry = reader.GetNextEntry(); entry is not null; entry = reader.GetNextEntry())
                {
                    modes.Add(entry.Mode);
                }

                return modes;
            }

            GetModes(ownerId: "0").ShouldBe(GetModes(ownerId: null));
        }

        [Theory]
        [InlineData(nameof(TarEntryFormat.Ustar), nameof(TarDirectory.OwnerId), "2097152")]
        [InlineData(nameof(TarEntryFormat.V7), nameof(TarDirectory.GroupId), "3000000")]
        [InlineData(nameof(TarEntryFormat.Gnu), nameof(TarDirectory.OwnerName), "abcdefghijklmnopqrstuvwxyz0123456")]
        [InlineData(nameof(TarEntryFormat.Ustar), nameof(TarDirectory.GroupName), "abcdefghijklmnopqrstuvwxyz0123456")]
        public void OwnershipValueTooLargeForFormatLogsError(string format, string parameterName, string value)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                Format = format,
                OwnerId = parameterName == nameof(TarDirectory.OwnerId) ? value : null,
                GroupId = parameterName == nameof(TarDirectory.GroupId) ? value : null,
                OwnerName = parameterName == nameof(TarDirectory.OwnerName) ? value : null,
                GroupName = parameterName == nameof(TarDirectory.GroupName) ? value : null,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4330", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain(parameterName, customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [Fact]
        public void DoesNotAddTheArchiveToItself()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            // The archive is written into the directory that is archived, where the archive of a previous build already exists.
            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");
            TransientTestFile previousArchive = testEnvironment.CreateFile(sourceFolder, "archive.tar", "previous archive");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(previousArchive.Path),
                Overwrite = true,
                SourceDirectory = new TaskItem(sourceFolder.Path),
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            ReadTarEntries(previousArchive.Path).Select(entry => entry.Name).ShouldBe(["file.txt"]);
        }

        [Theory]
        [InlineData("./", false, "./")]
        [InlineData("./", true, "./")]
        [InlineData("archive", false, "archive/")]
        [InlineData(@"a\.\b//", true, "a/./b/")]
        public void EntryNamePrefixAddsTheSourceDirectoryAndPrefixesEveryEntry(string entryNamePrefix, bool overrideMetadata, string expectedPrefix)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");
            TransientTestFolder subFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "sub"));
            testEnvironment.CreateFile(subFolder, "nested.txt", "nested");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                EntryNamePrefix = entryNamePrefix,
                Format = "Gnu",
                // Overriding metadata constructs every entry instead of writing it from its source path.
                OwnerId = overrideMetadata ? "2001" : null,
                DeterministicTimestamp = overrideMetadata ? "1704067200" : null,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            List<TarEntry> entries = ReadTarEntries(tarFilePath);
            entries.Select(entry => (entry.Name, entry.EntryType)).ShouldBe(
            [
                (expectedPrefix, TarEntryType.Directory),
                (expectedPrefix + "file.txt", TarEntryType.RegularFile),
                (expectedPrefix + "sub/", TarEntryType.Directory),
                (expectedPrefix + "sub/nested.txt", TarEntryType.RegularFile),
            ]);

            if (overrideMetadata)
            {
                entries.ShouldAllBe(entry => entry.Uid == 2001 && entry.ModificationTime == DateTimeOffset.FromUnixTimeSeconds(1704067200));
            }
        }

        [Theory]
        [InlineData("/rooted/")]
        [InlineData(@"\rooted\")]
        [InlineData("../escape/")]
        [InlineData("a/../b/")]
        [InlineData("C:/drive/")]
        [InlineData("./C:/drive/")]
        public void InvalidEntryNamePrefixLogsError(string entryNamePrefix)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            testEnvironment.CreateFile(sourceFolder, "file.txt", "content");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                EntryNamePrefix = entryNamePrefix,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4348", customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        [RequiresSymbolicLinksFact]
        public void FollowSymbolicLinksStoresLinkTargets()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder realFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "real"));
            testEnvironment.CreateFile(realFolder, "file.txt", "content");
            File.CreateSymbolicLink(Path.Combine(sourceFolder.Path, "file-link.txt"), Path.Combine("real", "file.txt"));
            Directory.CreateSymbolicLink(Path.Combine(sourceFolder.Path, "dir-link"), "real");

            List<TarEntry> CreateArchive(bool followSymbolicLinks, string? ownerId = null)
            {
                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    FollowSymbolicLinks = followSymbolicLinks,
                    OwnerId = ownerId,
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                return ReadTarEntries(tarFilePath);
            }

            CreateArchive(followSymbolicLinks: false).Select(entry => (entry.Name, entry.EntryType)).ShouldBe(
            [
                ("dir-link", TarEntryType.SymbolicLink),
                ("file-link.txt", TarEntryType.SymbolicLink),
                ("real/", TarEntryType.Directory),
                ("real/file.txt", TarEntryType.RegularFile),
            ]);

            List<TarEntry> followed = CreateArchive(followSymbolicLinks: true);
            followed.Select(entry => (entry.Name, entry.EntryType)).ShouldBe(
            [
                ("dir-link/", TarEntryType.Directory),
                ("dir-link/file.txt", TarEntryType.RegularFile),
                ("file-link.txt", TarEntryType.RegularFile),
                ("real/", TarEntryType.Directory),
                ("real/file.txt", TarEntryType.RegularFile),
            ]);
            ReadContent(followed[2]).ShouldBe("content");

            // Overriding the ownership constructs the entries manually, which must follow the links the same way.
            List<TarEntry> followedWithOwnership = CreateArchive(followSymbolicLinks: true, ownerId: "2001");
            followedWithOwnership.Select(entry => (entry.Name, entry.EntryType, entry.Uid)).ShouldBe(
            [
                ("dir-link/", TarEntryType.Directory, 2001),
                ("dir-link/file.txt", TarEntryType.RegularFile, 2001),
                ("file-link.txt", TarEntryType.RegularFile, 2001),
                ("real/", TarEntryType.Directory, 2001),
                ("real/file.txt", TarEntryType.RegularFile, 2001),
            ]);
            ReadContent(followedWithOwnership[2]).ShouldBe("content");
        }

        [UnixOnlyFact]
        [UnsupportedOSPlatform("windows")]
        public void ConstructedEntriesRecordSymbolicLinkMode()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder realFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "real"));
            testEnvironment.CreateFile(realFolder, "file.txt", "content");
            File.SetUnixFileMode(Path.Combine(realFolder.Path, "file.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.CreateSymbolicLink(Path.Combine(sourceFolder.Path, "file-link.txt"), Path.Combine("real", "file.txt"));
            Directory.CreateSymbolicLink(Path.Combine(sourceFolder.Path, "dir-link"), "real");

            List<TarEntry> CreateArchive(string? ownerId = null, string? deterministicTimestamp = null)
            {
                string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

                TarDirectory tarDirectory = new TarDirectory
                {
                    BuildEngine = _mockEngine,
                    DestinationFile = new TaskItem(tarFilePath),
                    SourceDirectory = new TaskItem(sourceFolder.Path),
                    OwnerId = ownerId,
                    DeterministicTimestamp = deterministicTimestamp,
                    TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
                };

                tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

                return ReadTarEntries(tarFilePath);
            }

            const UnixFileMode SymbolicLinkMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

            List<(string, TarEntryType, UnixFileMode)> written = CreateArchive().Select(entry => (entry.Name, entry.EntryType, entry.Mode)).ToList();
            List<(string, TarEntryType, UnixFileMode)> expected = written
                .Select(entry => entry.Item2 == TarEntryType.SymbolicLink ? (entry.Item1, entry.Item2, SymbolicLinkMode) : entry)
                .ToList();
            expected.Count(entry => entry.Item2 == TarEntryType.SymbolicLink).ShouldBe(2);

            // Linux reports 0777 for every link, so constructed entries match the ones WriteEntry creates.
            if (OperatingSystem.IsLinux())
            {
                written.ShouldBe(expected);
            }

            CreateArchive(ownerId: "2001").Select(entry => (entry.Name, entry.EntryType, entry.Mode)).ShouldBe(expected);
            CreateArchive(deterministicTimestamp: "0").Select(entry => (entry.Name, entry.EntryType, entry.Mode)).ShouldBe(expected);
        }

        [UnixOnlyFact]
        [UnsupportedOSPlatform("windows")]
        public void EntryNamePrefixResolvesALinkedSourceDirectoryFromTheRealLocation()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            // "alias/source" leads through "alias -> real/bin" to "real/bin/source -> ../layout", which is "real/layout". Joining
            // "../layout" to "alias/source" as written would lead to the decoy "layout" next to "alias" instead.
            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder binFolder = testEnvironment.CreateFolder(Path.Combine(root.Path, "real", "bin"));
            TransientTestFolder layoutFolder = testEnvironment.CreateFolder(Path.Combine(root.Path, "real", "layout"));
            testEnvironment.CreateFile(layoutFolder, "file.txt", "content");
            TransientTestFolder decoyFolder = testEnvironment.CreateFolder(Path.Combine(root.Path, "layout"));
            File.SetUnixFileMode(layoutFolder.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(decoyFolder.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            Directory.CreateSymbolicLink(Path.Combine(binFolder.Path, "source"), Path.Combine("..", "layout"));
            string aliasPath = Path.Combine(root.Path, "alias");
            Directory.CreateSymbolicLink(aliasPath, binFolder.Path);

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(Path.Combine(aliasPath, "source")),
                EntryNamePrefix = "./",
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            List<TarEntry> entries = ReadTarEntries(tarFilePath);
            entries.Select(entry => (entry.Name, entry.EntryType)).ShouldBe([("./", TarEntryType.Directory), ("./file.txt", TarEntryType.RegularFile)]);
            entries[0].Mode.ShouldBe(File.GetUnixFileMode(layoutFolder.Path));
        }

        [UnixOnlyFact]
        public void FollowSymbolicLinksResolvesRelativeTargetsFromTheRealLocation()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            // "source" is a link to "outside/bin", where "tool -> ../lib/tool.txt" leads to "outside/lib/tool.txt". Removing
            // "source/.." textually would lead to "lib/tool.txt" next to "source" instead.
            TransientTestFolder root = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder binFolder = testEnvironment.CreateFolder(Path.Combine(root.Path, "outside", "bin"));
            TransientTestFolder libFolder = testEnvironment.CreateFolder(Path.Combine(root.Path, "outside", "lib"));
            testEnvironment.CreateFile(libFolder, "tool.txt", "real");
            testEnvironment.CreateFile(testEnvironment.CreateFolder(Path.Combine(root.Path, "lib")), "tool.txt", "decoy");
            File.CreateSymbolicLink(Path.Combine(binFolder.Path, "tool"), Path.Combine("..", "lib", "tool.txt"));
            string sourceLinkPath = Path.Combine(root.Path, "source");
            Directory.CreateSymbolicLink(sourceLinkPath, binFolder.Path);

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceLinkPath),
                FollowSymbolicLinks = true,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeTrue(_mockEngine.Log);

            List<TarEntry> entries = ReadTarEntries(tarFilePath);
            entries.Select(entry => (entry.Name, entry.EntryType)).ShouldBe([("tool", TarEntryType.RegularFile)]);
            ReadContent(entries[0]).ShouldBe("real");
        }

        [RequiresSymbolicLinksFact]
        public void FollowSymbolicLinksDistinguishesCaseOnlySiblingFromCycle()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            TransientTestFolder root = env.CreateFolder(createFolder: true);
            TransientTestFolder source = env.CreateFolder(Path.Combine(root.Path, "pack"));
            string target = Path.Combine(root.Path, "PACK");
            bool isCycle = Directory.Exists(target);
            if (!isCycle)
            {
                env.CreateFile(env.CreateFolder(target), "file.txt", "content");
            }

            string link = Path.Combine(source.Path, "payload");
            Directory.CreateSymbolicLink(link, target);
            string archive = Path.Combine(env.CreateFolder(createFolder: true).Path, "test.tar");
            TarDirectory task = new()
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(archive),
                SourceDirectory = new TaskItem(source.Path),
                FollowSymbolicLinks = true,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            task.Execute().ShouldBe(!isCycle, customMessage: _mockEngine.Log);
            if (isCycle)
            {
                _mockEngine.Log.ShouldContain("MSB4341");
                File.Exists(archive).ShouldBeFalse();
            }
            else
            {
                ReadTarEntries(archive).Select(entry => entry.Name).ShouldBe(["payload/", "payload/file.txt"]);
            }
        }

        [RequiresSymbolicLinksFact]
        public void FollowSymbolicLinksLogsErrorForLoopsAndMissingTargets()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);

            TransientTestFolder sourceFolder = testEnvironment.CreateFolder(createFolder: true);
            TransientTestFolder subFolder = testEnvironment.CreateFolder(Path.Combine(sourceFolder.Path, "sub"));
            string loopLinkPath = Path.Combine(subFolder.Path, "up");
            string danglingLinkPath = Path.Combine(sourceFolder.Path, "dangling.txt");
            Directory.CreateSymbolicLink(loopLinkPath, "..");
            File.CreateSymbolicLink(danglingLinkPath, "missing.txt");

            string tarFilePath = Path.Combine(testEnvironment.CreateFolder(createFolder: true).Path, "test.tar");

            TarDirectory tarDirectory = new TarDirectory
            {
                BuildEngine = _mockEngine,
                DestinationFile = new TaskItem(tarFilePath),
                SourceDirectory = new TaskItem(sourceFolder.Path),
                FollowSymbolicLinks = true,
                TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            };

            tarDirectory.Execute().ShouldBeFalse(_mockEngine.Log);

            _mockEngine.Log.ShouldContain("MSB4341", customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain(loopLinkPath, customMessage: _mockEngine.Log);
            _mockEngine.Log.ShouldContain(danglingLinkPath, customMessage: _mockEngine.Log);
            File.Exists(tarFilePath).ShouldBeFalse();
        }

        internal static List<TarEntry> ReadTarEntries(string tarFilePath)
        {
            List<TarEntry> entries = [];

            using FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using TarReader reader = new TarReader(stream);
            for (TarEntry? entry = reader.GetNextEntry(copyData: true); entry is not null; entry = reader.GetNextEntry(copyData: true))
            {
                entries.Add(entry);
            }

            return entries;
        }

        internal static string ReadContent(TarEntry entry)
        {
            using StreamReader reader = new StreamReader(entry.DataStream!);
            return reader.ReadToEnd();
        }

        private static List<DateTimeOffset> GetTarEntryModificationTimes(string tarFilePath)
        {
            List<DateTimeOffset> modificationTimes = new List<DateTimeOffset>();

            using FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using TarReader reader = new TarReader(stream);
            for (TarEntry? entry = reader.GetNextEntry(); entry is not null; entry = reader.GetNextEntry())
            {
                modificationTimes.Add(entry.ModificationTime);
            }

            return modificationTimes;
        }

        private static List<string> GetAllTarEntryNames(string tarFilePath)
        {
            List<string> names = new List<string>();

            using FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using TarReader reader = new TarReader(stream);
            for (TarEntry? entry = reader.GetNextEntry(); entry is not null; entry = reader.GetNextEntry())
            {
                names.Add(entry.Name);
            }

            return names;
        }

        private static List<string> GetTarEntryNames(string tarFilePath, TarDirectory.TarCompression compression)
        {
            List<string> names = new List<string>();

            using FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // Wrap the file stream in a matching decompression stream, if the archive was compressed.
            Stream? decompressionStream = compression switch
            {
                TarDirectory.TarCompression.None => null,
                TarDirectory.TarCompression.GZip => new GZipStream(stream, CompressionMode.Decompress),
                TarDirectory.TarCompression.ZStandard => new ZstandardStream(stream, CompressionMode.Decompress),
                _ => throw new ArgumentException($"Unexpected compression '{compression}'.", nameof(compression)),
            };

            using (decompressionStream)
            {
                using TarReader reader = new TarReader(decompressionStream ?? stream);
                for (TarEntry? entry = reader.GetNextEntry(); entry is not null; entry = reader.GetNextEntry())
                {
                    if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                    {
                        names.Add(entry.Name);
                    }
                }
            }

            return names;
        }

        private static List<TarEntryFormat> GetTarEntryFormats(string tarFilePath)
        {
            List<TarEntryFormat> formats = new List<TarEntryFormat>();

            using FileStream stream = new FileStream(tarFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using TarReader reader = new TarReader(stream);
            for (TarEntry? entry = reader.GetNextEntry(); entry is not null; entry = reader.GetNextEntry())
            {
                formats.Add(entry.Format);
            }

            return formats;
        }
    }
}

#endif
