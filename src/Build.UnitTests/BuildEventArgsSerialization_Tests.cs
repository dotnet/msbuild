// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using FluentAssertions;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Framework;
using Microsoft.Build.Framework.Profiler;
using Microsoft.Build.Logging;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests.BackEnd;
using Shouldly;
using Xunit;
using EngineTaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;
using UtilitiesTaskItem = Microsoft.Build.Utilities.TaskItem;

#nullable disable

namespace Microsoft.Build.UnitTests
{
    public class BuildEventArgsSerializationTests
    {
        public BuildEventArgsSerializationTests()
        {
            // touch the type so that static constructor runs
            _ = ItemGroupLoggingHelper.ItemGroupIncludeLogMessagePrefix;
        }

        [Fact]
        public void WriteBlobFromStream()
        {
            byte[] bytes = new byte[] { 1, 2, 3, 4, 5 };
            MemoryStream inputStream = new MemoryStream(bytes);

            MemoryStream outputStream = new MemoryStream();
            using BinaryWriter binaryWriter = new BinaryWriter(outputStream);
            BuildEventArgsWriter writer = new BuildEventArgsWriter(binaryWriter);

            writer.WriteBlob(BinaryLogRecordKind.ProjectImportArchive, inputStream);
            binaryWriter.Flush();

            outputStream.Position = 0;
            using BinaryReader binaryReader = new BinaryReader(outputStream);
            Assert.Equal(BinaryLogRecordKind.ProjectImportArchive, (BinaryLogRecordKind)binaryReader.Read7BitEncodedInt());
            Assert.Equal(bytes.Length, binaryReader.Read7BitEncodedInt());
            Assert.Equal(bytes, binaryReader.ReadBytes(bytes.Length));
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(3, false)]
        [InlineData(1, true)]
        [InlineData(2, true)]
        public void EmbeddedArchiveIsCompleteForEverySubscriber(int subscriberCount, bool rewriteArchive)
        {
            using var archiveStream = new MemoryStream();
            using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var content = new StreamWriter(archive.CreateEntry("source.txt").Open());
                content.Write("original content");
            }

            archiveStream.Position = 0;
            using var logStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(logStream, Encoding.UTF8, leaveOpen: true);
            var writer = new BuildEventArgsWriter(binaryWriter);
            writer.WriteBlob(BinaryLogRecordKind.ProjectImportArchive, archiveStream);
            writer.Write(new BuildFinishedEventArgs("after archive", null, true));
            binaryWriter.Write((byte)BinaryLogRecordKind.EndOfFile);
            binaryWriter.Flush();
            logStream.Position = 0;

            using var binaryReader = new BinaryReader(logStream);
            using var reader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
            if (rewriteArchive)
            {
                reader.ArchiveFileEncountered += args =>
                {
                    using ArchiveData original = args.ArchiveData;
                    args.ArchiveData = new ArchiveFile(original.FullPath, "rewritten content");
                };
            }

            int archivesRead = 0;
            for (int i = 0; i < subscriberCount; i++)
            {
                reader.EmbeddedContentRead += args =>
                {
                    args.ContentKind.ShouldBe(BinaryLogRecordKind.ProjectImportArchive);
                    using Stream content = args.ContentStream;
                    content.Position.ShouldBe(0);
                    using var copy = new MemoryStream();
                    content.CopyTo(copy);
                    copy.Length.ShouldBe(content.Length);
                    copy.Position = 0;
                    using var archive = new ZipArchive(copy, ZipArchiveMode.Read);
                    ZipArchiveEntry entry = archive.Entries.ShouldHaveSingleItem();
                    entry.FullName.ShouldBe("source.txt");
                    using var text = new StreamReader(entry.Open());
                    text.ReadToEnd().ShouldBe(rewriteArchive ? "rewritten content" : "original content");
                    archivesRead++;
                };
            }

            reader.Read().ShouldBeOfType<BuildFinishedEventArgs>().Message.ShouldBe("after archive");
            reader.Read().ShouldBeNull();
            archivesRead.ShouldBe(subscriberCount);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripBuildStartedEventArgs(bool serializeAllEnvironmentVariables)
        {
            Traits.LogAllEnvironmentVariables = serializeAllEnvironmentVariables;
            var args = new BuildStartedEventArgs(
                "Message",
                "HelpKeyword",
                DateTime.Parse("3/1/2017 11:11:56 AM"));
            Roundtrip(args,
                e => e.Message,
                e => e.HelpKeyword,
                e => e.Timestamp.ToString());

            args = new BuildStartedEventArgs(
                "M",
                null,
                new Dictionary<string, string>
                {
                { "SampleName", "SampleValue" }
                });
            Roundtrip(args,
                e => serializeAllEnvironmentVariables ? TranslationHelpers.ToString(e.BuildEnvironment) : null,
                e => e.HelpKeyword,
                e => e.ThreadId.ToString(),
                e => e.SenderName);

            Traits.LogAllEnvironmentVariables = false;
        }

        [Fact]
        public void RoundtripBuildFinishedEventArgs()
        {
            var args = new BuildFinishedEventArgs(
                "Message",
                null,
                succeeded: true,
                eventTimestamp: DateTime.Parse("12/12/2015 06:11:56 PM"));
            args.BuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6);

            Roundtrip(args,
                e => ToString(e.BuildEventContext),
                e => e.Succeeded.ToString());
        }

        [Fact]
        public void RoundtripBuildCanceledEventArgs()
        {
            var args = new BuildCanceledEventArgs(
                "Message",
                eventTimestamp: DateTime.Parse("12/12/2015 06:11:56 PM"));

            Roundtrip(args,
                e => e.Message,
                e => e.Timestamp.ToString());
        }

        [Fact]
        public void RoundtripLoggersRegisteredEventArgs()
        {
            var args = new LoggersRegisteredEventArgs(new List<RegisteredLoggerInfo>
            {
                new RegisteredLoggerInfo("FileLogger", new[] { @"C:\logs\build.log" }),
                new RegisteredLoggerInfo("BinaryLogger"),
                new RegisteredLoggerInfo(
                    "ConsoleLogger",
                    outputFilePaths: null,
                    verbosity: LoggerVerbosity.Detailed,
                    parameters: "ShowTimestamp;ShowEventId"),
                new RegisteredLoggerInfo(
                    "MultiFileLogger",
                    outputFilePaths: new[] { @"C:\logs\a.log", @"C:\logs\b.log" },
                    verbosity: LoggerVerbosity.Diagnostic,
                    parameters: "LogFile=a.log;LogFile=b.log"),
            });

            Roundtrip(args,
                e => e.Loggers.Count.ToString(CultureInfo.InvariantCulture),
                e => string.Join("|", e.Loggers.Select(l => l.LoggerName)),
                e => string.Join("|", e.Loggers.Select(l => l.Parameters ?? "<null>")),
                e => string.Join("|", e.Loggers.Select(l => l.Verbosity?.ToString() ?? "<null>")),
                e => string.Join("|", e.Loggers.Select(l => string.Join(",", l.OutputFilePaths))));
        }

        [Fact]
        public void RoundtripBuildSubmissionStartedEventArgs()
        {
            var globalVariables = new Dictionary<string, string>
            {
                {"Variable1", "Value1" },
                {"Variable2", "" },
                {"Variable3", null },
            };
            var entryPointProjects = new List<string>()
            {
                "project1",
                "project2",
                "",
            };
            var targetNames = new List<string>()
            {
                "target1",
                "target2",
                "",
            };
            var flag = Execution.BuildRequestDataFlags.FailOnUnresolvedSdk;
            var submissionId = 1234;

            BuildSubmissionStartedEventArgs args = new(
                globalVariables,
                entryPointProjects,
                targetNames,
                flag,
                submissionId);

            Roundtrip<BuildSubmissionStartedEventArgs>(args,
                e => TranslationHelpers.GetPropertiesString(e.GlobalProperties),
                e => TranslationHelpers.GetPropertiesString(e.EntryProjectsFullPath),
                e => TranslationHelpers.GetPropertiesString(e.TargetNames),
                e => e.Flags.ToString(),
                e => e.SubmissionId.ToString());
        }

        [Fact]
        public void RoundtripProjectStartedEventArgs()
        {
            var args = new ProjectStartedEventArgs(
                projectId: 42,
                message: "Project \"test.proj\" (Build target(s)):",
                helpKeyword: "help",
                projectFile: Path.Combine("a", "test.proj"),
                targetNames: "Build",
                properties: new List<DictionaryEntry>() { new DictionaryEntry("Key", "Value") },
                items: new List<DictionaryEntry>() { new DictionaryEntry("Key", new MyTaskItem() { ItemSpec = "TestItemSpec" }) },
                parentBuildEventContext: new BuildEventContext(7, 8, 9, 10, 11, 12),
                globalProperties: new Dictionary<string, string>() { { "GlobalKey", "GlobalValue" } },
                toolsVersion: "Current");
            args.BuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6);

            Roundtrip<ProjectStartedEventArgs>(args,
                e => ToString(e.BuildEventContext),
                e => TranslationHelpers.GetPropertiesString(e.GlobalProperties),
                e => TranslationHelpers.GetMultiItemsString(e.Items),
                e => e.Message,
                e => ToString(e.ParentProjectBuildEventContext),
                e => e.ProjectFile,
                e => e.ProjectId.ToString(),
                e => TranslationHelpers.GetPropertiesString(e.Properties),
                e => e.TargetNames,
                e => e.ThreadId.ToString(),
                e => e.Timestamp.ToString(),
                e => e.ToolsVersion);
        }

        [Fact]
        public void RoundtripProjectFinishedEventArgs()
        {
            var args = new ProjectFinishedEventArgs(
                "Message",
                null,
                "C:\\projectfile.proj",
                true,
                DateTime.Parse("12/12/2015 06:11:56 PM"));

            Roundtrip(args,
                e => e.ProjectFile,
                e => e.Succeeded.ToString());
        }

        [Fact]
        public void RoundtripTargetStartedEventArgs()
        {
            var args = new TargetStartedEventArgs(
                "Message",
                "Help",
                "Build",
                "C:\\projectfile.proj",
                "C:\\Common.targets",
                "ParentTarget",
                TargetBuiltReason.AfterTargets,
                DateTime.Parse("12/12/2015 06:11:56 PM"));

            Roundtrip(args,
                e => e.ParentTarget,
                e => e.ProjectFile,
                e => e.TargetFile,
                e => e.TargetName,
                e => e.BuildReason.ToString(),
                e => e.Timestamp.ToString());
        }

        [Fact]
        public void RoundtripTargetFinishedEventArgs()
        {
            var args = new TargetFinishedEventArgs(
                "Message",
                null,
                "TargetName",
                "C:\\Project.proj",
                "C:\\TargetFile.targets",
                true,
                new List<ITaskItem> { new MyTaskItem() });

            Roundtrip(args,
                e => e.ProjectFile,
                e => e.Succeeded.ToString(),
                e => e.TargetFile,
                e => e.TargetName,
                e => ToString(e.TargetOutputs.OfType<ITaskItem>()));
        }

        [Fact]
        public void RoundtripTaskStartedEventArgs()
        {
            var args = new TaskStartedEventArgs(
                "Message",
                null,
                projectFile: "C:\\project.proj",
                taskFile: "C:\\common.targets",
                taskName: "Csc",
                DateTime.Now,
                "TaskAssemblyLocation");
            args.LineNumber = 42;
            args.ColumnNumber = 999;

            Roundtrip(args,
                e => e.ProjectFile,
                e => e.TaskFile,
                e => e.TaskName,
                e => e.LineNumber.ToString(),
                e => e.ColumnNumber.ToString(),
                e => e.TaskAssemblyLocation);
        }

        [Fact]
        public void RoundtripEnvironmentVariableReadEventArgs()
        {
            EnvironmentVariableReadEventArgs args = new("VarName", "VarValue", "file", 10, 20);
            args.BuildEventContext = new BuildEventContext(4, 5, 6, 7);
            Roundtrip(args,
                e => e.Message,
                e => e.EnvironmentVariableName,
                e => e.BuildEventContext.ToString());
        }

        [Fact]
        public void RoundtripTaskFinishedEventArgs()
        {
            var args = new TaskFinishedEventArgs(
                "Message",
                null,
                "C:\\project.proj",
                "C:\\common.tasks",
                "Csc",
                succeeded: false);

            Roundtrip(args,
                e => e.ProjectFile,
                e => e.TaskFile,
                e => e.TaskName,
                e => e.ThreadId.ToString());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripBuildErrorEventArgs(bool useArguments)
        {
            var args = new BuildErrorEventArgs(
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message with arguments: '{0}'",
                "Help",
                "SenderName",
                DateTime.Parse("9/1/2021 12:02:07 PM"),
                useArguments ? new object[] { "argument0" } : null);

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }


        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripExtendedErrorEventArgs_SerializedAsError(bool withOptionalData)
        {
            var args = new ExtendedBuildErrorEventArgs(
                "extendedDataType",
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message with arguments: '{0}'",
                "Help",
                "SenderName",
                DateTime.Parse("9/1/2021 12:02:07 PM"),
                withOptionalData ? new object[] { "argument0" } : null)
            {
                ExtendedData = withOptionalData ? /*lang=json*/ "{'long-json':'mostly-strings'}" : null,
                ExtendedMetadata = withOptionalData ? new Dictionary<string, string> { { "m1", "v1" }, { "m2", "v2" } } : null,
                BuildEventContext = withOptionalData ? new BuildEventContext(1, 2, 3, 4, 5, 6, 7) : null,
            };

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory,
                e => e.ExtendedType,
                e => TranslationHelpers.ToString(e.ExtendedMetadata),
                e => e.ExtendedData,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripBuildWarningEventArgs(bool useArguments)
        {
            var args = new BuildWarningEventArgs(
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message with arguments: '{0}'",
                "Help",
                "SenderName",
                DateTime.Parse("9/1/2021 12:02:07 PM"),
                useArguments ? new object[] { "argument0" } : null);

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripExtendedWarningEventArgs_SerializedAsWarning(bool withOptionalData)
        {
            var args = new ExtendedBuildWarningEventArgs(
                "extendedDataType",
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message with arguments: '{0}'",
                "Help",
                "SenderName",
                DateTime.Parse("9/1/2021 12:02:07 PM"),
                withOptionalData ? new object[] { "argument0" } : null)
            {
                ExtendedData = withOptionalData ? /*lang=json*/ "{'long-json':'mostly-strings'}" : null,
                ExtendedMetadata = withOptionalData ? new Dictionary<string, string> { { "m1", "v1" }, { "m2", "v2" } } : null,
                BuildEventContext = withOptionalData ? new BuildEventContext(1, 2, 3, 4, 5, 6, 7) : null,
            };

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory,
                e => e.ExtendedType,
                e => TranslationHelpers.ToString(e.ExtendedMetadata),
                e => e.ExtendedData,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripBuildMessageEventArgs(bool useArguments)
        {
            var args = new BuildMessageEventArgs(
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message",
                "Help",
                "SenderName",
                MessageImportance.High,
                DateTime.Parse("12/12/2015 06:11:56 PM"),
                useArguments ? new object[] { "argument0" } : null);

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.Importance.ToString(),
                e => e.ProjectFile,
                e => e.Subcategory,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripExtendedBuildMessageEventArgs_SerializedAsMessage(bool withOptionalData)
        {
            var args = new ExtendedBuildMessageEventArgs(
                "extendedDataType",
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message",
                "Help",
                "SenderName",
                MessageImportance.High,
                DateTime.Parse("12/12/2015 06:11:56 PM"),
                withOptionalData ? new object[] { "argument0" } : null)
            {
                ExtendedData = withOptionalData ? /*lang=json*/ "{'long-json':'mostly-strings'}" : null,
                ExtendedMetadata = withOptionalData ? new Dictionary<string, string> { { "m1", "v1" }, { "m2", "v2" } } : null,
                BuildEventContext = withOptionalData ? new BuildEventContext(1, 2, 3, 4, 5, 6, 7) : null,
            };

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.Importance.ToString(),
                e => e.ProjectFile,
                e => e.Subcategory,
                e => e.ExtendedType,
                e => TranslationHelpers.ToString(e.ExtendedMetadata),
                e => e.ExtendedData,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        /// <summary>
        /// The MSBuild Server lifecycle events are logged as a dedicated <see cref="MSBuildServerLifecycleEventArgs"/>
        /// recorded under its own <see cref="BinaryLogRecordKind.MSBuildServerLifecycle"/>. This keeps the data in a
        /// specific, versionable event type (not an ad-hoc message); binary-log readers that predate the record kind
        /// skip it via the forward-compatible, length-prefixed record framing.
        /// </summary>
        [Fact]
        public void RoundtripMSBuildServerLifecycleEventArgs()
        {
            var args = new MSBuildServerLifecycleEventArgs(
                MSBuildServerLifecycleKind.Spawned,
                processId: 4321,
                reason: null,
                reasonCode: null,
                "MSBuild Server node started for this build only; it will shut down afterward (process ID 4321).",
                MessageImportance.Low,
                shortLived: true)
            {
                BuildEventContext = BuildEventContext.Invalid,
            };

            var memoryStream = new MemoryStream();
            using (var binaryWriter = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
            {
                new BuildEventArgsWriter(binaryWriter).Write(args);
            }

            // The event serializes under its OWN dedicated record kind (not Message), so readers that predate it
            // skip the unknown record via the forward-compatible length-prefixed framing rather than mis-reading it.
            memoryStream.Position = 0;
            using (var rawReader = new BinaryReader(memoryStream, Encoding.UTF8, leaveOpen: true))
            using (var eventsReader = new BuildEventArgsReader(rawReader, BinaryLogger.FileFormatVersion))
            {
                BinaryLogRecordKind eventRecordKind;
                do
                {
                    eventRecordKind = eventsReader.ReadRaw().RecordKind;
                }
                while (eventRecordKind is BinaryLogRecordKind.String
                    or BinaryLogRecordKind.NameValueList
                    or BinaryLogRecordKind.ProjectImportArchive);

                eventRecordKind.ShouldBe(BinaryLogRecordKind.MSBuildServerLifecycle);
            }

            // A current reader reconstructs the strongly-typed event with all of its structured fields.
            memoryStream.Position = 0;
            using (var binaryReader = new BinaryReader(memoryStream, Encoding.UTF8, leaveOpen: true))
            using (var eventsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion))
            {
                var deserialized = eventsReader.Read().ShouldBeOfType<MSBuildServerLifecycleEventArgs>();
                deserialized.Kind.ShouldBe(MSBuildServerLifecycleKind.Spawned);
                deserialized.ShortLived.ShouldBeTrue();
                deserialized.ProcessId.ShouldBe(4321);
                deserialized.Reason.ShouldBeNull();
                deserialized.ReasonCode.ShouldBeNull();
                deserialized.Message.ShouldBe("MSBuild Server node started for this build only; it will shut down afterward (process ID 4321).");
            }
        }

        /// <summary>
        /// Companion to <see cref="RoundtripMSBuildServerLifecycleEventArgs"/> covering the <c>NotUsed</c> kind
        /// with a non-null <see cref="MSBuildServerLifecycleEventArgs.Reason"/> /
        /// <see cref="MSBuildServerLifecycleEventArgs.ReasonCode"/> (the deduplicated-string branch the Spawned
        /// case leaves null) and the <c>Reused</c> kind (a non-zero enum value). Verifies every structured field
        /// round-trips through the binary-log writer/reader.
        /// </summary>
        [Fact]
        public void RoundtripMSBuildServerLifecycleEventArgs_NotUsedAndReused()
        {
            RoundtripAndAssert(new MSBuildServerLifecycleEventArgs(
                MSBuildServerLifecycleKind.NotUsed,
                processId: 0,
                reason: "node reuse is disabled",
                reasonCode: "node-reuse-disabled",
                "MSBuild Server was requested but not used for this build: node reuse is disabled.",
                MessageImportance.Low));

            RoundtripAndAssert(new MSBuildServerLifecycleEventArgs(
                MSBuildServerLifecycleKind.Reused,
                processId: 9876,
                reason: null,
                reasonCode: null,
                "Reusing the running MSBuild Server node for this build (process ID 9876).",
                MessageImportance.Low));

            static void RoundtripAndAssert(MSBuildServerLifecycleEventArgs args)
            {
                args.BuildEventContext = BuildEventContext.Invalid;

                var memoryStream = new MemoryStream();
                using (var binaryWriter = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
                {
                    new BuildEventArgsWriter(binaryWriter).Write(args);
                }

                memoryStream.Position = 0;
                using var binaryReader = new BinaryReader(memoryStream, Encoding.UTF8, leaveOpen: true);
                using var eventsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
                var deserialized = eventsReader.Read().ShouldBeOfType<MSBuildServerLifecycleEventArgs>();
                deserialized.Kind.ShouldBe(args.Kind);
                deserialized.ProcessId.ShouldBe(args.ProcessId);
                deserialized.Reason.ShouldBe(args.Reason);
                deserialized.ReasonCode.ShouldBe(args.ReasonCode);
                deserialized.ShortLived.ShouldBe(args.ShortLived);
                deserialized.Message.ShouldBe(args.Message);
            }
        }

        [Fact]
        public void RoundtripAssemblyLoadBuild()
        {
            string assemblyName = Guid.NewGuid().ToString();
            string assemblyPath = Guid.NewGuid().ToString();
            Guid mvid = Guid.NewGuid();
            string loadingInitiator = Guid.NewGuid().ToString();
            string appDomainName = Guid.NewGuid().ToString();
            AssemblyLoadingContext context =
                (AssemblyLoadingContext)(new Random().Next(Enum.GetNames(typeof(AssemblyLoadingContext)).Length));

            AssemblyLoadBuildEventArgs args = new(context, loadingInitiator, assemblyName, assemblyPath, mvid, appDomainName);

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.Importance.ToString(),
                e => e.ProjectFile,
                e => e.Subcategory,
                e => e.LoadingContext.ToString(),
                e => e.AssemblyName,
                e => e.AssemblyPath,
                e => e.MVID.ToString(),
                e => e.AppDomainDescriptor,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        [Fact]
        public void RoundtripBuildCheckTracingEventArgs()
        {
            string key1 = "AA";
            TimeSpan span1 = TimeSpan.FromSeconds(5);
            string key2 = "b";
            TimeSpan span2 = TimeSpan.FromSeconds(15);
            string key3 = "cCc";
            TimeSpan span3 = TimeSpan.FromSeconds(50);

            Dictionary<string, TimeSpan> stats = new() { { key1, span1 }, { key2, span2 }, { key3, span3 } };

            BuildCheckTracingEventArgs args = new BuildCheckTracingEventArgs(stats);

            Roundtrip(args,
                e => e.TracingData.InfrastructureTracingData.Keys.Count.ToString(),
                e => e.TracingData.InfrastructureTracingData.Keys.ToCsvString(false),
                e => e.TracingData.InfrastructureTracingData.Values
                    .Select(v => v.TotalSeconds.ToString(CultureInfo.InvariantCulture)).ToCsvString(false));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ExtendedCustomBuildEventArgs_SerializedAsMessage(bool withOptionalData)
        {
            ExtendedCustomBuildEventArgs args = new(
                type: "TypeOfExtendedCustom",
                message: withOptionalData ? "a message with args {0} {1}" : null,
                helpKeyword: withOptionalData ? "MSBT123" : null,
                senderName: withOptionalData ? $"UnitTest {Guid.NewGuid()}" : null,
                eventTimestamp: withOptionalData ? DateTime.Parse("3/1/2017 11:11:56 AM") : DateTime.Now,
                messageArgs: withOptionalData ? new object[] { "arg0val", "arg1val" } : null)
            {
                ExtendedData = withOptionalData ? /*lang=json*/ "{'long-json':'mostly-strings'}" : null,
                ExtendedMetadata = withOptionalData ? new Dictionary<string, string> { { "m1", "v1" }, { "m2", "v2" } } : null,
                BuildEventContext = withOptionalData ? new BuildEventContext(1, 2, 3, 4, 5, 6, 7) : null,
            };


            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);
            buildEventArgsWriter.Write(args);

            memoryStream.Position = 0;
            using var binaryReader = new BinaryReader(memoryStream);

            using var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
            var deserialized = buildEventArgsReader.Read();
            ExtendedBuildMessageEventArgs desArgs = (ExtendedBuildMessageEventArgs)deserialized;

            desArgs.ShouldBeOfType(typeof(ExtendedBuildMessageEventArgs));
            desArgs.Message.ShouldBe(args.Message);
            desArgs.HelpKeyword.ShouldBe(args.HelpKeyword);
            desArgs.SenderName.ShouldBe(args.SenderName);
            desArgs.Importance.ShouldBe(MessageImportance.Normal);
            desArgs.Timestamp.ShouldBe(args.Timestamp);
            desArgs.ExtendedType.ShouldBe(args.ExtendedType);

            if (withOptionalData)
            {
                desArgs.BuildEventContext.ShouldBe(args.BuildEventContext);
                desArgs.ExtendedData.ShouldBe(args.ExtendedData);
                TranslationHelpers.ToString(desArgs.ExtendedMetadata).ShouldBe(TranslationHelpers.ToString(args.ExtendedMetadata));
            }
            else
            {
                desArgs.BuildEventContext.ShouldBe(BuildEventContext.Invalid);
            }
        }

        [Fact]
        public void RoundtripResponseFileUsedEventArgs()
        {
            var args = new ResponseFileUsedEventArgs("MSBuild.rsp");
            Roundtrip(args,
                e => e.ResponseFilePath);
        }


        [Fact]
        public void RoundtripCriticalBuildMessageEventArgs()
        {
            var args = new CriticalBuildMessageEventArgs(
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message",
                "Help",
                "SenderName",
                DateTime.Parse("12/12/2015 06:11:56 PM"));

            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RoundtripExtendedCriticalBuildMessageEventArgs(bool withOptionalData)
        {
            var args = new ExtendedCriticalBuildMessageEventArgs(
                "extCrit",
                "Subcategory",
                "Code",
                "File",
                1,
                2,
                3,
                4,
                "Message",
                "Help",
                "SenderName",
                DateTime.Parse("12/12/2015 06:11:56 PM"),
                withOptionalData ? new object[] { "argument0" } : null)
            {
                ExtendedData = withOptionalData ? /*lang=json*/ "{'long-json':'mostly-strings'}" : null,
                ExtendedMetadata = withOptionalData ? new Dictionary<string, string> { { "m1", "v1" }, { "m2", "v2" } } : null,
                BuildEventContext = withOptionalData ? new BuildEventContext(1, 2, 3, 4, 5, 6, 7) : null,
            };


            Roundtrip(args,
                e => e.Code,
                e => e.ColumnNumber.ToString(),
                e => e.EndColumnNumber.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory,
                e => e.ExtendedType,
                e => TranslationHelpers.ToString(e.ExtendedMetadata),
                e => e.ExtendedData,
                e => string.Join(", ", e.RawArguments ?? Array.Empty<object>()));
        }

        [Fact]
        public void RoundtripTaskCommandLineEventArgs()
        {
            var args = new TaskCommandLineEventArgs(
                "/bl /noconlog /v:diag",
                "Csc",
                MessageImportance.Low,
                DateTime.Parse("12/12/2015 06:11:56 PM"));

            Roundtrip(args,
                e => e.CommandLine,
                e => e.TaskName,
                e => e.Importance.ToString(),
                e => e.EndLineNumber.ToString(),
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.Subcategory);
        }

        [Fact]
        public void RoundtripTaskParameterEventArgs()
        {
            var items = new ITaskItem[]
            {
                new TaskItemData("ItemSpec1", null),
                new TaskItemData("ItemSpec2", Enumerable.Range(1,3).ToDictionary(i => i.ToString(), i => i.ToString() + "value"))
            };
            var args = new TaskParameterEventArgs(TaskParameterMessageKind.TaskOutput, "ParameterName1", "PropertyName1", "ItemName1", items, true, DateTime.MinValue);
            args.LineNumber = 265;
            args.ColumnNumber = 6;

            Roundtrip(args,
                e => e.Kind.ToString(),
                e => e.ParameterName,
                e => e.PropertyName,
                e => e.ItemType,
                e => e.LogItemMetadata.ToString(),
                e => e.LineNumber.ToString(),
                e => e.ColumnNumber.ToString(),
                e => TranslationHelpers.GetItemsString(e.Items));
        }

        [Fact]
        public void AbsolutePathTaskParameterTextUsesOriginalValue()
        {
            var basePath = new AbsolutePath(Path.GetFullPath("."));
            var path = new AbsolutePath("input.txt", basePath);

            ItemGroupLoggingHelper.GetStringFromParameterValue(path).ShouldBe("input.txt");
        }

        [Fact]
        public void TaskParameterEventForwardingPreservesAbsolutePathOriginalValue()
        {
            TaskParameterEventArgs args = CreateAbsolutePathTaskParameterEventArgs();
            var memoryStream = new MemoryStream();
            using (var binaryWriter = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
            {
                args.WriteToStream(binaryWriter);
            }

            memoryStream.Position = 0;
#pragma warning disable SYSLIB0050 // Required to exercise the legacy event forwarding deserializer.
            var forwardedArgs = (TaskParameterEventArgs)FormatterServices.GetUninitializedObject(typeof(TaskParameterEventArgs));
#pragma warning restore SYSLIB0050
            using (var binaryReader = new BinaryReader(memoryStream, Encoding.UTF8, leaveOpen: true))
            {
                forwardedArgs.CreateFromStream(binaryReader, version: 0);
            }

            forwardedArgs.Items.Count.ShouldBe(1);
            ((ITaskItem)forwardedArgs.Items[0]).ItemSpec.ShouldBe("input.txt");
        }

        [Fact]
        public void BinaryLogSerializationPreservesAbsolutePathOriginalValue()
        {
            TaskParameterEventArgs args = CreateAbsolutePathTaskParameterEventArgs();
            var memoryStream = new MemoryStream();
            using (var binaryWriter = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
            {
                new BuildEventArgsWriter(binaryWriter).Write(args);
            }

            memoryStream.Position = 0;
            using var reader = new BinaryReader(memoryStream, Encoding.UTF8, leaveOpen: true);
            using var eventArgsReader = new BuildEventArgsReader(reader, BinaryLogger.FileFormatVersion);
            var replayedArgs = (TaskParameterEventArgs)eventArgsReader.Read();

            replayedArgs.Items.Count.ShouldBe(1);
            ((ITaskItem)replayedArgs.Items[0]).ItemSpec.ShouldBe("input.txt");
            replayedArgs.Message.ShouldContain("input.txt");
            replayedArgs.Message.ShouldNotContain(Path.GetFullPath("input.txt"));
        }

        [Fact]
        public void BinaryLogSerializationWritesEmptyItemSpecForDefaultAbsolutePath()
        {
            var args = new TaskParameterEventArgs(
                TaskParameterMessageKind.TaskInput,
                "File",
                propertyName: null,
                "File",
                new object[] { default(AbsolutePath) },
                logItemMetadata: false,
                DateTime.MinValue);
            var memoryStream = new MemoryStream();
            using (var binaryWriter = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
            {
                new BuildEventArgsWriter(binaryWriter).Write(args);
            }

            memoryStream.Position = 0;
            using var reader = new BinaryReader(memoryStream, Encoding.UTF8, leaveOpen: true);
            using var eventArgsReader = new BuildEventArgsReader(reader, BinaryLogger.FileFormatVersion);
            var replayedArgs = (TaskParameterEventArgs)eventArgsReader.Read();

            replayedArgs.Items.Count.ShouldBe(1);
            ((ITaskItem)replayedArgs.Items[0]).ItemSpec.ShouldBe(string.Empty);
        }

        private static TaskParameterEventArgs CreateAbsolutePathTaskParameterEventArgs()
        {
            var basePath = new AbsolutePath(Path.GetFullPath("."));
            return new TaskParameterEventArgs(
                TaskParameterMessageKind.TaskInput,
                "File",
                propertyName: null,
                "File",
                new object[] { new AbsolutePath("input.txt", basePath) },
                logItemMetadata: false,
                DateTime.MinValue);
        }

        [Fact]
        public void LargeStringReferenceCachePreservesSerializedBytesForDistinctEqualStrings()
        {
            string value = new('x', 84_210);
            byte[] shared = SerializeLargeStringMessages([value, value, value]);
            byte[] distinct = SerializeLargeStringMessages(
                [new string(value.ToCharArray()), new string(value.ToCharArray()), new string(value.ToCharArray())]);

            shared.ShouldBe(distinct);
        }

        [Fact]
        public void LargeStringReferenceCacheEvictionPreservesEveryMessage()
        {
            string[] values = new string[32];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = new string((char)('a' + i), 8_192);
            }

            byte[] bytes = SerializeLargeStringMessages([.. values, .. values]);
            using var stream = new MemoryStream(bytes);
            using var binaryReader = new BinaryReader(stream);
            using var reader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (string value in values)
                {
                    reader.Read().ShouldBeOfType<BuildMessageEventArgs>().Message.ShouldBe(value);
                }
            }
            reader.Read().ShouldBeNull();
        }

        [Fact]
        public void LargeStringReferenceCacheHasABoundedRetentionBudget()
        {
            using var stream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(stream);
            var writer = new BuildEventArgsWriter(binaryWriter);
            string eligible = new('e', 131_072);
            string oversized = new('o', 131_073);
            writer.Write(LargeStringMessage(eligible));
            writer.Write(LargeStringMessage(oversized));

            var cache = (Array)typeof(BuildEventArgsWriter)
                .GetField("largeStringReferenceCache", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(writer);
            cache.Length.ShouldBe(4);
            bool foundEligible = false;
            int retainedCharacters = 0;
            foreach (object entry in cache)
            {
                string text = (string)entry.GetType()
                    .GetField("Text", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(entry);
                if (text is not null)
                {
                    text.Length.ShouldBeLessThanOrEqualTo(131_072);
                    ReferenceEquals(text, oversized).ShouldBeFalse();
                    foundEligible |= ReferenceEquals(text, eligible);
                    retainedCharacters += text.Length;
                }
            }
            foundEligible.ShouldBeTrue();
            retainedCharacters.ShouldBeLessThanOrEqualTo(4 * 131_072);
        }

        private static byte[] SerializeLargeStringMessages(string[] values)
        {
            using var stream = new MemoryStream();
            using (var binaryWriter = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                var writer = new BuildEventArgsWriter(binaryWriter);
                foreach (string value in values)
                {
                    writer.Write(LargeStringMessage(value));
                }
                binaryWriter.Write((byte)BinaryLogRecordKind.EndOfFile);
            }
            return stream.ToArray();
        }

        private static BuildMessageEventArgs LargeStringMessage(string value)
            => new(value, null, "cache-test", MessageImportance.Low, DateTime.MinValue);

        [Fact]
        public void TaskParameterSerializationReusesSharedBackingMetadata()
        {
            ImmutableDictionary<string, string> metadata = ImmutableDictionaryExtensions.EmptyMetadata
                .Add("Metadata", "value%253b");
            var first = new UtilitiesTaskItem("ItemSpec1");
            var second = new UtilitiesTaskItem("ItemSpec2");
            ((IMetadataContainer)first).ImportMetadata(metadata);
            ((IMetadataContainer)second).ImportMetadata(metadata);
            var args = new TaskParameterEventArgs(
                TaskParameterMessageKind.TaskOutput,
                "ParameterName",
                "PropertyName",
                "ItemName",
                new ITaskItem[] { first, second },
                logItemMetadata: true,
                DateTime.MinValue);
            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            var writer = new BuildEventArgsWriter(binaryWriter);

            writer.Write(args);

#if DEBUG
            writer.MetadataReferenceCacheHits.ShouldBe(1);
#endif
            Roundtrip(
                args,
                e => string.Join(
                    ";",
                    e.Items.Cast<ITaskItem>().Select(item => $"{item.ItemSpec}:{item.GetMetadata("Metadata")}")));
        }

        [Fact]
        public void TaskParameterSerializationCachesEmptyMetadataAndFallsBackForTaskItemData()
        {
            var first = new UtilitiesTaskItem("ItemSpec1");
            var second = new UtilitiesTaskItem("ItemSpec2");
            var taskItemData = new TaskItemData(
                "ItemSpec3",
                new Dictionary<string, string>
                {
                    ["Metadata"] = "value%253b",
                });
            var args = new TaskParameterEventArgs(
                TaskParameterMessageKind.TaskOutput,
                "ParameterName",
                "PropertyName",
                "ItemName",
                new ITaskItem[] { first, second, taskItemData },
                logItemMetadata: true,
                DateTime.MinValue);
            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            var writer = new BuildEventArgsWriter(binaryWriter);

            writer.Write(args);

#if DEBUG
            writer.MetadataReferenceCacheHits.ShouldBe(0);
#endif
            Roundtrip(
                args,
                e => string.Join(
                    ";",
                    e.Items.Cast<ITaskItem>().Select(item => $"{item.ItemSpec}:{item.GetMetadata("Metadata")}")));
        }

        [Fact]
        public void TaskParameterSerializationReusesItemDefinitionMetadata()
        {
            var project = new Project();
            var definition = new ProjectItemDefinition(project, "MyItem");
            definition.SetMetadataValue("Metadata", "value%253b");
            var itemDefinitions = new List<ProjectItemDefinitionInstance>
            {
                new ProjectItemDefinitionInstance(definition),
            };
            var first = new EngineTaskItem(
                "ItemSpec1",
                "ItemSpec1",
                directMetadata: null,
                itemDefinitions,
                projectDirectory: null,
                immutable: false,
                definingFileEscaped: "project.proj");
            var second = new EngineTaskItem(
                "ItemSpec2",
                "ItemSpec2",
                directMetadata: null,
                itemDefinitions,
                projectDirectory: null,
                immutable: false,
                definingFileEscaped: "project.proj");
            var args = new TaskParameterEventArgs(
                TaskParameterMessageKind.TaskOutput,
                "ParameterName",
                "PropertyName",
                "ItemName",
                new ITaskItem[] { first, second },
                logItemMetadata: true,
                DateTime.MinValue);
            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            var writer = new BuildEventArgsWriter(binaryWriter);

            writer.Write(args);

#if DEBUG
            writer.MetadataReferenceCacheHits.ShouldBe(1);
#endif
            Roundtrip(
                args,
                e => string.Join(
                    ";",
                    e.Items.Cast<ITaskItem>().Select(item => $"{item.ItemSpec}:{item.GetMetadata("Metadata")}")));
        }

        [Fact]
        public void TaskParameterBackingMetadataFastPathPreservesSerializedBytes()
        {
            ImmutableDictionary<string, string> backingMetadata = ImmutableDictionaryExtensions.EmptyMetadata
                .Add("Metadata", "value%253b");
            var optimizedFirst = new UtilitiesTaskItem("ItemSpec1");
            var optimizedSecond = new UtilitiesTaskItem("ItemSpec2");
            ((IMetadataContainer)optimizedFirst).ImportMetadata(backingMetadata);
            ((IMetadataContainer)optimizedSecond).ImportMetadata(backingMetadata);

            byte[] optimizedBytes = SerializeTaskParameter([optimizedFirst, optimizedSecond]);
            byte[] fallbackBytes = SerializeTaskParameter(
                [
                    new FallbackTaskItem("ItemSpec1", "Metadata", "value%3b"),
                    new FallbackTaskItem("ItemSpec2", "Metadata", "value%3b"),
                ]);

            optimizedBytes.ShouldBe(fallbackBytes);

            static byte[] SerializeTaskParameter(ITaskItem[] items)
            {
                var args = new TaskParameterEventArgs(
                    TaskParameterMessageKind.TaskOutput,
                    "ParameterName",
                    "PropertyName",
                    "ItemName",
                    items,
                    logItemMetadata: true,
                    DateTime.MinValue);
                var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    new BuildEventArgsWriter(writer).Write(args);
                }
                return stream.ToArray();
            }
        }

        [Fact]
        public void TaskParameterMetadataReferenceCacheBoundsRetentionAndPreservesSerializedBytes()
        {
            const int setMask = BuildEventArgsWriter.MetadataReferenceCacheSetCount - 1;

            // 1. True 2-way LRU behavior within a single persistent set (A, B, A, C, A, B -> hits: 0, 0, 1, 1, 2, 2).
            var (lruA, lruB, lruC) = FindCollidingTriple();

            var itemA = CreateUtilitiesTaskItem("ItemA", lruA);
            var itemB = CreateUtilitiesTaskItem("ItemB", lruB);
            var itemC = CreateUtilitiesTaskItem("ItemC", lruC);
            var fallbackA = new FallbackTaskItem("ItemA", "Metadata", lruA["Metadata"]);
            var fallbackB = new FallbackTaskItem("ItemB", "Metadata", lruB["Metadata"]);
            var fallbackC = new FallbackTaskItem("ItemC", "Metadata", lruC["Metadata"]);

            var lruOptimized = SerializeEvents([[itemA], [itemB], [itemA], [itemC], [itemA], [itemB]]);
            byte[] lruFallbackBytes = SerializeEvents([[fallbackA], [fallbackB], [fallbackA], [fallbackC], [fallbackA], [fallbackB]]).Bytes;

            lruOptimized.Bytes.ShouldBe(lruFallbackBytes);
#if DEBUG
            lruOptimized.Hits.ShouldBe([0, 0, 1, 1, 2, 2]);
#endif

            // 2. Bounded capacity & eviction across separate events.
            int capacity = BuildEventArgsWriter.MetadataReferenceCacheSetCount * 2;
            int distinctCount = capacity + 64;
            var forwardOptimized = new ITaskItem[distinctCount];
            var reverseOptimized = new ITaskItem[distinctCount];
            var forwardFallback = new ITaskItem[distinctCount];
            var reverseFallback = new ITaskItem[distinctCount];

            for (int i = 0; i < distinctCount; i++)
            {
                string value = $"value{i}";
                ImmutableDictionary<string, string> backingMetadata = ImmutableDictionaryExtensions.EmptyMetadata.Add("Metadata", value);
                var item = CreateUtilitiesTaskItem($"ItemSpec{i}", backingMetadata);
                var fallback = new FallbackTaskItem($"ItemSpec{i}", "Metadata", value);

                forwardOptimized[i] = item;
                forwardFallback[i] = fallback;
                reverseOptimized[distinctCount - 1 - i] = item;
                reverseFallback[distinctCount - 1 - i] = fallback;
            }

            var evictionOptimized = SerializeEvents([forwardOptimized, reverseOptimized]);
            byte[] evictionFallbackBytes = SerializeEvents([forwardFallback, reverseFallback]).Bytes;

            evictionOptimized.Bytes.ShouldBe(evictionFallbackBytes);
#if DEBUG
            evictionOptimized.Hits[0].ShouldBe(0);
            evictionOptimized.Hits[1].ShouldBeInRange(1, capacity);
#endif

            // 3. Oversized count & length reuse transiently within a list without persistent cross-event retention.
            ImmutableDictionary<string, string>.Builder oversizedCountBuilder = ImmutableDictionaryExtensions.EmptyMetadata.ToBuilder();
            for (int i = 0; i <= BuildEventArgsWriter.MaxCachedMetadataCount; i++)
            {
                oversizedCountBuilder.Add($"K{i}", "v");
            }

            ImmutableDictionary<string, string> oversizedCountMetadata = oversizedCountBuilder.ToImmutable();
            var oversizedCountItem = CreateUtilitiesTaskItem("OversizedCount", oversizedCountMetadata);
            var oversizedCountFallback = new FallbackTaskItem("OversizedCount", oversizedCountMetadata.ToDictionary(kvp => kvp.Key, kvp => kvp.Value));

            ImmutableDictionary<string, string> oversizedLengthMetadata = ImmutableDictionaryExtensions.EmptyMetadata
                .Add("K", new string('x', BuildEventArgsWriter.MaxCachedMetadataLength));
            var oversizedLengthItem = CreateUtilitiesTaskItem("OversizedLength", oversizedLengthMetadata);
            var oversizedLengthFallback = new FallbackTaskItem("OversizedLength", "K", oversizedLengthMetadata["K"]);

            var oversizedOptimized = SerializeEvents(
                [
                    [oversizedCountItem, oversizedLengthItem, oversizedCountItem, oversizedLengthItem],
                    [oversizedCountItem],
                    [oversizedLengthItem],
                ]);
            byte[] oversizedFallbackBytes = SerializeEvents(
                [
                    [oversizedCountFallback, oversizedLengthFallback, oversizedCountFallback, oversizedLengthFallback],
                    [oversizedCountFallback],
                    [oversizedLengthFallback],
                ]).Bytes;

            oversizedOptimized.Bytes.ShouldBe(oversizedFallbackBytes);
#if DEBUG
            oversizedOptimized.Hits.ShouldBe([2, 2, 2]);
#endif

            static UtilitiesTaskItem CreateUtilitiesTaskItem(string itemSpec, ImmutableDictionary<string, string> metadata)
            {
                var item = new UtilitiesTaskItem(itemSpec);
                ((IMetadataContainer)item).ImportMetadata(metadata);
                return item;
            }

            static (ImmutableDictionary<string, string> A, ImmutableDictionary<string, string> B, ImmutableDictionary<string, string> C) FindCollidingTriple()
            {
                var first = new ImmutableDictionary<string, string>[BuildEventArgsWriter.MetadataReferenceCacheSetCount];
                var second = new ImmutableDictionary<string, string>[BuildEventArgsWriter.MetadataReferenceCacheSetCount];
                for (int i = 0; i <= BuildEventArgsWriter.MetadataReferenceCacheSetCount * 2; i++)
                {
                    ImmutableDictionary<string, string> candidate = ImmutableDictionaryExtensions.EmptyMetadata.Add("Metadata", $"lru{i}");
                    int setIndex = RuntimeHelpers.GetHashCode(candidate) & setMask;
                    if (first[setIndex] == null)
                    {
                        first[setIndex] = candidate;
                    }
                    else if (second[setIndex] == null)
                    {
                        second[setIndex] = candidate;
                    }
                    else
                    {
                        return (first[setIndex], second[setIndex], candidate);
                    }
                }

                throw new InvalidOperationException("Pigeonhole bound exceeded.");
            }

            static (byte[] Bytes, int[] Hits) SerializeEvents(ITaskItem[][] eventItems)
            {
                int[] hitsAfterEachEvent = new int[eventItems.Length];
                using var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    var eventWriter = new BuildEventArgsWriter(writer);
                    for (int i = 0; i < eventItems.Length; i++)
                    {
                        var args = new TaskParameterEventArgs(
                            TaskParameterMessageKind.TaskOutput,
                            "ParameterName",
                            "PropertyName",
                            "ItemName",
                            eventItems[i],
                            logItemMetadata: true,
                            DateTime.MinValue);
                        eventWriter.Write(args);
#if DEBUG
                        hitsAfterEachEvent[i] = eventWriter.MetadataReferenceCacheHits;
#endif
                    }
                }

                return (stream.ToArray(), hitsAfterEachEvent);
            }
        }

        [Fact]
        public void BinaryLoggerShutdownClearsMetadataReferenceCache()
        {
            ImmutableDictionary<string, string> metadata = ImmutableDictionaryExtensions.EmptyMetadata.Add("Metadata", "value");
            var item = new UtilitiesTaskItem("ItemSpec1");
            ((IMetadataContainer)item).ImportMetadata(metadata);
            var args = new TaskParameterEventArgs(
                TaskParameterMessageKind.TaskOutput,
                "ParameterName",
                "PropertyName",
                "ItemName",
                new ITaskItem[] { item },
                logItemMetadata: true,
                DateTime.MinValue);

            var dispatcher = new EventArgsDispatcher();
            var logger = new BinaryLogger { Parameters = "LogFile=shutdown-cache.binlog;ProjectImports=None;OmitInitialInfo" };
            using var stream = new MemoryStream();
            logger.Initialize(dispatcher, stream);
            try
            {
                dispatcher.Dispatch(args);

                var writer = (BuildEventArgsWriter)typeof(BinaryLogger)
                    .GetField("eventArgsWriter", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(logger);
                var cache = (Array)typeof(BuildEventArgsWriter)
                    .GetField("metadataReferenceCache", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(writer);
                Type setType = cache.GetType().GetElementType();
                FieldInfo metadata0Field = setType.GetField("metadata0", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo metadata1Field = setType.GetField("metadata1", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo recordId0Field = setType.GetField("recordId0", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo recordId1Field = setType.GetField("recordId1", BindingFlags.Instance | BindingFlags.NonPublic);

                int slot = RuntimeHelpers.GetHashCode(metadata) & (BuildEventArgsWriter.MetadataReferenceCacheSetCount - 1);
                object populatedSet = cache.GetValue(slot);
                ReferenceEquals(metadata0Field.GetValue(populatedSet), metadata).ShouldBeTrue();

                logger.Shutdown();

                foreach (object set in cache)
                {
                    metadata0Field.GetValue(set).ShouldBeNull();
                    metadata1Field.GetValue(set).ShouldBeNull();
                    ((int)recordId0Field.GetValue(set)).ShouldBe(0);
                    ((int)recordId1Field.GetValue(set)).ShouldBe(0);
                }
            }
            finally
            {
                logger.Shutdown();
            }
        }

        [Fact]
        public void TaskParameterTaskItemDataDirectPathPreservesSerializedBytes()
        {
            var metadata = new Dictionary<string, string>
            {
                ["First"] = "value",
                ["Second"] = string.Empty,
                ["Escaped"] = "value%3b",
            };
            var differentMetadata = new Dictionary<string, string>(metadata)
            {
                ["First"] = "different",
            };
            byte[] directBytes = SerializeTaskParameter(
                [
                    new TaskItemData("ItemSpec1", new Dictionary<string, string>(metadata)),
                    new TaskItemData("ItemSpec2", new Dictionary<string, string>(metadata)),
                    new TaskItemData("ItemSpec3", differentMetadata),
                    new TaskItemData("ItemSpec4", metadata: null),
                ]);
            byte[] fallbackBytes = SerializeTaskParameter(
                [
                    new FallbackTaskItem("ItemSpec1", new Dictionary<string, string>(metadata)),
                    new FallbackTaskItem("ItemSpec2", new Dictionary<string, string>(metadata)),
                    new FallbackTaskItem("ItemSpec3", new Dictionary<string, string>(differentMetadata)),
                    new FallbackTaskItem("ItemSpec4", new Dictionary<string, string>()),
                ]);

            directBytes.ShouldBe(fallbackBytes);

            using var stream = new MemoryStream(directBytes);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            using var eventArgsReader = new BuildEventArgsReader(reader, BinaryLogger.FileFormatVersion);
            var replayedArgs = (TaskParameterEventArgs)eventArgsReader.Read();
            replayedArgs.Items.Count.ShouldBe(4);
            ((ITaskItem)replayedArgs.Items[0]).GetMetadata("First").ShouldBe("value");
            ((ITaskItem)replayedArgs.Items[1]).GetMetadata("First").ShouldBe("value");
            ((ITaskItem)replayedArgs.Items[2]).GetMetadata("First").ShouldBe("different");
            ((ITaskItem)replayedArgs.Items[0]).GetMetadata("Escaped").ShouldBe("value%3b");
            ((ITaskItem)replayedArgs.Items[1]).GetMetadata("Second").ShouldBe(string.Empty);
            ((ITaskItem)replayedArgs.Items[2]).GetMetadata("Escaped").ShouldBe("value%3b");
            ((ITaskItem)replayedArgs.Items[3]).MetadataCount.ShouldBe(0);
            stream.Position.ShouldBe(stream.Length);

            static byte[] SerializeTaskParameter(ITaskItem[] items)
            {
                var args = new TaskParameterEventArgs(
                    TaskParameterMessageKind.TaskOutput,
                    "ParameterName",
                    "PropertyName",
                    "ItemName",
                    items,
                    logItemMetadata: true,
                    DateTime.MinValue);
                var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    new BuildEventArgsWriter(writer).Write(args);
                }

                return stream.ToArray();
            }
        }

        [Fact]
        public void RoundtripAssemblyResolutionSearchTraceEventArgs()
        {
            var args = CreateAssemblyResolutionSearchEvent();
            args.ProjectFile = "project.proj";

            Roundtrip(
                args,
                e => e.RequestedAssemblyName,
                e => e.TargetProcessorArchitecture,
                e => e.Importance.ToString(),
                e => e.ProjectFile,
                e => e.Message,
                e => string.Join("|", e.SearchAttempts.Select(
                    attempt => $"{attempt.SearchPath};{attempt.ParentAssembly};{attempt.FileNameAttempted};{attempt.AssemblyName};{attempt.Result};{attempt.ProcessorArchitecture};{attempt.IsAssemblyFoldersExSearch}")));
        }

        [Theory]
        [InlineData(BinaryLogRecordKind.AssemblyResolutionSearchTrace, true)]
        [InlineData(BinaryLogRecordKind.AssemblyResolutionSearchTrace, false)]
        [InlineData(BinaryLogRecordKind.AssemblyConflictDependencyDetails, true)]
        [InlineData(BinaryLogRecordKind.AssemblyConflictDependencyDetails, false)]
        [InlineData(BinaryLogRecordKind.AssemblyConflictWarning, true)]
        [InlineData(BinaryLogRecordKind.AssemblyConflictWarning, false)]
        public void Replay_EventFilter_HandlesAssemblyResolutionDiagnostics(BinaryLogRecordKind recordKind, bool acceptEvent)
        {
            BuildEventArgs original = recordKind switch
            {
                BinaryLogRecordKind.AssemblyResolutionSearchTrace => CreateAssemblyResolutionSearchEvent(),
                BinaryLogRecordKind.AssemblyConflictDependencyDetails => CreateAssemblyConflictDependencyDetailsEvent(),
                BinaryLogRecordKind.AssemblyConflictWarning => CreateAssemblyConflictWarningEvent(),
                _ => throw new ArgumentOutOfRangeException(nameof(recordKind))
            };
            original.BuildEventContext = new BuildEventContext(1, 2, 3, 4);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            var eventWriter = new BuildEventArgsWriter(writer);
            eventWriter.Write(original);
            eventWriter.Write(new BuildFinishedEventArgs("finished", null, succeeded: true));
            writer.Write((byte)BinaryLogRecordKind.EndOfFile);
            writer.Flush();
            stream.Position = 0;

            using var binaryReader = new BinaryReader(stream);
            using var reader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
            List<BinaryLogEventMetadata> metadataSeen = [];
            BinaryLogEventFilter filter = metadata =>
            {
                metadataSeen.Add(metadata);
                return metadata.RecordKind != recordKind || acceptEvent;
            };

            BuildEventArgs result = reader.Read(filter);
            if (acceptEvent)
            {
                result.GetType().ShouldBe(original.GetType());
                result.Message.ShouldBe(original.Message);
                result.Timestamp.ShouldBe(original.Timestamp);
                result.BuildEventContext.ProjectContextId.ShouldBe(3);
                result = reader.Read(filter);
            }

            result.ShouldBeOfType<BuildFinishedEventArgs>().Succeeded.ShouldBeTrue();
            reader.Read(filter).ShouldBeNull();
            metadataSeen.Select(metadata => metadata.RecordKind).ShouldBe([recordKind, BinaryLogRecordKind.BuildFinished]);
            metadataSeen[0].BuildEventContext.ProjectContextId.ShouldBe(3);
        }

        private static AssemblyResolutionSearchTraceEventArgs CreateAssemblyResolutionSearchEvent()
            => new(
                "Requested, Version=1.0.0.0",
                "MSIL",
                [
                    new AssemblyResolutionSearchAttempt(
                        "first.dll",
                        "first-path",
                        parentAssembly: null,
                        assemblyName: null,
                        AssemblyResolutionSearchResult.FileNotFound,
                        processorArchitecture: null,
                        logAssemblyFoldersEx: true),
                    new AssemblyResolutionSearchAttempt(
                        "second.dll",
                        "second-path",
                        "parent.dll",
                        "Found, Version=2.0.0.0",
                        AssemblyResolutionSearchResult.FusionNamesDidNotMatch,
                        processorArchitecture: null,
                        logAssemblyFoldersEx: false),
                    new AssemblyResolutionSearchAttempt(
                        "third.dll",
                        "second-path",
                        "parent.dll",
                        "Requested, Version=1.0.0.0",
                        AssemblyResolutionSearchResult.ProcessorArchitectureDoesNotMatch,
                        "AMD64",
                        logAssemblyFoldersEx: false),
                ],
                "ResolveAssemblyReference",
                MessageImportance.Low,
                DateTime.UtcNow)
            {
                ProjectFile = @"C:\foo\search.proj",
            };

        [Fact]
        public void RoundtripAssemblyConflictDependencyDetailsMessageEventArgs()
        {
            var args = CreateAssemblyConflictDependencyDetailsEvent();

            Roundtrip(
                args,
                e => e.Importance.ToString(),
                e => e.ProjectFile,
                e => e.Message,
                e => DescribeConflictReferenceDetails(e.Victor),
                e => DescribeConflictReferenceDetails(e.Victim));
        }

        [Fact]
        public void RoundtripAssemblyConflictWarningEventArgs()
        {
            var args = CreateAssemblyConflictWarningEvent();

            Roundtrip(
                args,
                e => e.Code,
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.ColumnNumber.ToString(),
                e => e.HelpKeyword,
                e => e.ProjectFile,
                e => e.SimpleAssemblyName,
                e => e.LossReason.ToString(),
                e => e.Message,
                e => DescribeConflictReferenceDetails(e.Victor),
                e => DescribeConflictReferenceDetails(e.Victim));
        }

        [Fact]
        public void AssemblyConflictMessagesAreFormattedLazily()
        {
            AssemblyConflictDependencyDetailsMessageEventArgs details = CreateAssemblyConflictDependencyDetailsEvent();
            AssemblyConflictWarningEventArgs warning = CreateAssemblyConflictWarningEvent();

            details.IsMessageMaterialized.ShouldBeFalse();
            warning.IsMessageMaterialized.ShouldBeFalse();

            details.Message.ShouldNotBeNullOrEmpty();
            warning.Message.ShouldNotBeNullOrEmpty();

            details.IsMessageMaterialized.ShouldBeTrue();
            warning.IsMessageMaterialized.ShouldBeTrue();
        }

        [Fact]
        public void AssemblyConflictMessagesAreInvariant()
        {
            CultureInfo originalCulture = CultureInfo.CurrentCulture;
            CultureInfo originalUICulture = CultureInfo.CurrentUICulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");

                CreateAssemblyConflictDependencyDetailsEvent().Message.ShouldStartWith("    References which depend on");
                CreateAssemblyConflictWarningEvent().Message.ShouldStartWith("Found conflicts between different versions");
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
                CultureInfo.CurrentUICulture = originalUICulture;
            }
        }

        [Fact]
        public void AssemblyConflictMessagesCanBeFormattedAndCachedForAnotherCulture()
        {
            CultureInfo culture = CultureInfo.GetCultureInfo("fr-FR");
            AssemblyConflictDependencyDetailsMessageEventArgs details = CreateAssemblyConflictDependencyDetailsEvent();
            AssemblyConflictWarningEventArgs warning = CreateAssemblyConflictWarningEvent();

            string localizedDetails = details.FormatMessage(culture);
            string localizedWarning = warning.FormatMessage(culture);

            localizedDetails.ShouldStartWith("    Références qui dépendent de");
            localizedWarning.ShouldStartWith("détection de conflits");
            details.FormatMessage(culture).ShouldBeSameAs(localizedDetails);
            warning.FormatMessage(culture).ShouldBeSameAs(localizedWarning);
            details.IsMessageMaterialized.ShouldBeFalse();
            warning.IsMessageMaterialized.ShouldBeFalse();
        }

        /// <summary>
        /// Verifies a binary-log round trip for a large structured conflict event.
        /// The event contains many dependees and source items without one large preformatted string.
        /// </summary>
        [Fact]
        public void RoundtripAssemblyConflictWarningEventArgsWithManyDependees()
        {
            const int dependeeCount = 250;
            const int sourceItemsPerDependee = 4;

            var dependees = new AssemblyConflictDependee[dependeeCount];
            for (int i = 0; i < dependeeCount; i++)
            {
                var sourceItemSpecs = new string[sourceItemsPerDependee];
                for (int j = 0; j < sourceItemsPerDependee; j++)
                {
                    sourceItemSpecs[j] = $"Item{i}_{j}.proj";
                }

                dependees[i] = new AssemblyConflictDependee($"/deps/Dependee{i}.dll", sourceItemSpecs);
            }

            var victim = new AssemblyConflictReferenceDetails(
                "D, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null",
                "/deps/D.dll",
                isPrimary: false,
                isResolved: true,
                unresolvedPrimaryItemSpec: null,
                primarySourceItemSpecs: [],
                dependees);

            var victor = new AssemblyConflictReferenceDetails(
                "D, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "/deps/v1/D.dll",
                isPrimary: true,
                isResolved: true,
                unresolvedPrimaryItemSpec: null,
                primarySourceItemSpecs: ["D"],
                dependees: []);

            var args = new AssemblyConflictWarningEventArgs(
                "D",
                AssemblyConflictLossReason.WasNotPrimary,
                victor,
                victim,
                "MSB3277",
                file: null,
                lineNumber: 0,
                columnNumber: 0,
                helpKeyword: null,
                "ResolveAssemblyReference",
                DateTime.UtcNow);

            Roundtrip(
                args,
                e => e.Message,
                e => e.Victor.PrimarySourceItemSpecs.Count.ToString(),
                e => e.Victor.Dependees.Count.ToString(),
                e => e.Victim.Dependees.Count.ToString(),
                e => DescribeConflictReferenceDetails(e.Victim));

            // Verify that the reconstructed message contains each dependee in the original order.
            args.Message.ShouldNotBeNull();
            for (int i = 0; i < dependeeCount; i++)
            {
                args.Message.ShouldContain($"Dependee{i}.dll");
            }
        }

        private static string DescribeConflictReferenceDetails(AssemblyConflictReferenceDetails details)
            => $"{details.FusionName};{details.FullPath};{details.IsPrimary};{details.IsResolved};{details.UnresolvedPrimaryItemSpec};"
                + $"[{string.Join(",", details.PrimarySourceItemSpecs)}];"
                + string.Join("|", details.Dependees.Select(d => $"{d.DependeeFullPath}=[{string.Join(",", d.SourceItemSpecs)}]"));

        private static AssemblyConflictDependencyDetailsMessageEventArgs CreateAssemblyConflictDependencyDetailsEvent()
        {
            var victor = new AssemblyConflictReferenceDetails(
                "D, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "/libs/v1/D.dll",
                isPrimary: true,
                isResolved: true,
                unresolvedPrimaryItemSpec: null,
                primarySourceItemSpecs: ["D"],
                dependees: []);

            var victim = new AssemblyConflictReferenceDetails(
                "D, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null",
                "/libs/v2/D.dll",
                isPrimary: false,
                isResolved: false,
                unresolvedPrimaryItemSpec: "D, Version=2.0.0.0",
                primarySourceItemSpecs: [],
                dependees: [new AssemblyConflictDependee("/libs/B.dll", ["B", "B2"])]);

            return new AssemblyConflictDependencyDetailsMessageEventArgs(
                victor,
                victim,
                "ResolveAssemblyReference",
                MessageImportance.Low,
                DateTime.UtcNow)
            {
                ProjectFile = @"C:\foo\details.proj",
            };
        }

        private static AssemblyConflictWarningEventArgs CreateAssemblyConflictWarningEvent()
        {
            var victor = new AssemblyConflictReferenceDetails(
                "D, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "/libs/v1/D.dll",
                isPrimary: true,
                isResolved: true,
                unresolvedPrimaryItemSpec: null,
                primarySourceItemSpecs: ["D"],
                dependees: []);

            var victim = new AssemblyConflictReferenceDetails(
                "D, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null",
                "/libs/v2/D.dll",
                isPrimary: false,
                isResolved: true,
                unresolvedPrimaryItemSpec: null,
                primarySourceItemSpecs: [],
                dependees: [new AssemblyConflictDependee("/libs/B.dll", ["B"])]);

            return new AssemblyConflictWarningEventArgs(
                "D",
                AssemblyConflictLossReason.WasNotPrimary,
                victor,
                victim,
                "MSB3277",
                @"C:\foo\bar.proj",
                42,
                7,
                "MSBuild.ResolveAssemblyReference.FoundConflicts",
                "ResolveAssemblyReference",
                DateTime.UtcNow)
            {
                ProjectFile = @"C:\foo\warning.proj",
            };
        }

        [Fact]
        public void RoundtripProjectEvaluationStartedEventArgs()
        {
            var projectFile = @"C:\foo\bar.proj";
            var args = new ProjectEvaluationStartedEventArgs(
                ResourceUtilities.GetResourceString("EvaluationStarted"),
                projectFile)
            {
                BuildEventContext = BuildEventContext.Invalid,
                ProjectFile = projectFile,
            };

            Roundtrip(args,
                e => e.Message,
                e => e.ProjectFile);
        }

        [Fact]
        public void RoundtripProjectEvaluationFinishedEventArgs()
        {
            var projectFile = @"C:\foo\bar.proj";
            var args = new ProjectEvaluationFinishedEventArgs(
                ResourceUtilities.GetResourceString("EvaluationFinished"),
                projectFile)
            {
                BuildEventContext = BuildEventContext.Invalid,
                ProjectFile = @"C:\foo\bar.proj",
                GlobalProperties = new Dictionary<string, string>() { { "GlobalKey", "GlobalValue" } },
                Properties = new List<DictionaryEntry>() { new DictionaryEntry("Key", "Value") },
                Items = new List<DictionaryEntry>() { new DictionaryEntry("Key", new MyTaskItem() { ItemSpec = "TestItemSpec" }) }
            };

            Roundtrip(args,
                e => e.Message,
                e => e.ProjectFile,
                e => TranslationHelpers.GetPropertiesString(e.GlobalProperties),
                e => TranslationHelpers.GetPropertiesString(e.Properties),
                e => TranslationHelpers.GetMultiItemsString(e.Items));
        }

        [Fact]
        public void EvaluationFilesCanBeCollectedWithoutSerializingTheEvent()
        {
            string projectFile = Path.GetFullPath(Path.Combine("evaluated", "source.proj"));
            var args = new ProjectEvaluationFinishedEventArgs("finished")
            {
                ProjectFile = projectFile,
                Items = new List<DictionaryEntry>
                {
                    new("Compile", new MyTaskItem { ItemSpec = "unrelated.txt" }),
                    new("EmbedInBinlog", new MyTaskItem { ItemSpec = "first.txt" }),
                    new("EmbedInBinlog", "second.txt"),
                    new("embedinbinlog", new MyTaskItem { ItemSpec = "third.txt" }),
                    new("EmbedInBinlog", new MyTaskItem { ItemSpec = "" }),
                    new("EmbedInBinlog", ""),
                },
            };
            using var writtenStream = new MemoryStream();
            using var writtenBinaryWriter = new BinaryWriter(writtenStream);
            var writer = new BuildEventArgsWriter(writtenBinaryWriter);
            List<string> writtenFiles = [];
            writer.EmbedFile += writtenFiles.Add;
            writer.Write(args);

            using var excludedStream = new MemoryStream();
            using var excludedBinaryWriter = new BinaryWriter(excludedStream);
            var excludedWriter = new BuildEventArgsWriter(excludedBinaryWriter);
            List<string> excludedFiles = [];
            excludedWriter.EmbedFile += excludedFiles.Add;
            excludedWriter.CheckForFilesToEmbed(args);

            writtenFiles.ShouldBe(new[]
            {
                Path.Combine(Path.GetDirectoryName(projectFile), "first.txt"),
                Path.Combine(Path.GetDirectoryName(projectFile), "second.txt"),
                Path.Combine(Path.GetDirectoryName(projectFile), "third.txt"),
            });
            excludedFiles.ShouldBe(writtenFiles);
            excludedStream.Length.ShouldBe(0);
        }

        /// <summary>
        /// Tests that items implementing IItemData (like ProjectItem) are properly serialized in binary logs.
        /// This regression test ensures that -getitem properly logs item values instead of type names.
        /// </summary>
        [Fact]
        public void RoundtripProjectEvaluationFinishedEventArgsWithIItemData()
        {
            var itemDataWithMetadata = new TestItemData(
                "TestItemSpec",
                new Dictionary<string, string> { { "MetadataKey", "MetadataValue" }, { "Another", "Data" } });
            var args = new ProjectEvaluationFinishedEventArgs(
                ResourceUtilities.GetResourceString("EvaluationFinished"),
                @"C:\foo\bar.proj")
            {
                BuildEventContext = BuildEventContext.Invalid,
                ProjectFile = @"C:\foo\bar.proj",
                GlobalProperties = new Dictionary<string, string>() { { "GlobalKey", "GlobalValue" } },
                Properties = new List<DictionaryEntry>() { new DictionaryEntry("Key", "Value") },
                Items = new List<DictionaryEntry>() { new DictionaryEntry("ItemType", itemDataWithMetadata) }
            };

            Roundtrip(args,
                e => e.Message,
                e => e.ProjectFile,
                e => TranslationHelpers.GetPropertiesString(e.GlobalProperties),
                e => TranslationHelpers.GetPropertiesString(e.Properties),
                e => TranslationHelpers.GetMultiItemsString(e.Items));
        }

        /// <summary>
        /// Test implementation of IItemData for testing serialization of non-ITaskItem items.
        /// This simulates how ProjectItem (which implements IItemData but not ITaskItem) is serialized.
        /// </summary>
        private sealed class TestItemData : IItemData
        {
            private readonly string _evaluatedInclude;
            private readonly Dictionary<string, string> _metadata;

            public TestItemData(string evaluatedInclude, Dictionary<string, string> metadata = null)
            {
                _evaluatedInclude = evaluatedInclude;
                _metadata = metadata ?? new Dictionary<string, string>();
            }

            /// <inheritdoc />
            public string EvaluatedInclude => _evaluatedInclude;

            /// <inheritdoc />
            public IEnumerable<KeyValuePair<string, string>> EnumerateMetadata() => _metadata;
        }

        private sealed class FallbackTaskItem : ITaskItem
        {
            private readonly Dictionary<string, string> _metadata;

            internal FallbackTaskItem(string itemSpec, string metadataName, string metadataValue)
            {
                ItemSpec = itemSpec;
                _metadata = new Dictionary<string, string>
                {
                    [metadataName] = metadataValue,
                };
            }

            internal FallbackTaskItem(string itemSpec, Dictionary<string, string> metadata)
            {
                ItemSpec = itemSpec;
                _metadata = metadata;
            }

            public string ItemSpec { get; set; }

            public ICollection MetadataNames => _metadata.Keys;

            public int MetadataCount => _metadata.Count;

            public string GetMetadata(string metadataName)
                => _metadata.TryGetValue(metadataName, out string value) ? value : string.Empty;

            public void SetMetadata(string metadataName, string metadataValue)
                => _metadata[metadataName] = metadataValue;

            public void RemoveMetadata(string metadataName)
                => _metadata.Remove(metadataName);

            public void CopyMetadataTo(ITaskItem destinationItem)
            {
                foreach (KeyValuePair<string, string> metadata in _metadata)
                {
                    destinationItem.SetMetadata(metadata.Key, metadata.Value);
                }
            }

            public IDictionary CloneCustomMetadata()
                => new Dictionary<string, string>(_metadata);
        }

        [Fact]
        public void RoundtripProjectEvaluationFinishedEventArgsWithProfileData()
        {
            var projectFile = @"C:\foo\bar.proj";
            var args = new ProjectEvaluationFinishedEventArgs(
                ResourceUtilities.GetResourceString("EvaluationFinished"),
                projectFile)
            {
                BuildEventContext = BuildEventContext.Invalid,
                ProjectFile = @"C:\foo\bar.proj",
                ProfilerResult = new ProfilerResult(new Dictionary<EvaluationLocation, ProfiledLocation>
                {
                    {
                        new EvaluationLocation(1, 0, EvaluationPass.InitialProperties, "desc1", "file1", 7, "element1", "description", EvaluationLocationKind.Condition),
                        new ProfiledLocation(TimeSpan.FromSeconds(1), TimeSpan.FromHours(2), 1)
                    },
                    {
                        new EvaluationLocation(0, null, EvaluationPass.LazyItems, "desc2", "file1", null, "element2", "description2", EvaluationLocationKind.Glob),
                        new ProfiledLocation(TimeSpan.FromSeconds(1), TimeSpan.FromHours(2), 2)
                    },
                    {
                        new EvaluationLocation(2, 0, EvaluationPass.Properties, "desc2", "file1", null, "element2", "description2", EvaluationLocationKind.Element),
                        new ProfiledLocation(TimeSpan.FromSeconds(1), TimeSpan.FromHours(2), 2)
                    }
                })
            };

            Roundtrip(args,
                e => e.Message,
                e => e.ProjectFile,
                e => ToString(e.ProfilerResult.Value.ProfiledLocations));
        }

        [Fact]
        public void RoundtripProjectImportedEventArgs()
        {
            var args = new ProjectImportedEventArgs(
                1,
                2,
                "Message")
            {
                BuildEventContext = BuildEventContext.Invalid,
                ImportedProjectFile = "foo.props",
                ProjectFile = "foo.csproj",
                UnexpandedProject = "$(Something)"
            };

            Roundtrip(args,
                e => e.ImportedProjectFile,
                e => e.UnexpandedProject,
                e => e.Importance.ToString(),
                e => e.LineNumber.ToString(),
                e => e.ColumnNumber.ToString(),
                e => e.LineNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile);
        }

        [Fact]
        public void RoundtripTargetSkippedEventArgs()
        {
            var args = new TargetSkippedEventArgs(
                "Target \"target\" skipped. Previously built unsuccessfully.")
            {
                BuildEventContext = BuildEventContext.Invalid,
                ProjectFile = "foo.csproj",
                TargetName = "target",
                ParentTarget = "bar",
                BuildReason = TargetBuiltReason.DependsOn,
                SkipReason = TargetSkipReason.PreviouslyBuiltSuccessfully,
                Condition = "$(condition) == true",
                EvaluatedCondition = "true == true",
                OriginalBuildEventContext = new BuildEventContext(1, 2, 3, 4, 5, 6, 7),
                OriginallySucceeded = false,
                TargetFile = "foo.csproj"
            };

            Roundtrip(args,
                e => e.BuildEventContext.ToString(),
                e => e.ParentTarget,
                e => e.Importance.ToString(),
                e => e.LineNumber.ToString(),
                e => e.ColumnNumber.ToString(),
                e => e.Message,
                e => e.ProjectFile,
                e => e.TargetFile,
                e => e.TargetName,
                e => e.BuildReason.ToString(),
                e => e.SkipReason.ToString(),
                e => e.Condition,
                e => e.EvaluatedCondition,
                e => e.OriginalBuildEventContext.ToString(),
                e => e.OriginallySucceeded.ToString());
        }

        [Fact]
        public void PreviouslyConditionWasFalseMessage()
        {
            var args = new TargetSkippedEventArgs(message: null)
            {
                TargetName = "target",
                SkipReason = TargetSkipReason.PreviouslyConditionWasFalse,
            };

            Assert.Equal("Target \"target\" skipped. Previously skipped because its condition evaluated to false.", args.Message);
        }

        [Fact]
        public void RoundTripPropertyReassignmentEventArgs()
        {
            var args = new PropertyReassignmentEventArgs(
                propertyName: "a",
                previousValue: "b",
                newValue: "c",
                location: null,
                file: "file.cs",
                line: 10,
                column: 20,
                message: "Property reassignment: $(a)=\"c\" (previous value: \"b\") at file.cs (10,20)",
                helpKeyword: "e",
                senderName: "f");

            Roundtrip(args,
                e => e.PropertyName,
                e => e.PreviousValue,
                e => e.NewValue,
                e => e.Location,
                e => e.Message,
                e => e.HelpKeyword,
                e => e.SenderName);
        }

        [Fact]
        public void UninitializedPropertyReadEventArgs()
        {
            var args = new UninitializedPropertyReadEventArgs(
                propertyName: "a",
                message: "Read uninitialized property \"a\"",
                helpKeyword: Guid.NewGuid().ToString(),
                senderName: Guid.NewGuid().ToString());

            Roundtrip(args,
                e => e.PropertyName,
                e => e.Message,
                e => e.HelpKeyword,
                e => e.SenderName);
        }

        [Fact]
        public void PropertyInitialValueEventArgs()
        {
            var args = new PropertyInitialValueSetEventArgs(
                propertyName: "a",
                propertyValue: "b",
                propertySource: null,
                file: "file.cs",
                line: 10,
                column: 20,
                message: "Property initial value: $(a)=\"b\" Source: file.cs (10,20)",
                helpKeyword: Guid.NewGuid().ToString(),
                senderName: Guid.NewGuid().ToString());

            Roundtrip(args,
                e => e.PropertyName,
                e => e.PropertyValue,
                e => e.File,
                e => e.LineNumber.ToString(),
                e => e.ColumnNumber.ToString(),
                e => e.Message,
                e => e.HelpKeyword,
                e => e.SenderName);
        }

        [Fact]
        public void ReadingCorruptedStreamThrows()
        {
            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            var args = new BuildStartedEventArgs(
                "Message",
                "HelpKeyword",
                DateTime.Parse("3/1/2017 11:11:56 AM"));

            buildEventArgsWriter.Write(args);

            long length = memoryStream.Length;

            for (long i = length - 1; i >= 0; i--) // try all possible places where a stream might end abruptly
            {
                memoryStream.SetLength(i); // pretend that the stream abruptly ends
                memoryStream.Position = 0;

#pragma warning disable CA2000 // The memory stream needs to keep the binary reader open.
                var binaryReader = new BinaryReader(memoryStream);
                var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
#pragma warning restore CA2000 // The memory stream needs to keep the binary reader open.

                Assert.Throws<EndOfStreamException>(() => buildEventArgsReader.Read());
            }
        }

        [Fact]
        public void ForwardCompatibleRead_HandleAppendOnlyChanges()
        {
            // Let's not write any strings prior the first event - to make locating (and overwriting) the size byte(s) easier.
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            using var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            // Some future data that are not known in current version
            binaryWriter.Write(new byte[] { 1, 2, 3, 4 });

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            binaryReader.Read7BitEncodedInt();
            int eventSizePos = (int)memoryStream.Position;
            int eventSize = binaryReader.Read7BitEncodedInt();
            int positionAfterFirstEventSize = (int)memoryStream.Position;
            memoryStream.Position = eventSizePos;
            // the extra 4 bytes
            binaryWriter.Write7BitEncodedInt(eventSize + 4);
            memoryStream.Position.ShouldBe(positionAfterFirstEventSize, "The event size need to be overwritten in place - without overwriting any bytes after the size info");
            memoryStream.Position = positionAfterFirstEvent;

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            using var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEventParts = true
            };

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedError = (BuildErrorEventArgs)buildEventArgsReader.Read();

            readerErrors.Count.ShouldBe(1);
            readerErrors[0].ErrorType.ShouldBe(ReaderErrorType.UnknownEventData);
            readerErrors[0].RecordKind.ShouldBe(BinaryLogRecordKind.Error);

            deserializedError.Should().BeEquivalentTo(error);

            var deserializedFinished = (BuildFinishedEventArgs)buildEventArgsReader.Read();

            readerErrors.Count.ShouldBe(1);

            deserializedFinished.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        [Fact]
        public void ForwardCompatibleRead_HandleUnknownEvent()
        {
            // Let's not write any strings prior the first event - to make locating (and overwriting) the event type byte(s) easier.
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            using var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            binaryReader.Read7BitEncodedInt();
            int eventSizePos = (int)memoryStream.Position;
            memoryStream.Position = 0;

            // some future type that is not known in current version
            BinaryLogRecordKind unknownType = (BinaryLogRecordKind)Enum.GetValues(typeof(BinaryLogRecordKind)).Cast<BinaryLogRecordKind>().Select(e => (int)e).Max() + 2;
            binaryWriter.Write7BitEncodedInt((int)unknownType);
            memoryStream.Position.ShouldBe(eventSizePos, "The event type need to be overwritten in place - without overwriting any bytes after the type info");
            memoryStream.Position = positionAfterFirstEvent;

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            using var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEvents = true
            };

            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedEvent = buildEventArgsReader.Read();

            readerErrors.Count.ShouldBe(1);
            readerErrors[0].ErrorType.ShouldBe(ReaderErrorType.UnknownEventType);
            readerErrors[0].RecordKind.ShouldBe(unknownType);

            deserializedEvent.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        [Fact]
        public void ForwardCompatibleRead_HandleMismatchedFormatOfEvent()
        {
            // BuildErrorEventArgs error = new("Subcategory", "Code", "File", 1, 2, 3, 4, "Message", "HelpKeyword", "SenderName");
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            using var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            binaryReader.Read7BitEncodedInt();
            int eventSize = binaryReader.Read7BitEncodedInt();
            // overwrite the entire event with garbage
            binaryWriter.Write(Enumerable.Repeat(byte.MaxValue, eventSize).ToArray());

            memoryStream.Position.ShouldBe(positionAfterFirstEvent, "The event need to be overwritten in place - without overwriting any bytes after the size info");

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            using var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEvents = true
            };

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedEvent = buildEventArgsReader.Read();

            readerErrors.Count.ShouldBe(1);
            readerErrors[0].ErrorType.ShouldBe(ReaderErrorType.UnknownFormatOfEventData);
            readerErrors[0].RecordKind.ShouldBe(BinaryLogRecordKind.Error);
            readerErrors[0].GetFormattedMessage().ShouldContain("FormatException");

            deserializedEvent.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        [Fact]
        public void ForwardCompatibleRead_HandleRemovalOfDataFromEventDefinition()
        {
            // BuildErrorEventArgs error = new("Subcategory", "Code", "File", 1, 2, 3, 4, "Message", "HelpKeyword", "SenderName");
            BuildErrorEventArgs error = new(null, null, null, 1, 2, 3, 4, null, null, null);
            BuildFinishedEventArgs finished = new("Message", "HelpKeyword", true);

            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            using var binaryReader = new BinaryReader(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(error);

            int positionAfterFirstEvent = (int)memoryStream.Position;
            memoryStream.Position = 0;
            // event type
            binaryReader.Read7BitEncodedInt();
            int eventSizePos = (int)memoryStream.Position;
            int eventSize = binaryReader.Read7BitEncodedInt();
            int positionAfterFirstEventSize = (int)memoryStream.Position;
            memoryStream.Position = eventSizePos;
            // simulate there are 4 bytes less in the future version of the event - while our reader expects those
            binaryWriter.Write7BitEncodedInt(eventSize - 4);
            memoryStream.Position.ShouldBe(positionAfterFirstEventSize, "The event size need to be overwritten in place - without overwriting any bytes after the size info");
            // remove the 4 bytes - so that actual size of event is inline with it's written size.
            memoryStream.Position = positionAfterFirstEvent - 4;

            buildEventArgsWriter.Write(finished);

            // Remember num of bytes written - we should read them all.
            long length = memoryStream.Length;
            // Now move back to the beginning of the stream and start reading.
            memoryStream.Position = 0;

            using var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion)
            {
                SkipUnknownEvents = true
            };

            List<BinaryLogReaderErrorEventArgs> readerErrors = new();
            buildEventArgsReader.RecoverableReadError += readerErrors.Add;

            var deserializedEvent = buildEventArgsReader.Read();

            readerErrors.Count.ShouldBe(1);
            readerErrors[0].ErrorType.ShouldBe(ReaderErrorType.UnknownFormatOfEventData);
            readerErrors[0].RecordKind.ShouldBe(BinaryLogRecordKind.Error);
            readerErrors[0].GetFormattedMessage().ShouldContain("EndOfStreamException");

            deserializedEvent.Should().BeEquivalentTo(finished);

            // There is nothing else in the stream
            memoryStream.Position.Should().Be(length);
        }

        private string ToString(BuildEventContext context)
        {
            return $"{context.BuildRequestId} {context.NodeId} {context.ProjectContextId} {context.ProjectInstanceId} {context.SubmissionId} {context.TargetId} {context.TaskId}";
        }

        private string ToString(IEnumerable<ITaskItem> items)
        {
            return string.Join(";", items.Select(i => ToString(i)));
        }

        private string ToString(ITaskItem i)
        {
            return i.ItemSpec + string.Join(";", i.CloneCustomMetadata().Keys.OfType<string>().Select(k => i.GetMetadata(k)));
        }

        private string ToString(IReadOnlyDictionary<EvaluationLocation, ProfiledLocation> items)
        {
            StringBuilder sb = new StringBuilder();
            foreach (var item in items)
            {
                sb.AppendLine(item.Key.ToString());
                sb.AppendLine(item.Value.ToString());
            }

            return sb.ToString();
        }

        private void Roundtrip<T>(T args, params Func<T, string>[] fieldsToCompare)
            where T : BuildEventArgs
        {
            var memoryStream = new MemoryStream();
            using var binaryWriter = new BinaryWriter(memoryStream);
            var buildEventArgsWriter = new BuildEventArgsWriter(binaryWriter);

            buildEventArgsWriter.Write(args);

            long length = memoryStream.Length;

            memoryStream.Position = 0;

            using var binaryReader = new BinaryReader(memoryStream);
            using var buildEventArgsReader = new BuildEventArgsReader(binaryReader, BinaryLogger.FileFormatVersion);
            var deserializedArgs = (T)buildEventArgsReader.Read();

            buildEventArgsReader.CurrentRecordKind.ShouldBe(BuildEventArgsWriter.GetRecordKind(args));
            Assert.Equal(length, memoryStream.Position);

            Assert.NotNull(deserializedArgs);
            Assert.Equal(typeof(T), deserializedArgs.GetType());

            foreach (var field in fieldsToCompare)
            {
                var expected = field(args);
                var actual = field(deserializedArgs);
                Assert.Equal(expected, actual);
            }
        }
    }
}
