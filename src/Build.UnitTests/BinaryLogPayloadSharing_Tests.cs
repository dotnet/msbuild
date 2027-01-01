// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class BinaryLogPayloadSharingTests
{
    private readonly ITestOutputHelper _output;

    public BinaryLogPayloadSharingTests(ITestOutputHelper output)
    {
        _output = output;
        _ = ItemGroupLoggingHelper.ItemGroupIncludeLogMessagePrefix;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData("1", true)]
    public void BinaryLoggerPayloadSharingRequiresExplicitOptIn(string? value, bool enabled)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", value);
        var source = new EventArgsDispatcher();
        using MemoryStream output = new();
        BinaryLogger logger = InitializeLogger(source, output);
        BuildEventArgs[] events = SharingEvents();
        try
        {
            env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", enabled ? "0" : "1");
            foreach (BuildEventArgs e in events)
            {
                source.Dispatch(e);
            }
        }
        finally
        {
            logger.Shutdown();
        }

        byte[] body = ReadBody(output.ToArray(), enabled ? 29 : 28, enabled ? 29 : 18);
        List<WireRecord> records = Scan(body);
        records.Count(r => r.Kind == BinaryLogRecordKind.StringSlice).ShouldBe(enabled ? 1 : 0);
        records.Count(r => r.Kind == BinaryLogRecordKind.ItemSequence).ShouldBe(enabled ? 1 : 0);
        Snapshot(Read(body)).ShouldBe(Snapshot(events));
    }

    [Fact]
    public void DirectWriterDefaultsToNoSharingEvenWhenEnvironmentEnablesIt()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", "1");
        using MemoryStream stream = new();
        using BinaryWriter binary = new(stream);
        var writer = new BuildEventArgsWriter(binary);
        BuildEventArgs[] events = SharingEvents();
        foreach (BuildEventArgs e in events)
        {
            writer.Write(e);
        }
        binary.Write((byte)BinaryLogRecordKind.EndOfFile);
        byte[] bytes = stream.ToArray();
        Scan(bytes).ShouldNotContain(r => r.Kind == BinaryLogRecordKind.StringSlice || r.Kind == BinaryLogRecordKind.ItemSequence);
        Snapshot(Read(bytes)).ShouldBe(Snapshot(events));
    }

    [Fact]
    public void RawStringsDoNotBecomeSliceSources()
    {
        string payload = new('x', 8192);
        byte[] bytes = Encode((writer, _) =>
        {
            writer.WriteStringRecord(payload);
            writer.WriteStringRecord(Response(payload), allowSlice: true);
            writer.Write(Message("after raw strings"));
        });
        Scan(bytes).ShouldNotContain(r => r.Kind == BinaryLogRecordKind.StringSlice);
        Read(bytes).ShouldHaveSingleItem().Message.ShouldBe("after raw strings");
    }

    [Fact]
    public void SharingInputCanBeReadWithoutOptIn()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", null);
        BuildEventArgs[] events = SharingEvents();
        byte[] body = Serialize(events);
        Scan(body).ShouldContain(r => r.Kind == BinaryLogRecordKind.StringSlice);
        Scan(body).ShouldContain(r => r.Kind == BinaryLogRecordKind.ItemSequence);
        using MemoryStream input = new(Compress(body, 29, 29));
        List<BuildEventArgs> result = [];
        BinaryLogReplayEventSource replay = new();
        replay.AnyEventRaised += (_, e) => result.Add(e);
        replay.Replay(input, default);
        replay.FormatVersionMismatchWarning.ShouldBeNull();
        Snapshot(result).ShouldBe(Snapshot(events));
    }

    [Theory]
    [InlineData(18, 18, false, true)]
    [InlineData(21, 18, false, true)]
    [InlineData(28, 18, false, true)]
    [InlineData(29, 29, false, false)]
    [InlineData(29, 18, false, false)]
    [InlineData(29, 29, true, true)]
    [InlineData(30, 18, false, true)]
    [InlineData(31, 18, false, true)]
    [InlineData(30, 29, false, false)]
    [InlineData(31, 29, false, false)]
    [InlineData(30, 29, true, true)]
    public void ReplayRewritesSharingInputWhenOptedOut(int version, int minimum, bool enabled, bool raw)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", enabled ? "1" : null);
        BuildEventArgs[] events = SharingEvents();
        bool sharingInput = version == 29 || minimum >= 29;
        byte[] body = Serialize(events, enablePayloadSharing: sharingInput);
        bool future = version > BinaryLogger.MaxSupportedFileFormatVersion;
        if (future)
        {
            body = [.. body.Take(body.Length - 1), 127, 3, 1, 2, 3, (byte)BinaryLogRecordKind.EndOfFile];
        }
        using MemoryStream input = new(Compress(body, version, minimum));
        using MemoryStream output = new();
        BinaryLogReplayEventSource replay = new() { AllowForwardCompatibility = true };
        List<BinaryLogReaderErrorEventArgs> replayErrors = [];
        if (future && !raw)
        {
            replay.RecoverableReadError += replayErrors.Add;
        }
        BinaryLogger logger = InitializeLogger(replay, output);
        try
        {
            replay.Replay(input, default);
        }
        finally
        {
            logger.Shutdown();
        }

        int expectedVersion = raw ? version : enabled ? 29 : 28;
        int expectedMinimum = raw ? minimum : enabled ? 29 : 18;
        byte[] rewritten = ReadBody(output.ToArray(), expectedVersion, expectedMinimum);
        List<WireRecord> records = Scan(rewritten);
        records.ShouldNotContain(r => r.Kind == BinaryLogRecordKind.StringSlice);
        records.Count(r => r.Kind == BinaryLogRecordKind.ItemSequence).ShouldBe(raw && sharingInput ? 1 : 0);
        if (future && raw)
        {
            records.Single(r => (int)r.Kind == 127).Payload.ShouldBe([1, 2, 3]);
        }
        else
        {
            records.ShouldNotContain(r => (int)r.Kind == 127);
        }
        if (future)
        {
            replay.FormatVersionMismatchWarning.ShouldNotBeNull();
        }
        else
        {
            replay.FormatVersionMismatchWarning.ShouldBeNull();
        }
        replayErrors.Count.ShouldBe(future && !raw ? 1 : 0);
        List<BinaryLogReaderErrorEventArgs> errors = [];
        Snapshot(Read(rewritten, reader =>
        {
            reader.SkipUnknownEvents = true;
            reader.RecoverableReadError += errors.Add;
        })).ShouldBe(Snapshot(events));
        errors.Count.ShouldBe(future && raw ? 1 : 0);
    }

    [Theory]
    [InlineData(29, 29, false)]
    [InlineData(30, 29, false)]
    [InlineData(28, 18, false)]
    [InlineData(28, 18, true)]
    public void StructuredReplayPreservesRecordedBuildEnvironment(int version, int minimum, bool excludeMessages)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", null);
        bool initialLogAllEnvironmentVariables = Traits.LogAllEnvironmentVariables;
        try
        {
            Traits.LogAllEnvironmentVariables = false;
            BuildStartedEventArgs started = BuildStartedWithEnvironment();
            BuildEventArgs[] events = [started, Message("recorded message")];
            byte[] body = Serialize(events, enablePayloadSharing: version >= 29, preserveBuildEnvironment: true);
            bool future = version > BinaryLogger.MaxSupportedFileFormatVersion;
            if (future)
            {
                body = [.. body.Take(body.Length - 1), 127, 3, 1, 2, 3, (byte)BinaryLogRecordKind.EndOfFile];
            }
            using MemoryStream input = new(Compress(body, version, minimum));
            using MemoryStream output = new();
            BinaryLogReplayEventSource replay = new() { AllowForwardCompatibility = true };
            List<BinaryLogReaderErrorEventArgs> errors = [];
            if (future)
            {
                replay.RecoverableReadError += errors.Add;
            }
            if (version == 28 && !excludeMessages)
            {
                replay.AnyEventRaised += (_, _) => { };
            }
            BinaryLogger logger = InitializeLogger(replay, output, excludeMessages);
            try
            {
                replay.Replay(input, default);
            }
            finally
            {
                logger.Shutdown();
            }

            List<BuildEventArgs> result = Read(ReadBody(output.ToArray(), 28, 18));
            result.Count.ShouldBe(2);
            result.OfType<BuildStartedEventArgs>().ShouldHaveSingleItem().BuildEnvironment
                .ShouldBe(started.BuildEnvironment, ignoreOrder: true);
            BuildMessageEventArgs message = result.OfType<BuildMessageEventArgs>().ShouldHaveSingleItem();
            if (excludeMessages)
            {
                message.HelpKeyword.ShouldBe("MSBuild.BinaryLogger.FilteredLog");
                message.Message.ShouldNotBe("recorded message");
            }
            else
            {
                message.Message.ShouldBe("recorded message");
            }
            errors.Count.ShouldBe(future ? 1 : 0);
        }
        finally
        {
            Traits.LogAllEnvironmentVariables = initialLogAllEnvironmentVariables;
        }
    }

    [Fact]
    public void AutomaticDowngradePreservesScrubbedBuildEnvironment()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", null);
        bool initialLogAllEnvironmentVariables = Traits.LogAllEnvironmentVariables;
        try
        {
            Traits.LogAllEnvironmentVariables = false;
            BuildStartedEventArgs started = BuildStartedWithEnvironment();
            using MemoryStream input = new(Compress(
                Serialize([started, Message("private-value")], preserveBuildEnvironment: true), 29, 29));
            using MemoryStream output = new();
            BinaryLogReplayEventSource replay = new();
            ((IBuildEventArgsReaderNotifications)replay).StringReadDone += args =>
                args.StringToBeUsed = args.OriginalString.Replace("CUSTOM_PRIVATE_VAR", "SCRUBBED_PRIVATE_VAR")
                    .Replace("private-value", "[redacted]");
            BinaryLogger logger = InitializeLogger(replay, output);
            try
            {
                replay.Replay(input, default);
            }
            finally
            {
                logger.Shutdown();
            }

            List<string> outputStrings = [];
            List<BuildEventArgs> result = Read(ReadBody(output.ToArray(), 28, 18),
                reader => reader.StringReadDone += args => outputStrings.Add(args.OriginalString));
            var expectedEnvironment = new Dictionary<string, string>(started.BuildEnvironment!);
            expectedEnvironment.Remove("CUSTOM_PRIVATE_VAR");
            expectedEnvironment["SCRUBBED_PRIVATE_VAR"] = "[redacted]";
            result.OfType<BuildStartedEventArgs>().ShouldHaveSingleItem().BuildEnvironment
                .ShouldBe(expectedEnvironment, ignoreOrder: true);
            result.OfType<BuildMessageEventArgs>().ShouldHaveSingleItem().Message.ShouldBe("[redacted]");
            outputStrings.ShouldNotContain(text => text.Contains("CUSTOM_PRIVATE_VAR") || text.Contains("private-value"));
        }
        finally
        {
            Traits.LogAllEnvironmentVariables = initialLogAllEnvironmentVariables;
        }
    }

    [Fact]
    public void AutomaticDowngradePreservesBuildCheckAcquisitionAndFollowingEvents()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", null);

        string acquisitionPath = Path.Combine("checks", "CustomBuildCheck.dll");
        string projectPath = Path.Combine("src", "App", "App.csproj");
        BuildEventArgs[] events =
        [
            new BuildStartedEventArgs("Build started", string.Empty),
            .. SharingEvents(),
            new BuildCheckAcquisitionEventArgs(acquisitionPath, projectPath),
            new BuildFinishedEventArgs("Build finished", null, succeeded: true),
        ];

        using MemoryStream input = new(Compress(Serialize(events), 29, 29));
        using MemoryStream output = new();
        BinaryLogReplayEventSource replay = new();
        BinaryLogger logger = InitializeLogger(replay, output);
        try
        {
            replay.Replay(input, default);
        }
        finally
        {
            logger.Shutdown();
        }

        byte[] downgradedBody = ReadBody(output.ToArray(), 28, 18);
        Scan(downgradedBody).ShouldNotContain(r => r.Kind == BinaryLogRecordKind.StringSlice || r.Kind == BinaryLogRecordKind.ItemSequence);

        List<BuildEventArgs> result = Read(downgradedBody);
        result.Count.ShouldBe(events.Length);

        BuildCheckAcquisitionEventArgs acquisition = result.OfType<BuildCheckAcquisitionEventArgs>().ShouldHaveSingleItem();
        acquisition.AcquisitionPath.ShouldBe(acquisitionPath);
        acquisition.ProjectPath.ShouldBe(projectPath);

        BuildFinishedEventArgs finished = result.Last().ShouldBeOfType<BuildFinishedEventArgs>();
        finished.Succeeded.ShouldBeTrue();
        finished.Message.ShouldBe("Build finished");
    }

    [Fact]
    public void LiveBuildStillFiltersBuildEnvironment()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", null);
        bool initialLogAllEnvironmentVariables = Traits.LogAllEnvironmentVariables;
        try
        {
            Traits.LogAllEnvironmentVariables = false;
            EventSourceSink source = new();
            using MemoryStream output = new();
            BinaryLogger logger = InitializeLogger(source, output);
            try
            {
                source.Consume(BuildStartedWithEnvironment());
            }
            finally
            {
                logger.Shutdown();
            }

            IDictionary<string, string> result = Read(ReadBody(output.ToArray(), 28, 18)).ShouldHaveSingleItem()
                .ShouldBeOfType<BuildStartedEventArgs>().BuildEnvironment.ShouldNotBeNull();
            result.Keys.ShouldBe(["MSBUILD_TEST_ENVIRONMENT"]);
            result["MSBUILD_TEST_ENVIRONMENT"].ShouldBe("allowlisted-value");
        }
        finally
        {
            Traits.LogAllEnvironmentVariables = initialLogAllEnvironmentVariables;
        }
    }

    [Fact]
    public void EarlierLoggerVetoIsNotOverriddenByLastLogger()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", null);
        BinaryLogReplayEventSource replay = new();
        using MemoryStream defaultOutput = new();
        BinaryLogger defaultLogger = InitializeLogger(replay, defaultOutput);
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", "1");
        using MemoryStream sharingOutput = new();
        BinaryLogger sharingLogger = InitializeLogger(replay, sharingOutput);
        BuildStartedEventArgs started = BuildStartedWithEnvironment();
        BuildEventArgs[] events = [started, .. SharingEvents()];
        bool initialLogAllEnvironmentVariables = Traits.LogAllEnvironmentVariables;
        try
        {
            Traits.LogAllEnvironmentVariables = false;
            using MemoryStream input = new(Compress(Serialize(events, preserveBuildEnvironment: true), 29, 29));
            replay.Replay(input, default);
        }
        finally
        {
            Traits.LogAllEnvironmentVariables = initialLogAllEnvironmentVariables;
            sharingLogger.Shutdown();
            defaultLogger.Shutdown();
        }
        byte[] defaultBody = ReadBody(defaultOutput.ToArray(), 28, 18);
        Scan(defaultBody).ShouldNotContain(r => r.Kind == BinaryLogRecordKind.StringSlice || r.Kind == BinaryLogRecordKind.ItemSequence);
        List<BuildEventArgs> defaultEvents = Read(defaultBody);
        Snapshot(defaultEvents).ShouldBe(Snapshot(events));
        defaultEvents.OfType<BuildStartedEventArgs>().ShouldHaveSingleItem().BuildEnvironment
            .ShouldBe(started.BuildEnvironment, ignoreOrder: true);
        byte[] sharingBody = ReadBody(sharingOutput.ToArray(), 29, 29);
        Scan(sharingBody).ShouldContain(r => r.Kind == BinaryLogRecordKind.StringSlice);
        Scan(sharingBody).ShouldContain(r => r.Kind == BinaryLogRecordKind.ItemSequence);
        List<BuildEventArgs> sharingEvents = Read(sharingBody);
        Snapshot(sharingEvents).ShouldBe(Snapshot(events));
        sharingEvents.OfType<BuildStartedEventArgs>().ShouldHaveSingleItem().BuildEnvironment
            .ShouldBe(started.BuildEnvironment, ignoreOrder: true);
    }

    [Fact]
    public void RawReplayDisablesSharingForRetainedWriter()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", "1");
        BinaryLogReplayEventSource replay = new();
        using MemoryStream output = new();
        BinaryLogger logger = InitializeLogger(replay, output);
        BuildEventArgs first = Message("raw original");
        BuildEventArgs[] events = SharingEvents();
        try
        {
            using MemoryStream input = new(Compress(Serialize([first], enablePayloadSharing: false), 28, 18));
            replay.Replay(input, default);
            BuildEventArgsWriter writer = PrivateField<BuildEventArgsWriter>(logger, "eventArgsWriter");
            RequireSequenceReset(PrivateField<ItemSequenceCache>(writer, "itemSequences"));
            foreach (BuildEventArgs e in events)
            {
                writer.Write(e);
            }
        }
        finally
        {
            logger.Shutdown();
        }
        byte[] body = ReadBody(output.ToArray(), 28, 18);
        Scan(body).ShouldNotContain(r => r.Kind == BinaryLogRecordKind.StringSlice || r.Kind == BinaryLogRecordKind.ItemSequence);
        Snapshot(Read(body)).ShouldBe(Snapshot([first, .. events]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShutdownReleasesPayloadReferencesAndResetState(bool failWrite)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", "1");
        var source = new EventArgsDispatcher();
        using FailingWriteStream output = new();
        BinaryLogger logger = InitializeLogger(source, output);
        BuildEventArgsWriter writer = PrivateField<BuildEventArgsWriter>(logger, "eventArgsWriter");
        StringSliceSourceCache strings = PrivateField<StringSliceSourceCache>(writer, "stringSliceSources");
        ItemSequenceCache sequences = PrivateField<ItemSequenceCache>(writer, "itemSequences");
        var sources = PrivateField<(int RecordId, string? Text)[]>(strings, "_sources");
        try
        {
            foreach (BuildEventArgs e in SharingEvents())
            {
                source.Dispatch(e);
            }
            sources.Any(s => s.Text is not null).ShouldBeTrue();
            PrivateField<int>(strings, "_next").ShouldBeGreaterThan(0);
            sequences.Count.ShouldBeGreaterThan(0);
            sequences.ByteCount.ShouldBeGreaterThan(0);
            RequireSequenceReset(sequences);
        }
        finally
        {
            output.FailWrite = failWrite;
            if (failWrite)
            {
                Should.Throw<IOException>(logger.Shutdown);
            }
            else
            {
                logger.Shutdown();
            }
        }
        sources.All(s => s.RecordId == 0 && s.Text is null).ShouldBeTrue();
        PrivateField<int>(strings, "_next").ShouldBe(0);
        sequences.Count.ShouldBe(0);
        sequences.ByteCount.ShouldBe(0);
        sequences.ResetRequired.ShouldBeFalse();
    }

    [Theory]
    [InlineData(4095, "exact", false)]
    [InlineData(4096, "exact", true)]
    [InlineData(1048576, "exact", true)]
    [InlineData(1048577, "exact", false)]
    [InlineData(8192, "missing", false)]
    [InlineData(8192, "case", false)]
    [InlineData(8192, "not-suffix", false)]
    [InlineData(8192, "wrapper", false)]
    [InlineData(8192, "quote", false)]
    [InlineData(8192, "oversized-source", false)]
    public void SlicesRequireAnEligibleExactSuffix(int length, string scenario, bool shared)
    {
        string payload = new('x', length);
        string source = scenario switch
        {
            "case" => payload.ToUpperInvariant(),
            "not-suffix" => payload + " trailing",
            "oversized-source" => new string('p', StringSliceSourceCache.MaximumLength) + payload,
            _ => payload,
        };
        string response = scenario switch
        {
            "wrapper" => "buildResponseFile = '" + payload + "'",
            "quote" => "BuildResponseFile = '" + payload,
            _ => Response(payload),
        };
        byte[] bytes = Encode((writer, _) =>
        {
            if (scenario != "missing")
            {
                writer.WriteStringRecord(source, allowSlice: true);
            }
            writer.WriteStringRecord(response, allowSlice: true);
        });
        WireRecord record = Scan(bytes).Last();
        record.Kind.ShouldBe(shared ? BinaryLogRecordKind.StringSlice : BinaryLogRecordKind.String);
        if (shared)
        {
            (bytes.Length - record.Start).ShouldBeLessThan(64);
        }
        List<string> originals = [];
        Read(bytes, reader => reader.StringReadDone += args => originals.Add(args.OriginalString)).ShouldBeEmpty();
        originals.Last().ShouldBe(response);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void SlicesPreserveLiteralSurrogateHandling(int start, bool shared)
    {
        string source = "\U0001f600" + new string('x', StringSliceSourceCache.MinimumLength);
        BuildEventArgs[] events = [Message(source), Message(Response(source.Substring(start)))];
        byte[] bytes = Serialize(events);

        Scan(bytes).Count(r => r.Kind == BinaryLogRecordKind.StringSlice).ShouldBe(shared ? 1 : 0);
        Snapshot(Read(bytes)).ShouldBe(Snapshot(Read(Serialize(events, enablePayloadSharing: false))));
    }

    [Fact]
    public void SourceWindowUsesOnlyEligibleOrdinaryOriginals()
    {
        string payload = new('x', 8192);
        string response = Response(payload);
        byte[] bytes = Encode((writer, _) =>
        {
            writer.WriteStringRecord(payload, allowSlice: true);
            for (int i = 0; i < StringSliceSourceCache.Capacity; i++)
            {
                writer.WriteStringRecord("short", allowSlice: true);
                writer.WriteStringRecord(response, allowSlice: true);
            }
            for (int i = 1; i < StringSliceSourceCache.Capacity; i++)
            {
                writer.WriteStringRecord(new string((char)('a' + i), 4096), allowSlice: true);
            }
            writer.WriteStringRecord(response, allowSlice: true);
            writer.WriteStringRecord(new string('z', 4096), allowSlice: true);
            writer.WriteStringRecord(response, allowSlice: true);
        });
        Scan(bytes).Count(r => r.Kind == BinaryLogRecordKind.StringSlice).ShouldBe(9);
        List<string> originals = [];
        Read(bytes, reader => reader.StringReadDone += args =>
        {
            originals.Add(args.OriginalString);
            args.StringToBeUsed = args.OriginalString == "short"
                ? new string('s', StringSliceSourceCache.MaximumLength + 1) : "scrubbed";
        });
        originals.Count(s => s == response).ShouldBe(10);
    }

    [Theory]
    [InlineData(0, 0, 1, false)]
    [InlineData(1, 0, 1, false)]
    [InlineData(9, 0, 1, false)]
    [InlineData(11, 0, 1, false)]
    [InlineData(-1, 0, 1, false)]
    [InlineData(10, -1, 1, false)]
    [InlineData(10, 0, -1, false)]
    [InlineData(10, 4097, 0, false)]
    [InlineData(10, 4095, 2, false)]
    [InlineData(10, 1, int.MaxValue, false)]
    [InlineData(10, 0, 1, true)]
    public void InvalidOrExpiredSliceReferencesCannotBeSkipped(int source, int start, int length, bool expired)
    {
        byte[] bytes = Encode((writer, binary) =>
        {
            for (int i = 0; i < (expired ? StringSliceSourceCache.Capacity + 1 : 1); i++)
            {
                writer.WriteStringRecord(new string('x', 4096), allowSlice: true);
            }
            WriteInts(binary, (int)BinaryLogRecordKind.StringSlice, source, start, length);
            binary.Write("prefix");
            binary.Write("suffix");
        });
        Should.Throw<InvalidDataException>(() => Read(bytes, reader =>
        {
            reader.SkipUnknownEvents = true;
            reader.RecoverableReadError += _ => throw new InvalidOperationException("Corrupt dependencies cannot be skipped.");
        }));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void InterruptedDependenciesPreserveOnlyCompletedEvents(bool slice, bool raw)
    {
        string payload = new('x', 8192);
        int completed = 0;
        byte[] bytes = Encode((writer, binary) =>
        {
            writer.Write(new TaskCommandLineEventArgs(payload, "Csc", MessageImportance.Low));
            completed = (int)binary.BaseStream.Position;
            if (slice)
            {
                writer.WriteStringRecord(Response(payload), allowSlice: true);
            }
            else
            {
                WriteInts(binary, (int)BinaryLogRecordKind.ItemSequence, ItemSequenceCache.MinimumBytes);
                binary.Write(new byte[ItemSequenceCache.MinimumBytes]);
            }
        });
        for (int length = completed; length < bytes.Length - 1; length++)
        {
            using BinaryReader binary = new(new MemoryStream(bytes, 0, length));
            using BuildEventArgsReader reader = new(binary, BinaryLogger.PayloadSharingFileFormatVersion);
            List<string> originals = [];
            reader.StringReadDone += args => originals.Add(args.OriginalString);
            if (raw)
            {
                reader.ReadRaw().RecordKind.ShouldBe(BinaryLogRecordKind.TaskCommandLine);
                Should.Throw<EndOfStreamException>(() => reader.ReadRaw());
            }
            else
            {
                reader.Read().ShouldBeOfType<TaskCommandLineEventArgs>().CommandLine.ShouldBe(payload);
                Should.Throw<EndOfStreamException>(() => reader.Read());
            }
            originals.ShouldNotContain(Response(payload));
        }
    }

    [Fact]
    public void SequencesPreserveOrderMetadataAndIndependentItems()
    {
        ITaskItem[] items = Items("first", "value%3b");
        ITaskItem[] reversed = items.Reverse().ToArray();
        ITaskItem[] changed = Items("first", "different");
        byte[] bytes = Serialize([Parameter(items), Parameter(reversed), Parameter(changed),
            Parameter(items, false), Parameter(changed, false), Parameter(items)]);
        List<WireRecord> records = Scan(bytes);
        records.Count(r => r.Kind == BinaryLogRecordKind.ItemSequence).ShouldBe(4);
        WireRecord definition = records.First(r => r.Kind == BinaryLogRecordKind.ItemSequence);
        (Serialize([Parameter(items), Parameter(items)]).Length - Serialize([Parameter(items)]).Length)
            .ShouldBeLessThan(definition.Payload.Length);
        TaskParameterEventArgs[] events = Read(bytes).Cast<TaskParameterEventArgs>().ToArray();
        ItemSnapshot(events[0].Items).ShouldBe(ItemSnapshot(items));
        ItemSnapshot(events[1].Items).ShouldBe(ItemSnapshot(reversed));
        ItemSnapshot(events[2].Items).ShouldBe(ItemSnapshot(changed));
        events.Skip(3).Take(2).SelectMany(e => e.Items.Cast<ITaskItem>()).ShouldAllBe(item => item.MetadataCount == 0);
        ItemSnapshot(events[5].Items).ShouldBe(ItemSnapshot(items));
        var first = events[0].Items[0].ShouldBeOfType<TaskItemData>();
        var last = events[5].Items[0].ShouldBeOfType<TaskItemData>();
        first.ShouldNotBeSameAs(last);
        first.Metadata.ShouldNotBeSameAs(last.Metadata);
        first.ItemSpec = "changed";
        first.Metadata["Metadata"] = "changed";
        last.ItemSpec.ShouldBe("first");
        last.GetMetadata("Metadata").ShouldBe("value%3b");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(65536)]
    public void IneligibleListsStayInline(int count)
    {
        object?[]? items = count < 0 ? null : Enumerable.Repeat<object?>(null, count).ToArray();
        byte[] bytes = Serialize([Parameter(items)]);
        Scan(bytes).ShouldNotContain(r => r.Kind == BinaryLogRecordKind.ItemSequence);
        var result = Read(bytes).Single().ShouldBeOfType<TaskParameterEventArgs>();
        if (count <= 0)
        {
            result.Items.ShouldBeNull();
        }
        else
        {
            result.Items.Count.ShouldBe(count);
            result.Items.Cast<ITaskItem>().ShouldAllBe(item => item.ItemSpec == string.Empty && item.MetadataCount == 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharingDoesNotReenumerateItemsOrReadSuppressedMetadata(bool metadata)
    {
        var taskItem = new CountingTaskItem();
        var itemData = new CountingItemData();
        object[] items = [new Utilities.TaskItem("escaped%253b"), taskItem, itemData,
            new AbsolutePath("relative.txt", new AbsolutePath(Path.GetFullPath("."))),
            default(AbsolutePath), "value", .. Enumerable.Range(0, 32).Select(i => (object)$"item-{i}")];
        var outputs = new SinglePassItems(items);
        byte[] bytes = Serialize([Parameter(items, metadata), Parameter(items, metadata),
            new TargetFinishedEventArgs(null, null, "Target", "project.proj", "targets", true, outputs)]);
        outputs.Enumerations.ShouldBe(1);
        taskItem.MetadataReads.ShouldBe(metadata ? 3 : 1);
        itemData.MetadataReads.ShouldBe(metadata ? 3 : 1);
        itemData.IncludeReads.ShouldBe(3);
        Scan(bytes).Count(r => r.Kind == BinaryLogRecordKind.ItemSequence).ShouldBe(metadata ? 1 : 2);
        List<BuildEventArgs> result = Read(bytes);
        foreach (TaskParameterEventArgs e in result.OfType<TaskParameterEventArgs>())
        {
            var actual = e.Items.Cast<ITaskItem>().ToArray();
            actual.Skip(1).Take(2).ShouldAllBe(item => metadata ? item.GetMetadata("Metadata") == "value%3b" : item.MetadataCount == 0);
            actual.Take(6).Select(item => item.ItemSpec).ShouldBe(["escaped%3b", "custom", "data", "relative.txt", "", "value"]);
        }
        result.Last().ShouldBeOfType<TargetFinishedEventArgs>().TargetOutputs.Cast<ITaskItem>().Count().ShouldBe(items.Length);
    }

    [Theory]
    [InlineData(32, 4096)]
    [InlineData(65536, 64)]
    public void WriterAndReaderEnforceDictionaryBudgets(int length, int limit)
    {
        var cache = new ItemSequenceCache();
        foreach (int invalidLength in new[] { 31, 65537 })
        {
            cache.TryGetOrAdd(new(new byte[invalidLength]), out _, out _).ShouldBeFalse();
            cache.ResetRequired.ShouldBeFalse();
        }
        byte[] bytes = Encode((_, binary) =>
        {
            for (int i = 0; i <= limit; i++)
            {
                byte[] data = new byte[length];
                BitConverter.GetBytes(i).CopyTo(data, 0);
                cache.TryGetOrAdd(new(data), out int id, out bool added).ShouldBe(i < limit);
                added.ShouldBe(i < limit);
                if (added)
                {
                    id.ShouldBe(i);
                }
                WriteInts(binary, (int)BinaryLogRecordKind.ItemSequence, length);
                binary.Write(data);
            }
        });
        cache.Count.ShouldBe(limit);
        cache.ByteCount.ShouldBe(length * limit);
        cache.ResetRequired.ShouldBeTrue();
        cache.TryGetOrAdd(new(new byte[length]), out int existing, out bool duplicate).ShouldBeTrue();
        existing.ShouldBe(0);
        duplicate.ShouldBeFalse();
        Should.Throw<InvalidDataException>(() => Read(bytes));
        cache.Clear();
        cache.Count.ShouldBe(0);
        cache.ByteCount.ShouldBe(0);
        cache.ResetRequired.ShouldBeFalse();
    }

    [Fact]
    public void HashCollisionsAndCallerMutationDoNotAliasSequences()
    {
        byte[] first = Encoding.ASCII.GetBytes("costarring" + new string('x', 32));
        byte[] second = Encoding.ASCII.GetBytes("liquid" + new string('x', 32));
        ItemSequenceCache.ByteComparer.Instance.GetHashCode(new(first))
            .ShouldBe(ItemSequenceCache.ByteComparer.Instance.GetHashCode(new(second)));
        var cache = new ItemSequenceCache();
        cache.TryGetOrAdd(new(first), out int firstId, out _).ShouldBeTrue();
        cache.TryGetOrAdd(new(second), out int secondId, out _).ShouldBeTrue();
        firstId.ShouldNotBe(secondId);
        cache.TryGetOrAdd(new(first.ToArray()), out int duplicateId, out bool added).ShouldBeTrue();
        duplicateId.ShouldBe(firstId);
        added.ShouldBeFalse();
        first[0] = 0;
        cache.TryGetOrAdd(new(first), out int changedId, out added).ShouldBeTrue();
        changedId.ShouldNotBe(firstId);
        added.ShouldBeTrue();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(65537)]
    public void InvalidSequenceLengthsAreRejected(int length)
        => Should.Throw<InvalidDataException>(() => Read(Encode((_, binary) =>
            WriteInts(binary, (int)BinaryLogRecordKind.ItemSequence, length))));

    [Fact]
    public void ResetInvalidatesOldSequenceReferences()
    {
        byte[] bytes = Serialize([Parameter(Items("first", "value")), Parameter(Items("first", "value"))]);
        int second = Scan(bytes).Last(r => r.Kind == BinaryLogRecordKind.TaskParameter).Start;
        byte[] invalid = [.. bytes.Take(second), (byte)BinaryLogRecordKind.ItemSequence, 0, .. bytes.Skip(second)];
        Should.Throw<InvalidDataException>(() => Read(invalid)).ToString().ShouldContain("Invalid item sequence reference");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedListsResetBetweenEventsAndSurviveUnknownEventsAndSourceEviction(bool rawRewrite)
    {
        string payload = new('x', 8192);
        ITaskItem[] initial = Items(Response(payload), "initial");
        var entries = new List<DictionaryEntry>();
        for (int i = 0; i <= ItemSequenceCache.MaximumEntries; i++)
        {
            string type = i == 1 ? "EmbedInBinlog" : $"Type{i}";
            entries.AddRange((i == 0 ? initial : Items($"item-{i}", "fill")).Select(item => new DictionaryEntry(type, item)));
        }
        var evaluation = new ProjectEvaluationFinishedEventArgs(null, null)
        {
            Items = entries,
            ProjectFile = Path.Combine(Path.GetFullPath("."), "project.proj"),
        };
        ITaskItem[] afterReset = Items(Response(payload.Substring(1)), Response(payload.Substring(2)));
        List<BuildEventArgs> events = [new TaskCommandLineEventArgs(payload, "Csc", MessageImportance.Low),
            Parameter(initial), evaluation, Parameter(afterReset), Parameter(afterReset)];
        events.AddRange(Enumerable.Range(0, 8).Select(i => Message(new string((char)('a' + i), 4096))));
        events.Add(Message(Response(payload.Substring(3))));
        events.Add(Parameter(afterReset));
        List<string> embedded = [];
        byte[] bytes = Serialize(events, embedded.Add);
        embedded.Count.ShouldBe(16);
        List<WireRecord> records = Scan(bytes);
        records.Count(r => r.Kind == BinaryLogRecordKind.StringSlice).ShouldBe(3);
        WireRecord reset = records.Single(r => r.Kind == BinaryLogRecordKind.ItemSequence && r.Payload.Length == 0);
        records.TakeWhile(r => r.Start < reset.Start).Count(r => r.Kind == BinaryLogRecordKind.ItemSequence).ShouldBe(4096);
        records[records.IndexOf(reset) - 1].Kind.ShouldBe(BinaryLogRecordKind.ProjectEvaluationFinished);
        bytes[records.First(r => r.Kind == BinaryLogRecordKind.TaskParameter && r.Start > reset.Start).Start] = 100;
        List<BinaryLogReaderErrorEventArgs> errors = [];
        List<BuildEventArgs> result = Read(rawRewrite ? RawRewrite(bytes) : bytes, reader =>
        {
            reader.SkipUnknownEvents = true;
            reader.RecoverableReadError += errors.Add;
        });
        errors.Single().ErrorType.ShouldBe(ReaderErrorType.UnknownEventType);
        result.Count.ShouldBe(events.Count - 1);
        var evaluated = result[2].ShouldBeOfType<ProjectEvaluationFinishedEventArgs>().Items.ShouldNotBeNull().Cast<DictionaryEntry>();
        evaluated.Select(e => e.Key).ShouldBe(entries.Select(e => e.Key));
        ItemSnapshot(evaluated.Select(e => e.Value)).ShouldBe(ItemSnapshot(entries.Select(e => e.Value)));
        ItemSnapshot(result[3].ShouldBeOfType<TaskParameterEventArgs>().Items).ShouldBe(ItemSnapshot(afterReset));
        result[result.Count - 2].Message.ShouldBe(Response(payload.Substring(3)));
        ItemSnapshot(result.Last().ShouldBeOfType<TaskParameterEventArgs>().Items).ShouldBe(ItemSnapshot(afterReset));
    }

    [Theory]
    [InlineData(false, false, false, 29)]
    [InlineData(false, true, false, 29)]
    [InlineData(true, false, false, 29)]
    [InlineData(true, true, false, 29)]
    [InlineData(false, false, true, 29)]
    [InlineData(false, true, true, 29)]
    [InlineData(true, false, true, 29)]
    [InlineData(true, true, true, 29)]
    [InlineData(false, false, false, 18)]
    [InlineData(false, false, false, 21)]
    [InlineData(false, false, false, 28)]
    public void ReplayPreservesDependenciesContentHeadersAndScrubbing(bool structured, bool scrub, bool direct, int version)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.WithEnvironmentInvariant();
        env.SetEnvironmentVariable("MSBUILDENABLEBINARYLOGPAYLOADSHARING", "1");
        string payload = (version == 29 ? new string('x', 8192) : "legacy") + " \u00e9\u4e2d\U0001f600 %3b \"quoted\";";
        string command = "compiler/\U0001f600 " + payload;
        string response = Response(payload);
        string metadata = Response(payload.Substring(2));
        ITaskItem[] items = Items(response, metadata).Take(version == 29 ? 16 : 1).ToArray();
        BuildEventArgs ListEvent(ITaskItem[] values) => version < 21
            ? new TargetFinishedEventArgs(null, null, "Target", "project.proj", "targets", true, values)
            : Parameter(values);
        BuildEventArgs[] events = [new TaskCommandLineEventArgs(command, "Csc", MessageImportance.Low),
            ListEvent(items), Message(response), ListEvent(items), ListEvent(items.Reverse().ToArray()),
            Message(null), Message(string.Empty), Message("after slice"),
            new BuildWarningEventArgs("subcategory", "W123", "file.cs", 2, 3, 4, 5, "warning \u00e9", "help", "sender"),
            new BuildErrorEventArgs("subcategory", "E123", "file.cs", 6, 7, 8, 9, "error %3b", "help", "sender"),
            new ProjectImportedEventArgs(10, 11, "import") { ProjectFile = "project.proj", ImportedProjectFile = "shared.props" }];
        byte[] bytes = Serialize(events, enablePayloadSharing: version == 29);
        List<WireRecord> records = Scan(bytes);
        records.Count(r => r.Kind == BinaryLogRecordKind.StringSlice).ShouldBe(version == 29 ? 2 : 0);
        records.Count(r => r.Kind == BinaryLogRecordKind.ItemSequence).ShouldBe(version == 29 ? 2 : 0);
        if (version == 29)
        {
            records.FindLastIndex(r => r.Kind == BinaryLogRecordKind.StringSlice)
                .ShouldBeLessThan(records.FindIndex(r => r.Kind == BinaryLogRecordKind.ItemSequence));
        }
        string input = env.ExpectFile(".binlog").Path;
        string output = env.ExpectFile(".binlog").Path;
        using (BinaryWriter writer = new(new GZipStream(File.Create(input), CompressionLevel.Optimal)))
        {
            writer.Write(version);
            writer.Write(version == 29 ? 29 : 18);
            writer.Write(bytes);
        }
        List<string> originals = [];
        string Sanitize(string text) => !scrub ? text : text == command ? "command redacted"
            : text == response ? "response redacted" : text == metadata ? "metadata redacted" : text;
        BinaryLogReplayEventSource replay = new();
        if (structured)
        {
            replay.AnyEventRaised += (_, _) => { };
        }
        ((IBuildEventArgsReaderNotifications)replay).StringReadDone += args =>
        {
            originals.Add(args.OriginalString);
            args.StringToBeUsed = Sanitize(args.OriginalString);
        };
        BinaryLogger logger = new() { Parameters = $"LogFile={output};OmitInitialInfo;ProjectImports=Embed" };
        try
        {
            logger.Initialize(replay);
            if (direct)
            {
                using BinaryReader binary = new(new ChunkedReadStream(bytes));
                using BuildEventArgsReader reader = new(binary, version);
                replay.Replay(reader, default);
            }
            else
            {
                replay.Replay(input);
            }
        }
        finally
        {
            logger.Shutdown();
        }
        originals.Count(s => s == command).ShouldBe(1);
        originals.Count(s => s == response).ShouldBe(1);
        originals.Count(s => s == metadata).ShouldBe(1);
        originals.ShouldNotContain("BuildResponseFile = '");
        originals.ShouldNotContain("'");
        using BuildEventArgsReader resultReader = BinaryLogReplayEventSource.OpenBuildEventsReader(output);
        resultReader.FileFormatVersion.ShouldBe(version);
        resultReader.MinimumReaderVersion.ShouldBe(version == 29 ? 29 : 18);
        List<ArchiveFile> imports = [];
        resultReader.ArchiveFileEncountered += args => imports.Add(args.ArchiveData.ToArchiveFile());
        List<BuildEventArgs> result = Drain(resultReader);
        events[0] = new TaskCommandLineEventArgs(Sanitize(command), "Csc", MessageImportance.Low);
        foreach (ITaskItem item in items)
        {
            item.ItemSpec = Sanitize(item.ItemSpec);
            ((TaskItemData)item).Metadata["Metadata"] = Sanitize(item.GetMetadata("Metadata"));
        }
        events[2] = Message(Sanitize(response));
        Snapshot(result).ShouldBe(Snapshot(events));
        imports.Single().FullPath.ShouldBe("shared.props");
        imports.Single().Content.ShouldBe("<Project><!-- \u00e9 %3b --></Project>");
        using BinaryReader wire = BinaryLogReplayEventSource.OpenReader(output);
        wire.ReadInt32().ShouldBe(version);
        wire.ReadInt32().ShouldBe(version == 29 ? 29 : 18);
        using MemoryStream body = new();
        wire.BaseStream.CopyTo(body);
        List<WireRecord> rewritten = Scan(body.ToArray());
        rewritten.Count(r => r.Kind == BinaryLogRecordKind.StringSlice).ShouldBe(version == 29 && structured && !scrub ? 2 : 0);
        if (!structured)
        {
            rewritten.Where(r => r.Kind == BinaryLogRecordKind.ItemSequence).Select(r => Convert.ToBase64String(r.Payload))
                .ShouldBe(records.Where(r => r.Kind == BinaryLogRecordKind.ItemSequence).Select(r => Convert.ToBase64String(r.Payload)));
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(16, 16)]
    [InlineData(18, 18)]
    [InlineData(28, 18)]
    [InlineData(29, 29)]
    [InlineData(30, 30)]
    [InlineData(31, 31)]
    public void DirectReaderMinimumIsTruthful(int version, int minimum)
    {
        using BinaryReader binary = new(new MemoryStream());
        using BuildEventArgsReader reader = new(binary, version);
        reader.MinimumReaderVersion.ShouldBe(minimum);
    }

    [Theory]
    [InlineData(29, 29, false, true)]
    [InlineData(29, 18, false, true)]
    [InlineData(28, 18, false, true)]
    [InlineData(31, 29, true, true)]
    [InlineData(31, 29, false, false)]
    [InlineData(29, 30, true, false)]
    [InlineData(28, 30, true, false)]
    [InlineData(30, 18, true, true)]
    [InlineData(30, 18, false, false)]
    public void FileReaderHonorsExplicitMinimum(int format, int minimum, bool forward, bool supported)
    {
        byte[] bytes = Encode((_, binary) =>
        {
            binary.Write(format);
            binary.Write(minimum);
        });
        using BinaryReader binary = new(new MemoryStream(bytes));
        if (!supported)
        {
            Should.Throw<NotSupportedException>(() => BinaryLogReplayEventSource.OpenBuildEventsReader(binary, false, forward));
            return;
        }
        using BuildEventArgsReader reader = BinaryLogReplayEventSource.OpenBuildEventsReader(binary, false, forward);
        reader.FileFormatVersion.ShouldBe(format);
        reader.MinimumReaderVersion.ShouldBe(minimum);
        reader.Read().ShouldBeNull();
    }

    private static BuildEventArgs[] SharingEvents()
    {
        string payload = new('x', 8192);
        ITaskItem[] items = Items("first", "value");
        return [new TaskCommandLineEventArgs(payload, "Csc", MessageImportance.Low), Message(Response(payload)),
            new TargetFinishedEventArgs(null, null, "Target", "project.proj", "targets", true, items),
            new TargetFinishedEventArgs(null, null, "Target", "project.proj", "targets", true, items)];
    }

    private static BuildStartedEventArgs BuildStartedWithEnvironment()
        => new("Build started", null, new Dictionary<string, string>
        {
            ["PATH"] = "recorded-path",
            ["CUSTOM_PRIVATE_VAR"] = "private-value",
            ["MSBUILD_TEST_ENVIRONMENT"] = "allowlisted-value",
        });

    private static BinaryLogger InitializeLogger(IEventSource source, Stream output, bool excludeMessages = false)
    {
        BinaryLogger logger = new()
        {
            Parameters = "LogFile=payload-sharing.binlog;OmitInitialInfo;ProjectImports=None"
                + (excludeMessages ? ";Exclude=Message" : string.Empty),
        };
        logger.Initialize(source, output);
        return logger;
    }

    private static T PrivateField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void RequireSequenceReset(ItemSequenceCache cache)
    {
        for (int i = 0; i <= ItemSequenceCache.MaximumBytes / ItemSequenceCache.MaximumSequenceBytes; i++)
        {
            byte[] bytes = new byte[ItemSequenceCache.MaximumSequenceBytes];
            BitConverter.GetBytes(i).CopyTo(bytes, 0);
            cache.TryGetOrAdd(new(bytes), out _, out _);
        }
        cache.ResetRequired.ShouldBeTrue();
    }

    private static byte[] Compress(byte[] body, int version, int minimum)
    {
        using MemoryStream stream = new();
        using (BinaryWriter binary = new(new GZipStream(stream, CompressionLevel.Optimal)))
        {
            binary.Write(version);
            binary.Write(minimum);
            binary.Write(body);
        }
        return stream.ToArray();
    }

    private static byte[] ReadBody(byte[] log, int version, int minimum)
    {
        using BinaryReader binary = BinaryLogReplayEventSource.OpenReader(new MemoryStream(log));
        binary.ReadInt32().ShouldBe(version);
        binary.ReadInt32().ShouldBe(minimum);
        using MemoryStream body = new();
        binary.BaseStream.CopyTo(body);
        return body.ToArray();
    }

    private static ITaskItem[] Items(string first, string metadata)
        => Enumerable.Range(0, 16).Select(i => (ITaskItem)new TaskItemData(i == 0 ? first : $"item-{i}-%3b-\u00e9",
            new Dictionary<string, string> { ["Metadata"] = metadata })).ToArray();
    private static BuildMessageEventArgs Message(string? text) => new(text, null, null, MessageImportance.Low);
    private static string Response(string payload) => "BuildResponseFile = '" + payload + "'";
    private static TaskParameterEventArgs Parameter(IList? items, bool metadata = true)
        => new(TaskParameterMessageKind.TaskInput, null, null, "Items", items, metadata, DateTime.MinValue);
    private static string[] ItemSnapshot(IEnumerable items)
        => items.Cast<ITaskItem>().Select(item => item.ItemSpec + "|" + item.GetMetadata("Metadata")).ToArray();
    private static string[] Snapshot(IEnumerable<BuildEventArgs> events)
        => events.Select(e => e.GetType().Name + "|" + e.Message + "|" + (e switch
        {
            TaskParameterEventArgs parameter => string.Join("\n", ItemSnapshot(parameter.Items)),
            TargetFinishedEventArgs target => string.Join("\n", ItemSnapshot(target.TargetOutputs)),
            TaskCommandLineEventArgs command => command.CommandLine,
            BuildWarningEventArgs warning => $"{warning.Code}|{warning.File}|{warning.LineNumber}|{warning.ColumnNumber}|{warning.EndLineNumber}|{warning.EndColumnNumber}",
            BuildErrorEventArgs error => $"{error.Code}|{error.File}|{error.LineNumber}|{error.ColumnNumber}|{error.EndLineNumber}|{error.EndColumnNumber}",
            ProjectImportedEventArgs import => $"{import.ProjectFile}|{import.ImportedProjectFile}|{import.LineNumber}|{import.ColumnNumber}",
            _ => string.Empty,
        })).ToArray();

    private static byte[] Serialize(IEnumerable<BuildEventArgs> events, Action<string>? embed = null, bool enablePayloadSharing = true, bool preserveBuildEnvironment = false)
        => Encode((writer, _) =>
        {
            writer.EmbedFile += embed;
            foreach (BuildEventArgs e in events)
            {
                writer.Write(e);
            }
            using MemoryStream archive = new();
            using (ZipArchive zip = new(archive, ZipArchiveMode.Create, leaveOpen: true))
            {
                using StreamWriter entry = new(zip.CreateEntry("shared.props").Open(), new UTF8Encoding(false));
                entry.Write("<Project><!-- \u00e9 %3b --></Project>");
            }
            archive.Position = 0;
            writer.WriteBlob(BinaryLogRecordKind.ProjectImportArchive, archive);
        }, enablePayloadSharing, preserveBuildEnvironment);

    private static byte[] Encode(Action<BuildEventArgsWriter, BinaryWriter> write, bool enablePayloadSharing = true, bool preserveBuildEnvironment = false)
    {
        using MemoryStream stream = new();
        using BinaryWriter binary = new(stream, Encoding.UTF8, leaveOpen: true);
        write(new BuildEventArgsWriter(binary, enablePayloadSharing, preserveBuildEnvironment), binary);
        stream.WriteByte((byte)BinaryLogRecordKind.EndOfFile);
        return stream.ToArray();
    }

    private static List<BuildEventArgs> Read(byte[] bytes, Action<BuildEventArgsReader>? configure = null)
    {
        using BinaryReader binary = new(new ChunkedReadStream(bytes));
        using BuildEventArgsReader reader = new(binary, BinaryLogger.PayloadSharingFileFormatVersion);
        configure?.Invoke(reader);
        return Drain(reader);
    }

    private static List<BuildEventArgs> Drain(BuildEventArgsReader reader)
    {
        List<BuildEventArgs> events = [];
        while (reader.Read() is BuildEventArgs e)
        {
            events.Add(e);
        }
        return events;
    }

    private static byte[] RawRewrite(byte[] bytes)
        => Encode((writer, _) =>
        {
            using BinaryReader binary = new(new ChunkedReadStream(bytes));
            using BuildEventArgsReader reader = new(binary, BinaryLogger.PayloadSharingFileFormatVersion);
            reader.StringReadDone += args => writer.WriteStringRecord(args.StringToBeUsed);
            reader.EmbeddedContentRead += args => writer.WriteBlob(args.ContentKind, args.ContentStream);
            BuildEventArgsReader.RawRecord record;
            while ((record = reader.ReadRaw()).RecordKind != BinaryLogRecordKind.EndOfFile)
            {
                writer.WriteBlob(record.RecordKind, record.Stream);
            }
        });

    private sealed record WireRecord(BinaryLogRecordKind Kind, int Start, byte[] Payload);

    private static List<WireRecord> Scan(byte[] bytes)
    {
        using MemoryStream stream = new(bytes);
        using BinaryReader reader = new(stream);
        List<WireRecord> records = [];
        while (true)
        {
            int start = (int)stream.Position;
            BinaryLogRecordKind kind = (BinaryLogRecordKind)reader.Read7BitEncodedInt();
            if (kind == BinaryLogRecordKind.EndOfFile)
            {
                stream.Position.ShouldBe(stream.Length);
                return records;
            }
            byte[] payload = [];
            if (kind == BinaryLogRecordKind.String)
            {
                reader.ReadString();
            }
            else if (kind == BinaryLogRecordKind.StringSlice)
            {
                reader.Read7BitEncodedInt();
                reader.Read7BitEncodedInt();
                reader.Read7BitEncodedInt();
                reader.ReadString();
                reader.ReadString();
            }
            else
            {
                int length = reader.Read7BitEncodedInt();
                payload = reader.ReadBytes(length);
                payload.Length.ShouldBe(length);
            }
            records.Add(new(kind, start, payload));
        }
    }

    private static void WriteInts(BinaryWriter writer, params int[] values)
    {
        foreach (int value in values)
        {
            writer.Write7BitEncodedInt(value);
        }
    }

    private sealed class SinglePassItems(object[] items) : IEnumerable
    {
        internal int Enumerations { get; private set; }
        public IEnumerator GetEnumerator()
        {
            (++Enumerations).ShouldBe(1);
            return items.GetEnumerator();
        }
    }

    private sealed class CountingItemData : IItemData
    {
        internal int IncludeReads { get; private set; }
        internal int MetadataReads { get; private set; }
        public string EvaluatedInclude
        {
            get
            {
                IncludeReads++;
                return "data";
            }
        }
        public IEnumerable<KeyValuePair<string, string>> EnumerateMetadata()
        {
            MetadataReads++;
            return [new("Metadata", "value%3b")];
        }
    }

    private sealed class CountingTaskItem : ITaskItem
    {
        internal int MetadataReads { get; private set; }
        public string ItemSpec { get; set; } = "custom";
        public int MetadataCount => 1;
        public ICollection MetadataNames => new[] { "Metadata" };
        public string GetMetadata(string name) => name == "Metadata" ? "value%3b" : string.Empty;
        public IDictionary CloneCustomMetadata()
        {
            MetadataReads++;
            return new Dictionary<string, string> { ["Metadata"] = "value%3b" };
        }
        public void SetMetadata(string name, string value) => throw new NotSupportedException();
        public void RemoveMetadata(string name) => throw new NotSupportedException();
        public void CopyMetadataTo(ITaskItem destinationItem) => throw new NotSupportedException();
    }

    private sealed class FailingWriteStream : MemoryStream
    {
        public bool FailWrite { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailWrite)
            {
                throw new IOException("Write failed.");
            }

            base.Write(buffer, offset, count);
        }

#if NET
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailWrite)
            {
                throw new IOException("Write failed.");
            }

            base.Write(buffer);
        }
#endif
    }

    private sealed class ChunkedReadStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 7));
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
