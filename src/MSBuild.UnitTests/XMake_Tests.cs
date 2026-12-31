// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using Microsoft.Build.CommandLine;
using Microsoft.Build.CommandLine.Experimental;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Framework;
using Microsoft.Build.Framework.Telemetry;
using Microsoft.Build.Logging;
using Microsoft.Build.Shared;
using Microsoft.Build.Tasks;
using Microsoft.Build.UnitTests.Shared;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests
{
    public class XMakeAppTests : IDisposable
    {
        public static TheoryData<string, MessageImportance> MinimumMessageImportanceTestData
        {
            get
            {
                var data = new TheoryData<string, MessageImportance>
                {
                    { "/v:diagnostic /tl:off", MessageImportance.Low },
                    { "/v:detailed /tl:off", MessageImportance.Low },
                    { "/v:normal /tl:off", MessageImportance.Normal },
                    { "/v:minimal /tl:off", MessageImportance.High },
                    { "/v:quiet /tl:off", MessageImportance.High - 1 },
                    { "/v:diagnostic /bl", MessageImportance.Low },
                    { "/v:detailed /bl", MessageImportance.Low },
                    { "/v:normal /bl", MessageImportance.Low }, // v:normal but with binary logger so everything must be logged
                    { "/v:minimal /bl", MessageImportance.Low }, // v:minimal but with binary logger so everything must be logged
                    { "/v:quiet /bl", MessageImportance.Low }, // v:quiet but with binary logger so everything must be logged
                    { "/v:diagnostic /check", MessageImportance.Low },
                    { "/v:detailed /check", MessageImportance.Low },
                    { "/v:normal /check", MessageImportance.Normal },
                    { "/v:minimal /check", MessageImportance.High },
                    { "/v:quiet /check", MessageImportance.High },
                    { "/v:diagnostic /tl:on", MessageImportance.High },
                    { "/v:detailed /tl:on", MessageImportance.High },
                    { "/v:normal /tl:on", MessageImportance.High },
                    { "/v:minimal /tl:on", MessageImportance.High },
                    { "/v:quiet /tl:on", MessageImportance.High - 1 }
                };

                return data;
            }
        }

        private static string GenerateMessageImportanceProjectFile(MessageImportance expectedMinimumMessageImportance)
        {
            return ObjectModelHelpers.CleanupFileContents($"<Project>\n"
                + $"  <UsingTask TaskName=\"{typeof(MessageImportanceCheckingTask).FullName}\" AssemblyFile=\"{Assembly.GetExecutingAssembly().Location}\"/>\n"
                + $"  <Target Name=\"CheckMessageImportance\">\n"
                + $"    <MessageImportanceCheckingTask ExpectedMinimumMessageImportance=\"{(int)expectedMinimumMessageImportance}\" />\n"
                + $"  </Target>\n"
                + "</Project>");
        }

        private readonly ITestOutputHelper _output;
        private readonly TestEnvironment _env;

        public XMakeAppTests(ITestOutputHelper output)
        {
            _output = output;
            _env = TestEnvironment.Create(_output);
        }

        private static string TestAssetsRootPath { get; } = Path.Combine(Path.Combine(Path.GetDirectoryName(typeof(XMakeAppTests).Assembly.Location) ?? AppContext.BaseDirectory), "TestAssets");

        private const string AutoResponseFileName = "MSBuild.rsp";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BuildTelemetryTracksResponseFileUsage(bool useResponseFile)
        {
            string responseFile = _env.CreateFile("telemetry.rsp", "/help").Path;
            string[] commandLine = useResponseFile
                ? [BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, "-noAutoResponse", $"@\"{responseFile}\""]
                : [BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, "-noAutoResponse", "/help"];

            KnownTelemetry.PartialBuildTelemetry = new BuildTelemetry();
            try
            {
                MSBuildApp.Execute(commandLine).ShouldBe(MSBuildApp.ExitType.Success);
                KnownTelemetry.PartialBuildTelemetry.ShouldNotBeNull();
                KnownTelemetry.PartialBuildTelemetry!.ResponseFileUsed.ShouldBe(useResponseFile);
            }
            finally
            {
                KnownTelemetry.PartialBuildTelemetry = null;
            }
        }

        [Fact]
        public void GatherCommandLineSwitchesTwoProperties()
        {
            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();

            parser.GatherCommandLineSwitches(["/p:a=b", "/p:c=d"], switches);

            string[] parameters = switches[CommandLineSwitches.ParameterizedSwitch.Property];
            parameters[0].ShouldBe("a=b");
            parameters[1].ShouldBe("c=d");
        }

        [Fact]
        public void GatherCommandLineSwitchesAnyDash()
        {
            var switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();

            parser.GatherCommandLineSwitches(["-p:a=b", "--p:maxcpucount=8"], switches);

            string[] parameters = switches[CommandLineSwitches.ParameterizedSwitch.Property];
            parameters[0].ShouldBe("a=b");
            parameters[1].ShouldBe("maxcpucount=8");
        }

        [Fact]
        public void GatherCommandLineSwitchesMaxCpuCountWithArgument()
        {
            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();

            parser.GatherCommandLineSwitches(["/m:2"], switches);

            string[] parameters = switches[CommandLineSwitches.ParameterizedSwitch.MaxCPUCount];
            parameters[0].ShouldBe("2");
            parameters.Length.ShouldBe(1);

            switches.HaveErrors().ShouldBeFalse();
        }

        [Fact]
        public void GatherCommandLineSwitchesMaxCpuCountWithoutArgument()
        {
            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();

            parser.GatherCommandLineSwitches(["/m:3", "/m"], switches);

            string[] parameters = switches[CommandLineSwitches.ParameterizedSwitch.MaxCPUCount];
            parameters[1].ShouldBe(Convert.ToString(NativeMethodsShared.GetLogicalCoreCount()));
            parameters.Length.ShouldBe(2);

            switches.HaveErrors().ShouldBeFalse();
        }

        /// <summary>
        ///  /m: should be an error, unlike /m:1 and /m
        /// </summary>
        [Fact]
        public void GatherCommandLineSwitchesMaxCpuCountWithoutArgumentButWithColon()
        {
            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();

            parser.GatherCommandLineSwitches(["/m:"], switches);

            string[] parameters = switches[CommandLineSwitches.ParameterizedSwitch.MaxCPUCount];
            parameters.Length.ShouldBe(0);

            switches.HaveErrors().ShouldBeTrue();
        }

        /*
         * Quoting Rules:
         *
         * A string is considered quoted if it is enclosed in double-quotes. A double-quote can be escaped with a backslash, or it
         * is automatically escaped if it is the last character in an explicitly terminated quoted string. A backslash itself can
         * be escaped with another backslash IFF it precedes a double-quote, otherwise it is interpreted literally.
         *
         * e.g.
         *      abc"cde"xyz         --> "cde" is quoted
         *      abc"xyz             --> "xyz" is quoted (the terminal double-quote is assumed)
         *      abc"xyz"            --> "xyz" is quoted (the terminal double-quote is explicit)
         *
         *      abc\"cde"xyz        --> "xyz" is quoted (the terminal double-quote is assumed)
         *      abc\\"cde"xyz       --> "cde" is quoted
         *      abc\\\"cde"xyz      --> "xyz" is quoted (the terminal double-quote is assumed)
         *
         *      abc"""xyz           --> """ is quoted
         *      abc""""xyz          --> """ and "xyz" are quoted (the terminal double-quote is assumed)
         *      abc"""""xyz         --> """ is quoted
         *      abc""""""xyz        --> """ and """ are quoted
         *      abc"cde""xyz        --> "cde"" is quoted
         *      abc"xyz""           --> "xyz"" is quoted (the terminal double-quote is explicit)
         *
         *      abc""xyz            --> nothing is quoted
         *      abc""cde""xyz       --> nothing is quoted
         */

        [Fact]
        public void SplitUnquotedTest()
        {
            // nothing quoted
            var sa = QuotingUtilities.SplitUnquoted("abcdxyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abcdxyz");

            // nothing quoted
            sa = QuotingUtilities.SplitUnquoted("abcc dxyz");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abcc");
            sa[1].ShouldBe("dxyz");

            // nothing quoted
            sa = QuotingUtilities.SplitUnquoted("abcc;dxyz", ';');
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abcc");
            sa[1].ShouldBe("dxyz");

            // nothing quoted
            sa = QuotingUtilities.SplitUnquoted("abc,c;dxyz", ';', ',');
            sa.Count.ShouldBe(3);
            sa[0].ShouldBe("abc");
            sa[1].ShouldBe("c");
            sa[2].ShouldBe("dxyz");

            // nothing quoted
            sa = QuotingUtilities.SplitUnquoted("abc,c;dxyz", 2, false, false, out var emptySplits, ';', ',');
            emptySplits.ShouldBe(0);
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc");
            sa[1].ShouldBe("c;dxyz");

            // nothing quoted
            sa = QuotingUtilities.SplitUnquoted("abc,,;dxyz", int.MaxValue, false, false, out emptySplits, ';', ',');
            emptySplits.ShouldBe(2);
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc");
            sa[1].ShouldBe("dxyz");

            // nothing quoted
            sa = QuotingUtilities.SplitUnquoted("abc,,;dxyz", int.MaxValue, true, false, out emptySplits, ';', ',');
            emptySplits.ShouldBe(0);
            sa.Count.ShouldBe(4);
            sa[0].ShouldBe("abc");
            sa[1].ShouldBe(string.Empty);
            sa[2].ShouldBe(string.Empty);
            sa[3].ShouldBe("dxyz");

            // "c d" is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"c d\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"c d\"xyz");

            // "x z" is quoted (the terminal double-quote is assumed)
            sa = QuotingUtilities.SplitUnquoted("abc\"x z");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"x z");

            // "x z" is quoted (the terminal double-quote is explicit)
            sa = QuotingUtilities.SplitUnquoted("abc\"x z\"");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"x z\"");

            // "x z" is quoted (the terminal double-quote is assumed)
            sa = QuotingUtilities.SplitUnquoted("abc\\\"cde\"x z");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\\\"cde\"x z");

            // "x z" is quoted (the terminal double-quote is assumed)
            // "c e" is not quoted
            sa = QuotingUtilities.SplitUnquoted("abc\\\"c e\"x z");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\\\"c");
            sa[1].ShouldBe("e\"x z");

            // "c e" is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\\\\\"c e\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\\\\\"c e\"xyz");

            // "c e" is quoted
            // "x z" is not quoted
            sa = QuotingUtilities.SplitUnquoted("abc\\\\\"c e\"x z");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\\\\\"c e\"x");
            sa[1].ShouldBe("z");

            // "x z" is quoted (the terminal double-quote is assumed)
            sa = QuotingUtilities.SplitUnquoted("abc\\\\\\\"cde\"x z");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\\\\\\\"cde\"x z");

            // "xyz" is quoted (the terminal double-quote is assumed)
            // "c e" is not quoted
            sa = QuotingUtilities.SplitUnquoted("abc\\\\\\\"c e\"x z");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\\\\\\\"c");
            sa[1].ShouldBe("e\"x z");

            // """ is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"\"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"\"\"xyz");

            // " "" is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\" \"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\" \"\"xyz");

            // "x z" is quoted (the terminal double-quote is assumed)
            sa = QuotingUtilities.SplitUnquoted("abc\"\" \"x z");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\"\"");
            sa[1].ShouldBe("\"x z");

            // " "" and "xyz" are quoted (the terminal double-quote is assumed)
            sa = QuotingUtilities.SplitUnquoted("abc\" \"\"\"x z");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\" \"\"\"x z");

            // """ is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"\"\"\"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"\"\"\"\"xyz");

            // """ is quoted
            // "x z" is not quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"\"\"\"\"x z");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\"\"\"\"\"x");
            sa[1].ShouldBe("z");

            // " "" is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\" \"\"\"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\" \"\"\"\"xyz");

            // """ and """ are quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"\"\"\"\"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"\"\"\"\"\"xyz");

            // " "" and " "" are quoted
            sa = QuotingUtilities.SplitUnquoted("abc\" \"\"\" \"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\" \"\"\" \"\"xyz");

            // """ and """ are quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"\"\" \"\"\"xyz");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\"\"\"");
            sa[1].ShouldBe("\"\"\"xyz");

            // """ and """ are quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"\"\" \"\"\"x z");
            sa.Count.ShouldBe(3);
            sa[0].ShouldBe("abc\"\"\"");
            sa[1].ShouldBe("\"\"\"x");
            sa[2].ShouldBe("z");

            // "c e"" is quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"c e\"\"xyz");
            sa.Count.ShouldBe(1);
            sa[0].ShouldBe("abc\"c e\"\"xyz");

            // "c e"" is quoted
            // "x z" is not quoted
            sa = QuotingUtilities.SplitUnquoted("abc\"c e\"\"x z");
            sa.Count.ShouldBe(2);
            sa[0].ShouldBe("abc\"c e\"\"x");
            sa[1].ShouldBe("z");

            // nothing is quoted
            sa = QuotingUtilities.SplitUnquoted("a c\"\"x z");
            sa.Count.ShouldBe(3);
            sa[0].ShouldBe("a");
            sa[1].ShouldBe("c\"\"x");
            sa[2].ShouldBe("z");

            // nothing is quoted
            sa = QuotingUtilities.SplitUnquoted("a c\"\"c e\"\"x z");
            sa.Count.ShouldBe(4);
            sa[0].ShouldBe("a");
            sa[1].ShouldBe("c\"\"c");
            sa[2].ShouldBe("e\"\"x");
            sa[3].ShouldBe("z");
        }

        [Fact]
        public void UnquoteTest()
        {
            // "cde" is quoted
            QuotingUtilities.Unquote("abc\"cde\"xyz", out var doubleQuotesRemoved).ShouldBe("abccdexyz");
            doubleQuotesRemoved.ShouldBe(2);

            // "xyz" is quoted (the terminal double-quote is assumed)
            QuotingUtilities.Unquote("abc\"xyz", out doubleQuotesRemoved).ShouldBe("abcxyz");
            doubleQuotesRemoved.ShouldBe(1);

            // "xyz" is quoted (the terminal double-quote is explicit)
            QuotingUtilities.Unquote("abc\"xyz\"", out doubleQuotesRemoved).ShouldBe("abcxyz");
            doubleQuotesRemoved.ShouldBe(2);

            // "xyz" is quoted (the terminal double-quote is assumed)
            QuotingUtilities.Unquote("abc\\\"cde\"xyz", out doubleQuotesRemoved).ShouldBe("abc\"cdexyz");
            doubleQuotesRemoved.ShouldBe(1);

            // "cde" is quoted
            QuotingUtilities.Unquote("abc\\\\\"cde\"xyz", out doubleQuotesRemoved).ShouldBe("abc\\cdexyz");
            doubleQuotesRemoved.ShouldBe(2);

            // "xyz" is quoted (the terminal double-quote is assumed)
            QuotingUtilities.Unquote("abc\\\\\\\"cde\"xyz", out doubleQuotesRemoved).ShouldBe("abc\\\"cdexyz");
            doubleQuotesRemoved.ShouldBe(1);

            // """ is quoted
            QuotingUtilities.Unquote("abc\"\"\"xyz", out doubleQuotesRemoved).ShouldBe("abc\"xyz");
            doubleQuotesRemoved.ShouldBe(2);

            // """ and "xyz" are quoted (the terminal double-quote is assumed)
            QuotingUtilities.Unquote("abc\"\"\"\"xyz", out doubleQuotesRemoved).ShouldBe("abc\"xyz");
            doubleQuotesRemoved.ShouldBe(3);

            // """ is quoted
            QuotingUtilities.Unquote("abc\"\"\"\"\"xyz", out doubleQuotesRemoved).ShouldBe("abc\"xyz");
            doubleQuotesRemoved.ShouldBe(4);

            // """ and """ are quoted
            QuotingUtilities.Unquote("abc\"\"\"\"\"\"xyz", out doubleQuotesRemoved).ShouldBe("abc\"\"xyz");
            doubleQuotesRemoved.ShouldBe(4);

            // "cde"" is quoted
            QuotingUtilities.Unquote("abc\"cde\"\"xyz", out doubleQuotesRemoved).ShouldBe("abccde\"xyz");
            doubleQuotesRemoved.ShouldBe(2);

            // "xyz"" is quoted (the terminal double-quote is explicit)
            QuotingUtilities.Unquote("abc\"xyz\"\"", out doubleQuotesRemoved).ShouldBe("abcxyz\"");
            doubleQuotesRemoved.ShouldBe(2);

            // nothing is quoted
            QuotingUtilities.Unquote("abc\"\"xyz", out doubleQuotesRemoved).ShouldBe("abcxyz");
            doubleQuotesRemoved.ShouldBe(2);

            // nothing is quoted
            QuotingUtilities.Unquote("abc\"\"cde\"\"xyz", out doubleQuotesRemoved).ShouldBe("abccdexyz");
            doubleQuotesRemoved.ShouldBe(4);
        }

        [Fact]
        public void ExtractSwitchParametersTest()
        {
            string commandLineArg = "\"/p:foo=\"bar";
            string unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out var doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":\"foo=\"bar");
            doubleQuotesRemovedFromArg.ShouldBe(2);

            commandLineArg = "\"/p:foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(2);

            commandLineArg = "/p:foo=bar";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(0);

            commandLineArg = "\"\"/p:foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":foo=bar\"");
            doubleQuotesRemovedFromArg.ShouldBe(3);

            // this test is totally unreal -- we'd never attempt to extract switch parameters if the leading character is not a
            // switch indicator (either '-' or '/') -- here the leading character is a double-quote
            commandLineArg = "\"\"\"/p:foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "/p", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":foo=bar\"");
            doubleQuotesRemovedFromArg.ShouldBe(3);

            commandLineArg = "\"/pr\"operty\":foo=bar";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "property", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(3);

            commandLineArg = "\"/pr\"op\"\"erty\":foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "property", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(6);

            commandLineArg = "/p:\"foo foo\"=\"bar bar\";\"baz=onga\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 1).ShouldBe(":\"foo foo\"=\"bar bar\";\"baz=onga\"");
            doubleQuotesRemovedFromArg.ShouldBe(6);
        }

        [Fact]
        public void ExtractSwitchParametersTestDoubleDash()
        {
            var commandLineArg = "\"--p:foo=\"bar";
            var unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out var doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":\"foo=\"bar");
            doubleQuotesRemovedFromArg.ShouldBe(2);

            commandLineArg = "\"--p:foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(2);

            commandLineArg = "--p:foo=bar";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(0);

            commandLineArg = "\"\"--p:foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":foo=bar\"");
            doubleQuotesRemovedFromArg.ShouldBe(3);

            commandLineArg = "\"--pr\"operty\":foo=bar";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "property", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(3);

            commandLineArg = "\"--pr\"op\"\"erty\":foo=bar\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "property", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":foo=bar");
            doubleQuotesRemovedFromArg.ShouldBe(6);

            commandLineArg = "--p:\"foo foo\"=\"bar bar\";\"baz=onga\"";
            unquotedCommandLineArg = QuotingUtilities.Unquote(commandLineArg, out doubleQuotesRemovedFromArg);
            CommandLineParser.ExtractSwitchParameters(commandLineArg, unquotedCommandLineArg, doubleQuotesRemovedFromArg, "p", unquotedCommandLineArg.IndexOf(':'), 2).ShouldBe(":\"foo foo\"=\"bar bar\";\"baz=onga\"");
            doubleQuotesRemovedFromArg.ShouldBe(6);
        }

        [Fact]
        public void GetLengthOfSwitchIndicatorTest()
        {
            var commandLineSwitchWithSlash = "/Switch";
            var commandLineSwitchWithSingleDash = "-Switch";
            var commandLineSwitchWithDoubleDash = "--Switch";

            var commandLineSwitchWithNoneOrIncorrectIndicator = "zSwitch";

            CommandLineParser.GetLengthOfSwitchIndicator(commandLineSwitchWithSlash).ShouldBe(1);
            CommandLineParser.GetLengthOfSwitchIndicator(commandLineSwitchWithSingleDash).ShouldBe(1);
            CommandLineParser.GetLengthOfSwitchIndicator(commandLineSwitchWithDoubleDash).ShouldBe(2);

            CommandLineParser.GetLengthOfSwitchIndicator(commandLineSwitchWithNoneOrIncorrectIndicator).ShouldBe(0);
        }

        [Theory]
        [InlineData("-?")]
        [InlineData("-h")]
        [InlineData("--help")]
        [InlineData(@"/h")]
        public void Help(string indicator)
        {
            MSBuildApp.Execute([@"c:\bin\msbuild.exe", indicator])
            .ShouldBe(MSBuildApp.ExitType.Success);
        }

        [Fact]
        public void VersionSwitch()
        {
            using TestEnvironment env = TestEnvironment.Create();

            List<string> cmdLine = new()
            {
                "-nologo",
                "-version"
            };

            using Process process = new()
            {
                StartInfo =
                {
                    FileName = RunnerUtilities.PathToCurrentlyRunningMsBuildExe,
                    Arguments = string.Join(" ", cmdLine),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                },
            };

            process.Start();
            process.WaitForExit();
            process.ExitCode.ShouldBe(0);

            string output = process.StandardOutput.ReadToEnd();
            output.EndsWith(Environment.NewLine, StringComparison.Ordinal).ShouldBeTrue();

            process.Close();
        }

        [Fact]
        public void ErrorCommandLine()
        {
            string oldValueForMSBuildLoadMicrosoftTargetsReadOnly = Environment.GetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly");

            MSBuildApp.Execute([@"c:\bin\msbuild.exe", "-junk"]).ShouldBe(MSBuildApp.ExitType.SwitchError);
            MSBuildApp.Execute([@"msbuild.exe", "-t"]).ShouldBe(MSBuildApp.ExitType.SwitchError);
            MSBuildApp.Execute([@"msbuild.exe", "@bogus.rsp"]).ShouldBe(MSBuildApp.ExitType.InitializationError);

            Environment.SetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly", oldValueForMSBuildLoadMicrosoftTargetsReadOnly);
        }

        [Theory]
        [InlineData("-p:Configuration", "MSB1086: No value was given for property \"Configuration\" defined on the command line.")]
        [InlineData("-rp:Configuration", "MSB1086: No value was given for property \"Configuration\" defined on the command line.")]
        [InlineData("-p:=Debug", "MSB1006: Property is not valid.")]
        public void PropertySwitchReportsInvalidAssignment(string propertySwitch, string expectedError)
        {
            _env.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "en-US");
            string project = _env.CreateTestProjectWithFiles("project.proj", "<Project />").ProjectFile;

            string output = RunnerUtilities.ExecMSBuild($"\"{project}\" {propertySwitch}", out bool successfulExit, _output);

            successfulExit.ShouldBeFalse();
            output.ShouldContain(expectedError);
        }

        [Fact]
        public void ValidVerbosities()
        {
            MSBuildApp.ProcessVerbositySwitch("Q").ShouldBe(LoggerVerbosity.Quiet);
            MSBuildApp.ProcessVerbositySwitch("quiet").ShouldBe(LoggerVerbosity.Quiet);
            MSBuildApp.ProcessVerbositySwitch("m").ShouldBe(LoggerVerbosity.Minimal);
            MSBuildApp.ProcessVerbositySwitch("minimal").ShouldBe(LoggerVerbosity.Minimal);
            MSBuildApp.ProcessVerbositySwitch("N").ShouldBe(LoggerVerbosity.Normal);
            MSBuildApp.ProcessVerbositySwitch("normal").ShouldBe(LoggerVerbosity.Normal);
            MSBuildApp.ProcessVerbositySwitch("d").ShouldBe(LoggerVerbosity.Detailed);
            MSBuildApp.ProcessVerbositySwitch("detailed").ShouldBe(LoggerVerbosity.Detailed);
            MSBuildApp.ProcessVerbositySwitch("diag").ShouldBe(LoggerVerbosity.Diagnostic);
            MSBuildApp.ProcessVerbositySwitch("DIAGNOSTIC").ShouldBe(LoggerVerbosity.Diagnostic);
        }

        [Fact]
        public void InvalidVerbosity()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ProcessVerbositySwitch("loquacious");
            });
        }

        [Fact]
        public void ValidMaxCPUCountSwitch()
        {
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "1" }).ShouldBe(1);
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "2" }).ShouldBe(2);
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "3" }).ShouldBe(3);
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "4" }).ShouldBe(4);
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "8" }).ShouldBe(8);
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "63" }).ShouldBe(63);

            // Should pick last value
            MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "8", "4" }).ShouldBe(4);
        }

        [Fact]
        public void InvalidMaxCPUCountSwitch1()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "-1" });
            });
        }

        [Fact]
        public void InvalidMaxCPUCountSwitch2()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "0" });
            });
        }

        [Fact]
        public void InvalidMaxCPUCountSwitch3()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "foo" });
            });
        }

        [Fact]
        public void ValidNodeModeSwitch_Integers()
        {
            MSBuildApp.ParseNodeMode("1").ShouldBe(NodeMode.OutOfProcNode);
            MSBuildApp.ParseNodeMode("2").ShouldBe(NodeMode.OutOfProcTaskHostNode);
            MSBuildApp.ParseNodeMode("3").ShouldBe(NodeMode.OutOfProcRarNode);
            MSBuildApp.ParseNodeMode("8").ShouldBe(NodeMode.OutOfProcServerNode);
        }

        [Fact]
        public void ValidNodeModeSwitch_EnumNames()
        {
            MSBuildApp.ParseNodeMode("OutOfProcNode").ShouldBe(NodeMode.OutOfProcNode);
            MSBuildApp.ParseNodeMode("outofprocnode").ShouldBe(NodeMode.OutOfProcNode);
            MSBuildApp.ParseNodeMode("OUTOFPROCNODE").ShouldBe(NodeMode.OutOfProcNode);
            MSBuildApp.ParseNodeMode("OutOfProcTaskHostNode").ShouldBe(NodeMode.OutOfProcTaskHostNode);
            MSBuildApp.ParseNodeMode("outofproctaskhostnode").ShouldBe(NodeMode.OutOfProcTaskHostNode);
            MSBuildApp.ParseNodeMode("OutOfProcRarNode").ShouldBe(NodeMode.OutOfProcRarNode);
            MSBuildApp.ParseNodeMode("outofprocrarnode").ShouldBe(NodeMode.OutOfProcRarNode);
            MSBuildApp.ParseNodeMode("OutOfProcServerNode").ShouldBe(NodeMode.OutOfProcServerNode);
            MSBuildApp.ParseNodeMode("outofprocservernode").ShouldBe(NodeMode.OutOfProcServerNode);
        }

        [Fact]
        public void InvalidNodeModeSwitch_InvalidInteger()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ParseNodeMode("4");
            });
        }

        [Fact]
        public void InvalidNodeModeSwitch_NegativeInteger()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ParseNodeMode("-1");
            });
        }

        [Fact]
        public void InvalidNodeModeSwitch_InvalidString()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ParseNodeMode("InvalidMode");
            });
        }

        [Fact]
        public void InvalidNodeModeSwitch_EmptyString()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                MSBuildApp.ParseNodeMode("");
            });
        }

        [Fact]
        public void TheEntryProcessAndTheServerNodeOwnTheTelemetrySession()
        {
            // A process that wasn't started with a node mode is the entry process.
            MSBuildApp.OwnsProcessTelemetrySession(null).ShouldBeTrue();
            MSBuildApp.OwnsProcessTelemetrySession(NodeMode.OutOfProcServerNode).ShouldBeTrue();
        }

        [Fact]
        public void NodesThatDoNotReportBuildsDoNotOwnTheTelemetrySession()
        {
            MSBuildApp.OwnsProcessTelemetrySession(NodeMode.OutOfProcNode).ShouldBeFalse();
            MSBuildApp.OwnsProcessTelemetrySession(NodeMode.OutOfProcTaskHostNode).ShouldBeFalse();
            MSBuildApp.OwnsProcessTelemetrySession(NodeMode.OutOfProcRarNode).ShouldBeFalse();
        }

        [Fact]
        public void InvalidMaxCPUCountSwitch4()
        {
            Should.Throw<CommandLineSwitchException>(() =>
            {
                // Too big
                MSBuildApp.ProcessMaxCPUCountSwitch(new[] { "1025" });
            });
        }

        [Fact]
        public void GetPropertyWithInvalidProjectThrowsInvalidProjectFileExceptionNotInternalError()
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFile project = env.CreateFile("testProject.csproj", "Project");
            string result = RunnerUtilities.ExecMSBuild($" {project.Path} -getProperty:Foo", out bool success);
            success.ShouldBeFalse();
            result.ShouldContain("MSB4025");
            result.ShouldNotContain("MSB1025");
        }

        [Theory]
        [InlineData("-getProperty:Foo;Bar", true, "EvalValue", false, false, false, true, false)]
        [InlineData("-getProperty:Foo;Bar -t:Build", true, "TargetValue", false, false, false, true, false)]
        [InlineData("-getItem:MyItem", false, "", true, false, false, true, false)]
        [InlineData("-getItem:MyItem -t:Build", false, "", true, true, false, true, false)]
        [InlineData("-getItem:WrongItem -t:Build", false, "", false, false, false, true, false)]
        [InlineData("-getProperty:Foo;Bar -getItem:MyItem -t:Build", true, "TargetValue", true, true, false, true, false)]
        [InlineData("-getProperty:Foo;Bar -getItem:MyItem", true, "EvalValue", true, false, false, true, false)]
        [InlineData("-getProperty:Foo;Bar -getTargetResult:MyTarget", true, "TargetValue", false, false, true, true, false)]
        [InlineData("-getProperty:Foo;Bar", true, "EvalValue", false, false, false, false, false)]
        [InlineData("-getProperty:Foo;Bar -t:Build", true, "TargetValue", false, false, false, false, false)]
        [InlineData("-getItem:MyItem", false, "", true, false, false, false, false)]
        [InlineData("-getItem:MyItem -t:Build", false, "", true, true, false, false, false)]
        [InlineData("-getItem:WrongItem -t:Build", false, "", false, false, false, false, false)]
        [InlineData("-getProperty:Foo;Bar -getItem:MyItem -t:Build", true, "TargetValue", true, true, false, false, false)]
        [InlineData("-getProperty:Foo;Bar -getItem:MyItem", true, "EvalValue", true, false, false, false, false)]
        [InlineData("-getProperty:Foo;Bar -getTargetResult:MyTarget", true, "TargetValue", false, false, true, false, false)]
        [InlineData("-getTargetResult:Restore", false, "", false, false, false, false, true)]
        public void ExecuteAppWithGetPropertyItemAndTargetResult(
            string extraSwitch,
            bool fooPresent,
            string fooResult,
            bool itemIncludesAlwaysThere,
            bool itemIncludesTargetItem,
            bool targetResultPresent,
            bool isGraphBuild,
            bool restoreOnly)
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFile project = env.CreateFile("testProject.csproj", @"
<Project>

  <PropertyGroup>
    <Foo>EvalValue</Foo>
    <Baz>InnocuousValue</Baz>
  </PropertyGroup>

  <ItemGroup>
    <MyItem Include=""itemAlwaysThere"" Metadatum=""metadatumValue"" />
  </ItemGroup>

  <Target Name=""MyTarget"" BeforeTargets=""Build"">
    <PropertyGroup>
      <Foo>TargetValue</Foo>
    </PropertyGroup>
    <ItemGroup>
      <MyItem Include=""targetItem"" Metadato=""OtherMetadatum"" />
    </ItemGroup>
  </Target>

  <Target Name=""Build"">

  </Target>

  <Target Name=""Restore"">

  </Target>

</Project>
");
            string graph = isGraphBuild ? "--graph" : "";
            string results = RunnerUtilities.ExecMSBuild($" {project.Path} {extraSwitch} {graph}", out bool success);
            success.ShouldBeTrue(results);
            if (fooPresent)
            {
                results.ShouldContain($"\"Foo\": \"{fooResult}\"");
                results.ShouldContain("\"Bar\": \"\"");
            }

            results.ShouldNotContain("InnocuousValue");

            results.Contains("itemAlwaysThere").ShouldBe(itemIncludesAlwaysThere);
            results.Contains("targetItem").ShouldBe(itemIncludesTargetItem);

            results.Contains("MyTarget").ShouldBe(targetResultPresent);
            results.Contains("\"Result\": \"Success\"").ShouldBe(targetResultPresent || restoreOnly);
            results.ShouldNotContain(ResourceUtilities.GetResourceString("BuildFailedWithPropertiesItemsOrTargetResultsRequested"));
        }

        /// <summary>
        /// When no target is requested, <c>-getProperty</c>/<c>-getItem</c> evaluate only as far as
        /// needed (partial evaluation, gated behind change wave 18.10). A project whose only error is
        /// in the targets pass therefore succeeds for a property-only query, but reverts to failing
        /// when the change wave is opted out (full evaluation).
        /// </summary>
        [Theory]
        [InlineData(null, true)]      // wave enabled (default): partial evaluation stops before the failing targets pass
        [InlineData("18.10", false)]  // wave disabled: full evaluation hits the failing targets pass
        public void GetPropertyWithoutTargetUsesPartialEvaluation(string disableFeaturesFromVersion, bool expectedSuccess)
        {
            using TestEnvironment env = TestEnvironment.Create();
            if (disableFeaturesFromVersion is not null)
            {
                env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disableFeaturesFromVersion);
            }

            // The BeforeTargets expression only fails when the targets pass runs (pass 5); properties
            // (pass 1) are unaffected, so a partial evaluation reads Foo without hitting the error.
            TransientTestFile project = env.CreateFile("testProject.csproj", @"
<Project>
  <PropertyGroup>
    <Foo>EvalValue</Foo>
  </PropertyGroup>
  <Target Name=""Bad"" BeforeTargets=""$([System.Int32]::Parse('notanumber'))"" />
</Project>
");
            string results = RunnerUtilities.ExecMSBuild($" {project.Path} -getProperty:Foo", out bool success);
            success.ShouldBe(expectedSuccess, results);
            if (expectedSuccess)
            {
                results.ShouldContain("EvalValue");
            }
        }

        [Fact]
        public void BuildFailsWithBadPropertyName()
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFile project = env.CreateFile("testProject.csproj", @"
<Project>
  <Target Name=""Build"">
  </Target>
</Project>
");
            string results = RunnerUtilities.ExecMSBuild($" {project.Path} /p:someProperty:fdalse= ", out bool success);
            success.ShouldBeFalse(results);

            results.ShouldContain("error MSB4177");
        }

        [Theory]
        [InlineData("-getProperty:Foo", "propertyContent")]
        [InlineData("-getItem:Bar", "ItemContent")]
        [InlineData("-getTargetResult:Biz", "Success")]
        public void GetStarOutputsToFileIfRequested(string extraSwitch, string result)
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFile project = env.CreateFile("testProject.csproj", @"
<Project>
  <PropertyGroup>
    <Foo>propertyContent</Foo>
  </PropertyGroup>

  <ItemGroup>
    <Bar Include=""ItemContent"" />
  </ItemGroup>

  <Target Name=""Biz"" />
</Project>
");
            string resultFile = env.GetTempFile(".tmp").Path;
            string results = RunnerUtilities.ExecMSBuild($" {project.Path} {extraSwitch} -getResultOutputFile:{resultFile}", out bool success);
            success.ShouldBeTrue();
            File.Exists(resultFile).ShouldBeTrue();
            File.ReadAllText(resultFile).ShouldContain(result);

            result = RunnerUtilities.ExecMSBuild($" {project.Path} {extraSwitch} -getResultOutputFile:", out success);
            success.ShouldBeFalse();
            result.ShouldContain("MSB1068");
        }

        /// <summary>
        /// Regression test for issue where getTargetResult/getItem would throw an unhandled exception
        /// when the item spec contained illegal path characters (e.g. compiler command line flags).
        /// </summary>
        [Theory]
        [InlineData("-getTargetResult:GetCompileCommands", "\"Result\": \"Success\"")]
        [InlineData("-getItem:CompileCommands", "\"Identity\":")]
        public void GetTargetResultWithIllegalPathCharacters(string extraSwitch, string expectedContent)
        {
            using TestEnvironment env = TestEnvironment.Create();
            // Create a project that mimics the ClangTidy target - it outputs items with illegal path characters
            // (compiler command line flags) as the item spec.
            TransientTestFile project = env.CreateFile("testProject.csproj", @"
<Project>
  <ItemGroup>
    <CompileCommands Include=""/c /nologo /W3 /WX- /diagnostics:column /Od /D _DEBUG"" />
  </ItemGroup>

  <Target Name=""GetCompileCommands"" Returns=""@(CompileCommands)"">
    <ItemGroup>
      <CompileCommands Include=""/c /fp:precise /permissive- /Fa&quot;Debug\\&quot; /Fo&quot;Debug\\&quot; /Gd --target=amd64-pc-windows-msvc /TP"" />
    </ItemGroup>
  </Target>
</Project>
");
            string results = RunnerUtilities.ExecMSBuild($" {project.Path} /t:GetCompileCommands {extraSwitch}", out bool success);
            // The build should succeed instead of throwing an unhandled exception
            success.ShouldBeTrue(results);
            // The output should contain the expected content
            results.ShouldContain(expectedContent);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BuildFailsWithCompileErrorAndRestore(bool isGraphBuild)
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFile project = env.CreateFile("testProject.csproj", @"
<Project>
  <ItemGroup>
    <CSFile Include=""Program.cs""/>
  </ItemGroup>

  <Target Name=""Build"">
    <Csc Sources=""@(CSFile)"" />
  </Target>
</Project>
        ");
            TransientTestFile wrongSyntaxFile = env.CreateFile("Program.cs", @"
            Console.WriteLine(""Hello, World!"")
            A Line here for this to not compile right");

            string graph = isGraphBuild ? "--graph" : "";
            string result = RunnerUtilities.ExecMSBuild($" {project.Path} /restore {graph}", out bool success);

            success.ShouldBeFalse();
            result.ShouldContain("Program.cs(2,47): error CS1002: ; expected");
            result.ShouldContain("Program.cs(3,20): error CS1003: Syntax error, ','");
            result.ShouldContain("Program.cs(3,54): error CS1002: ; expected");
        }

        /// <summary>
        /// Regression test for bug where the MSBuild.exe command-line app
        /// would sometimes set the UI culture to just "en" which is considered a "neutral" UI
        /// culture, which didn't allow for certain kinds of string formatting/parsing.
        /// </summary>
        /// <remarks>
        /// fr-FR, de-DE, and fr-CA are guaranteed to be available on all BVTs, so we must use one of these
        /// </remarks>
        [Fact]
        public void SetConsoleUICulture()
        {
            Thread thisThread = Thread.CurrentThread;

            // Save the current UI culture, so we can restore it at the end of this unit test.
            CultureInfo originalUICulture = thisThread.CurrentUICulture;

            thisThread.CurrentUICulture = new CultureInfo("fr-FR");
            MSBuildApp.SetConsoleUI();

            // Make sure this doesn't throw an exception.
            string bar = string.Format(CultureInfo.CurrentUICulture, "{0}", 1);

            // Restore the current UI culture back to the way it was at the beginning of this unit test.
            thisThread.CurrentUICulture = originalUICulture;
            MSBuildApp.SetConsoleUI();
        }


        [Fact]
        public void ConsoleUIRespectsSDKLanguage()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !EncodingUtilities.CurrentPlatformIsWindowsAndOfficiallySupportsUTF8Encoding())
            {
                return; // The feature to detect .NET SDK Languages is not enabled on this machine, so don't test it.
            }

            const string DOTNET_CLI_UI_LANGUAGE = nameof(DOTNET_CLI_UI_LANGUAGE);
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            // Save the current environment info so it can be restored.
            var originalUILanguage = Environment.GetEnvironmentVariable(DOTNET_CLI_UI_LANGUAGE);

            var originalOutputEncoding = Console.OutputEncoding;
            var originalInputEncoding = Console.InputEncoding;
            Thread thisThread = Thread.CurrentThread;
            CultureInfo originalUICulture = thisThread.CurrentUICulture;

            try
            {
                // Set the UI language based on the SDK environment var.
                testEnvironment.SetEnvironmentVariable(DOTNET_CLI_UI_LANGUAGE, "ja"); // Japanese chose arbitrarily.
                MSBuildApp.SetConsoleUI();

                Assert.Equal(new CultureInfo("ja"), thisThread.CurrentUICulture);
                Assert.Equal(65001, Console.OutputEncoding.CodePage); // UTF-8 enabled for correct rendering.
            }
            finally
            {
                // Restore the current UI culture back to the way it was at the beginning of this unit test.
                thisThread.CurrentUICulture = originalUICulture;
                // Restore for full framework
                CultureInfo.CurrentCulture = originalUICulture;
                CultureInfo.DefaultThreadCurrentUICulture = originalUICulture;

                // MSBuild should also restore the encoding upon exit, but we don't create that context here.
                Console.OutputEncoding = originalOutputEncoding;
                Console.InputEncoding = originalInputEncoding;

                BuildEnvironmentHelper.ResetInstance_ForUnitTestsOnly();
            }
        }

#if NETFRAMEWORK
        // Unlike MSBuild.exe, the .NET Framework test host has no Windows 10 manifest, so its OSVersion can report Windows 8.
        public static bool SupportsUtf8ConsoleEncoding
        {
            get
            {
                if (!NativeMethodsShared.IsWindows)
                {
                    return false;
                }

                try
                {
                    string buildNumber = Microsoft.Win32.Registry.GetValue(
                        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", null) as string;
                    if (int.TryParse(buildNumber, out int parsedBuildNumber) && parsedBuildNumber >= 18363)
                    {
                        return true;
                    }
                }
                catch (System.Security.SecurityException)
                {
                }

                return string.Equals(Environment.GetEnvironmentVariable("DOTNET_CLI_FORCE_UTF8_ENCODING"), "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        private const string ReadStdinPowerShellScript = """
            param([string]$Scenario)
            $bytes = [System.IO.MemoryStream]::new()
            try
            {
                [Console]::OpenStandardInput().CopyTo($bytes)
                Write-Output "$Scenario stdin bytes: [$([BitConverter]::ToString($bytes.ToArray()))]"
            }
            finally
            {
                $bytes.Dispose()
            }
            """;

        [Theory(Skip = "Requires Windows with UTF-8 console support.", SkipUnless = nameof(SupportsUtf8ConsoleEncoding))]
        [InlineData("en-US", false)]
        [InlineData("ja", false)]
        [InlineData("en-US", true)]
        public void Exec_Utf8ConsoleEncoding_AvoidsBomInStandardInput(string language, bool disableWave)
        {
            _env.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", language);
            _env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disableWave ? ChangeWaves.Wave18_15.ToString() : null);
            _env.SetEnvironmentVariable("MSBUILD_CONSOLE_USE_DEFAULT_ENCODING", null);
            _env.SetEnvironmentVariable("DOTNET_CLI_CONSOLE_USE_DEFAULT_ENCODING", null);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");

            _env.CreateFile("Read-Stdin.ps1", ReadStdinPowerShellScript);
            TransientTestFile project = _env.CreateFile("StdinBom.proj", """
                <Project>
                  <Target Name="Build">
                    <Exec Command="powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File &quot;$(MSBuildThisFileDirectory)Read-Stdin.ps1&quot; default" />
                  </Target>
                </Project>
                """);

            string output = RunnerUtilities.ExecMSBuild($"\"{project.Path}\" -nologo -v:minimal -nr:false", out bool success, _output);

            success.ShouldBeTrue(output);
            string expectedDefaultInput = disableWave ? "EF-BB-BF" : string.Empty;
            output.ShouldContain($"default stdin bytes: [{expectedDefaultInput}]");
        }

        [Fact(Skip = "Requires Windows with UTF-8 console support.", SkipUnless = nameof(SupportsUtf8ConsoleEncoding))]
        public void Exec_Utf8ConsoleEncoding_PreservesExplicitInputRedirection()
        {
            _env.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "en-US");
            _env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            _env.SetEnvironmentVariable("MSBUILD_CONSOLE_USE_DEFAULT_ENCODING", null);
            _env.SetEnvironmentVariable("DOTNET_CLI_CONSOLE_USE_DEFAULT_ENCODING", null);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");

            _env.CreateFile("Read-Stdin.ps1", ReadStdinPowerShellScript);
            _env.CreateFile("input.txt", "input");
            TransientTestFile project = _env.CreateFile("StdinRedirection.proj", """
                <Project>
                  <PropertyGroup>
                    <ReadStdin>powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$(MSBuildThisFileDirectory)Read-Stdin.ps1"</ReadStdin>
                  </PropertyGroup>
                  <Target Name="Build">
                    <Exec Command="$(ReadStdin) nul &lt;NUL" />
                    <Exec Command="$(ReadStdin) file &lt;&quot;$(MSBuildThisFileDirectory)input.txt&quot;" />
                    <Exec Command="echo input|$(ReadStdin) pipeline" />
                  </Target>
                </Project>
                """);

            string output = RunnerUtilities.ExecMSBuild($"\"{project.Path}\" -nologo -v:minimal -nr:false", out bool success, _output);

            success.ShouldBeTrue(output);
            output.ShouldContain("nul stdin bytes: []");
            output.ShouldContain("file stdin bytes: [69-6E-70-75-74]");
            output.ShouldContain("pipeline stdin bytes: [69-6E-70-75-74-0D-0A]");
        }

        [Theory(Skip = "Requires Windows with UTF-8 console support.", SkipUnless = nameof(SupportsUtf8ConsoleEncoding))]
        [InlineData(false)]
        [InlineData(true)]
        public void Exec_PreExistingUtf8Console_AvoidsBomInStandardInput(bool disableWave)
        {
            _env.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", null);
            _env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disableWave ? ChangeWaves.Wave18_15.ToString() : null);
            _env.SetEnvironmentVariable("MSBUILD_CONSOLE_USE_DEFAULT_ENCODING", "1");
            _env.SetEnvironmentVariable("DOTNET_CLI_CONSOLE_USE_DEFAULT_ENCODING", null);
            _env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");

            _env.CreateFile("Read-Stdin.ps1", ReadStdinPowerShellScript);
            TransientTestFile project = _env.CreateFile("StdinPreExistingUtf8.proj", """
                <Project>
                  <Target Name="Build">
                    <Exec Command="powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File &quot;$(MSBuildThisFileDirectory)Read-Stdin.ps1&quot; default" />
                  </Target>
                </Project>
                """);

            string comSpec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            string command = $"/D /C \"chcp 65001 >nul && \"{RunnerUtilities.PathToCurrentlyRunningMsBuildExe}\" \"{project.Path}\" -nologo -v:minimal -nr:false\"";
            string output = RunnerUtilities.RunProcessAndGetOutput(comSpec, command, out bool success, outputHelper: _output);

            success.ShouldBeTrue(output);
            string expectedDefaultInput = disableWave ? "EF-BB-BF" : string.Empty;
            output.ShouldContain($"default stdin bytes: [{expectedDefaultInput}]");
        }
#endif

        /// <summary>
        /// We shouldn't change the UI culture if the current UI culture is invariant.
        /// In other cases, we can get an exception on CultureInfo creation when System.Globalization.Invariant enabled.
        /// </summary>
        [Fact]
        public void SetConsoleUICultureInInvariantCulture()
        {
            Thread thisThread = Thread.CurrentThread;

            // Save the current UI culture, so we can restore it at the end of this unit test.
            CultureInfo originalUICulture = thisThread.CurrentUICulture;

            thisThread.CurrentUICulture = CultureInfo.InvariantCulture;
            MSBuildApp.SetConsoleUI();

            // Make sure we don't change culture.
            thisThread.CurrentUICulture.ShouldBe(CultureInfo.InvariantCulture);

            // Restore the current UI culture back to the way it was at the beginning of this unit test.
            thisThread.CurrentUICulture = originalUICulture;
        }


#if FEATURE_SYSTEM_CONFIGURATION
        /// <summary>
        /// Invalid configuration file should not dump stack.
        /// </summary>
        [Fact]
        public void ConfigurationInvalid()
        {
            string startDirectory = null;
            string output = null;
            string oldValueForMSBuildOldOM = null;

            try
            {
                oldValueForMSBuildOldOM = Environment.GetEnvironmentVariable("MSBuildOldOM");
                Environment.SetEnvironmentVariable("MSBuildOldOM", "");

                startDirectory = CopyMSBuild();
                var msbuildExeName = Path.GetFileName(RunnerUtilities.PathToCurrentlyRunningMsBuildExe);
                var newPathToMSBuildExe = Path.Combine(startDirectory, msbuildExeName);
                var pathToConfigFile = Path.Combine(startDirectory, msbuildExeName + ".config");
                XElement configRuntimeElement = XDocument.Load(RunnerUtilities.PathToCurrentlyRunningMsBuildExe + ".config").Root.Element("runtime");
                string configContent = $@"<?xml version =""1.0""?>
                                            <configuration>
                                                <configSections>
                                                    <section name=""msbuildToolsets"" type=""Microsoft.Build.Evaluation.ToolsetConfigurationSection, Microsoft.Build, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"" />
                                                    <foo/>
                                                </configSections>
                                                <startup>
                                                    <supportedRuntime version=""v4.0""/>
                                                </startup>
                                                <foo/>
                                                <msbuildToolsets default=""X"">
                                                <foo/>
                                                    <toolset toolsVersion=""X"">
                                                        <foo/>
                                                    <property name=""MSBuildBinPath"" value=""Y""/>
                                                    <foo/>
                                                    </toolset>
                                                <foo/>
                                                </msbuildToolsets>
                                                <foo/>
                                                {configRuntimeElement}
                                            </configuration>";
                File.WriteAllText(pathToConfigFile, configContent);

                var pathToProjectFile = Path.Combine(startDirectory, "foo.proj");
                string projectString =
                   "<?xml version='1.0' encoding='utf-8'?>" +
                    "<Project ToolsVersion='X'>" +
                    "<Target Name='t'></Target>" +
                    "</Project>";
                File.WriteAllText(pathToProjectFile, projectString);

                var msbuildParameters = "\"" + pathToProjectFile + "\"";

                output = RunnerUtilities.ExecMSBuild(newPathToMSBuildExe, msbuildParameters, out var successfulExit);
                successfulExit.ShouldBeFalse();
            }
            catch (Exception ex)
            {
                _output.WriteLine(ex.ToString());
                throw;
            }
            finally
            {
                if (output != null)
                {
                    _output.WriteLine(output);
                }

                try
                {
                    // Process does not let go its lock on the exe file until about 1 millisecond after
                    // p.WaitForExit() returns. Do I know why? No I don't.
                    RobustDelete(startDirectory);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("MSBuildOldOM", oldValueForMSBuildOldOM);
                }
            }

            // If there's a space in the %TEMP% path, the config file is read in the static constructor by the URI class and we catch there;
            // if there's not, we will catch when we try to read the toolsets. Either is fine; we just want to not crash.
            (output.Contains("MSB1043") || output.Contains("MSB4136")).ShouldBeTrue("Output should contain 'MSB1043' or 'MSB4136'");
        }
#endif

        /// <summary>
        /// Try hard to delete a file or directory specified
        /// </summary>
        private void RobustDelete(string path)
        {
            if (path != null)
            {
                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        if (Directory.Exists(path))
                        {
                            FileUtilities.DeleteWithoutTrailingBackslash(path, true /*and files*/);
                        }
                        else if (File.Exists(path))
                        {
                            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); // make writable
                            File.Delete(path);
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Thread.Sleep(10);
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Tests that the environment gets passed on to the node during build.
        /// </summary>
        [Fact]
        public void TestEnvironmentTest()
        {
            string projectString = ObjectModelHelpers.CleanupFileContents(
                   @"<?xml version=""1.0"" encoding=""utf-8""?>
                    <Project ToolsVersion=""msbuilddefaulttoolsversion"" xmlns=""msbuildnamespace"">
                    <Target Name=""t""><Error Text='Error' Condition=""'$(MyEnvVariable)' == ''""/></Target>
                    </Project>");
            string tempdir = Path.GetTempPath();
            string projectFileName = Path.Combine(tempdir, "msbEnvironmenttest.proj");
            string quotedProjectFileName = "\"" + projectFileName + "\"";

            try
            {
                Environment.SetEnvironmentVariable("MyEnvVariable", "1");
                using (StreamWriter sw = FileUtilities.OpenWrite(projectFileName, false))
                {
                    sw.WriteLine(projectString);
                }
                // Should pass
                MSBuildApp.Execute([@"c:\bin\msbuild.exe", quotedProjectFileName]).ShouldBe(MSBuildApp.ExitType.Success);
            }
            finally
            {
                Environment.SetEnvironmentVariable("MyEnvVariable", null);
                File.Delete(projectFileName);
            }
        }

        [Fact]
        public void MSBuildEngineLogger()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "en"); // build machines may have other values.
            CultureInfo.CurrentUICulture = new CultureInfo("en"); // Validate that the thread will produce an english log regardless of the machine OS language

            string oldValueForMSBuildLoadMicrosoftTargetsReadOnly = Environment.GetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly");
            string projectString =
                   "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                    "<Project ToolsVersion=\"4.0\">" +
                    "<Target Name=\"t\"><Message Text=\"[Hello]\"/></Target>" +
                    "</Project>";
            string tempdir = Path.GetTempPath();
            string projectFileName = Path.Combine(tempdir, "msbLoggertest.proj");
            string logFile = Path.Combine(tempdir, "logFile");
            string quotedProjectFileName = "\"" + projectFileName + "\"";

            try
            {
                using (StreamWriter sw = FileUtilities.OpenWrite(projectFileName, false))
                {
                    sw.WriteLine(projectString);
                }
                // Should pass
                MSBuildApp
                    .Execute([
                            NativeMethodsShared.IsWindows ? @"c:\bin\msbuild.exe" : "/msbuild.exe",
                            @$"/logger:FileLogger,""Microsoft.Build, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"";""LogFile={logFile}""",
                            "/verbosity:detailed",
                            quotedProjectFileName])
                    .ShouldBe(MSBuildApp.ExitType.Success);

                File.Exists(logFile).ShouldBeTrue();

                var logFileContents = File.ReadAllText(logFile);

                Assert.Equal(new CultureInfo("en"), Thread.CurrentThread.CurrentUICulture);

                logFileContents.ShouldContain("Process = ");
                logFileContents.ShouldContain("MSBuild executable path = ");
                logFileContents.ShouldContain("Command line arguments = ");
                logFileContents.ShouldContain("Current directory = ");
                logFileContents.ShouldContain("MSBuild version = ");
                logFileContents.ShouldContain("[Hello]");
            }
            finally
            {
                File.Delete(projectFileName);
                File.Delete(logFile);
                Environment.SetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly", oldValueForMSBuildLoadMicrosoftTargetsReadOnly);
            }
        }

        private readonly string _pathToArbitraryBogusFile = NativeMethodsShared.IsWindows // OK on 64 bit as well
                                                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe")
                                                        : "/bin/cat";

        /// <summary>
        /// Basic case
        /// </summary>
        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14194", TestPlatforms.Windows)]
        [Fact]
        public void GetCommandLine()
        {
            var msbuildParameters = "\"" + _pathToArbitraryBogusFile + "\"" + (NativeMethodsShared.IsWindows ? " /v:diag" : " -v:diag");
            File.Exists(_pathToArbitraryBogusFile).ShouldBeTrue();

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeFalse();

            output.ShouldContain(RunnerUtilities.PathToCurrentlyRunningMsBuildExe + (NativeMethodsShared.IsWindows ? " /v:diag " : " -v:diag ") + _pathToArbitraryBogusFile, Case.Insensitive);
        }

        /// <summary>
        /// Quoted path
        /// </summary>
        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14192", TestPlatforms.Windows)]
        [Fact]
        public void GetCommandLineQuotedExe()
        {
            var msbuildParameters = "\"" + _pathToArbitraryBogusFile + "\"" + (NativeMethodsShared.IsWindows ? " /v:diag" : " -v:diag");
            File.Exists(_pathToArbitraryBogusFile).ShouldBeTrue();

            string pathToMSBuildExe = RunnerUtilities.PathToCurrentlyRunningMsBuildExe;
            // This @pathToMSBuildExe is used directly with Process, so don't quote it on
            // Unix
            if (NativeMethodsShared.IsWindows)
            {
                pathToMSBuildExe = "\"" + pathToMSBuildExe + "\"";
            }

            string output = RunnerUtilities.ExecMSBuild(pathToMSBuildExe, msbuildParameters, out var successfulExit, outputHelper: _output);
            successfulExit.ShouldBeFalse();

            output.ShouldContain(RunnerUtilities.PathToCurrentlyRunningMsBuildExe + (NativeMethodsShared.IsWindows ? " /v:diag " : " -v:diag ") + _pathToArbitraryBogusFile, Case.Insensitive);
        }

        /// <summary>
        /// On path
        /// </summary>
        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14196", TestPlatforms.Windows)]
        [Fact]
        public void GetCommandLineQuotedExeOnPath()
        {
            string output;
            string current = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(Path.GetDirectoryName(RunnerUtilities.PathToCurrentlyRunningMsBuildExe));

                var msbuildParameters = "\"" + _pathToArbitraryBogusFile + "\"" + (NativeMethodsShared.IsWindows ? " /v:diag" : " -v:diag");

                output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
                successfulExit.ShouldBeFalse();
            }
            finally
            {
                Directory.SetCurrentDirectory(current);
            }

            output.ShouldContain(RunnerUtilities.PathToCurrentlyRunningMsBuildExe + (NativeMethodsShared.IsWindows ? " /v:diag " : " -v:diag ") + _pathToArbitraryBogusFile, Case.Insensitive);
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read, and should
        /// take priority over any other response files.
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryFoundImplicitly()
        {
            string directory = _env.DefaultTestDirectory.Path;
            string projectPath = Path.Combine(directory, "my.proj");
            string rspPath = Path.Combine(directory, AutoResponseFileName);

            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
            File.WriteAllText(projectPath, content);

            string rspContent = "/p:A=1";
            File.WriteAllText(rspPath, rspContent);

            // Find the project in the current directory
            _env.SetCurrentDirectory(directory);

            string output = RunnerUtilities.ExecMSBuild(string.Empty, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain("[A=1]");
        }

        [UnixOnlyTheory]
        [InlineData("")]
        [InlineData("my.proj")]
        public void ResponseFileInLogicalProjectDirectoryFoundImplicitly(string projectArgument)
        {
            string root = _env.CreateFolder().Path;
            string realDirectory = Path.Combine(root, "repo", "project");
            string logicalParentDirectory = Path.Combine(root, "links");
            string linkDirectory = Path.Combine(logicalParentDirectory, "project");
            Directory.CreateDirectory(realDirectory);
            Directory.CreateDirectory(logicalParentDirectory);

            string errorMessage = null;
            NativeMethodsShared.MakeSymbolicLink(linkDirectory, realDirectory, ref errorMessage).ShouldBeTrue(errorMessage);

            string content = """
                <Project ToolsVersion="msbuilddefaulttoolsversion" xmlns="msbuildnamespace">
                    <Target Name="t"><Warning Text="[A=$(A)]" /></Target>
                </Project>
                """.Cleanup();
            File.WriteAllText(Path.Combine(realDirectory, "my.proj"), content);
            File.WriteAllText(Path.Combine(root, "repo", "Directory.Build.rsp"), "/p:A=physical");
            File.WriteAllText(Path.Combine(logicalParentDirectory, "Directory.Build.rsp"), "/p:A=logical");

            _env.SetCurrentDirectory(linkDirectory);
            _env.SetEnvironmentVariable("PWD", linkDirectory);

            string output = RunnerUtilities.ExecMSBuild(projectArgument, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain("[A=logical]");
            output.ShouldNotContain("[A=physical]");
        }

        [Fact]
        public void ResponseFileSwitchesAppearInCommandLine()
        {
            using (TestEnvironment env = TestEnvironment.Create())
            {
                TransientTestFolder folder = env.CreateFolder(createFolder: true);
                TransientTestFile autoRspFile = env.CreateFile(folder, AutoResponseFileName, "-nowarn:MSB1001 @myRsp.rsp %NONEXISTENTENVIRONMENTVARIABLE%");
                TransientTestFile projectFile = env.CreateFile(folder, "project.proj", "<Project><Target Name=\"T\"><Message Text=\"Text\"/></Target></Project>");
                TransientTestFile rpsFile = env.CreateFile(folder, "myRsp.rsp", "-nr:false -m:2");
                env.SetCurrentDirectory(folder.Path);
                string output = RunnerUtilities.ExecMSBuild("project.proj -nologo", out bool success, _output);
                success.ShouldBeFalse();
                output.ShouldContain("-nr:false -m:2");
                output.ShouldContain("-nowarn:MSB1001 @myRsp.rsp %NONEXISTENTENVIRONMENTVARIABLE%");
                output.ShouldContain("project.proj -nologo");
                output.ShouldContain(": %NONEXISTENTENVIRONMENTVARIABLE%");
            }
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read, and should
        /// take priority over any other response files.
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryExplicit()
        {
            var directory = _env.CreateFolder();
            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
            var projectPath = directory.CreateFile("my.proj", content).Path;
            directory.CreateFile(AutoResponseFileName, "/p:A=1");
            var msbuildParameters = "\"" + projectPath + "\"";
            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain("[A=1]");
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read, and not any random .rsp
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryRandomName()
        {
            var directory = _env.CreateFolder();
            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
            var projectPath = directory.CreateFile("my.proj", content).Path;
            directory.CreateFile("foo.rsp", "/p:A=1");

            var msbuildParameters = "\"" + projectPath + "\"";

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain("[A=]");
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read,
        /// but lower precedence than the actual command line
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryCommandLineWins()
        {
            var directory = _env.CreateFolder();

            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
            var projectPath = directory.CreateFile("my.proj", content).Path;
            directory.CreateFile(AutoResponseFileName, "/p:A=1");

            var msbuildParameters = "\"" + projectPath + "\"" + " /p:A=2";

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain("[A=2]");
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read,
        /// but lower precedence than the actual command line and higher than the msbuild.rsp next to msbuild.exe
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryWinsOverMainMSBuildRsp()
        {
            string directory = null;
            string exeDirectory = null;

            try
            {
                directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                string projectPath = Path.Combine(directory, "my.proj");
                string rspPath = Path.Combine(directory, AutoResponseFileName);

                exeDirectory = CopyMSBuild();
                string exePath = Path.Combine(exeDirectory, Constants.MSBuildExecutableName);
                string mainRspPath = Path.Combine(exeDirectory, AutoResponseFileName);

                Directory.CreateDirectory(exeDirectory);

                File.WriteAllText(mainRspPath, "/p:A=0");

                string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
                File.WriteAllText(projectPath, content);

                File.WriteAllText(rspPath, "/p:A=1");

                var msbuildParameters = "\"" + projectPath + "\"";

                string output = RunnerUtilities.ExecMSBuild(exePath, msbuildParameters, out var successfulExit);
                successfulExit.ShouldBeTrue();

                output.ShouldContain("[A=1]");
            }
            finally
            {
                RobustDelete(directory);
                RobustDelete(exeDirectory);
            }
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read,
        /// but not if it's the same as the msbuild.exe directory
        /// </summary>
        [Fact]
        public void ProjectDirectoryIsMSBuildExeDirectory()
        {
            string directory = null;

            try
            {
                directory = CopyMSBuild();
                string projectPath = Path.Combine(directory, "my.proj");
                string rspPath = Path.Combine(directory, AutoResponseFileName);
                string exePath = Path.Combine(directory, Constants.MSBuildExecutableName);

                string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
                File.WriteAllText(projectPath, content);

                File.WriteAllText(rspPath, "/p:A=1");

                var msbuildParameters = "\"" + projectPath + "\"";

                string output = RunnerUtilities.ExecMSBuild(exePath, msbuildParameters, out var successfulExit);
                successfulExit.ShouldBeTrue();

                output.ShouldContain("[A=1]");
            }
            finally
            {
                RobustDelete(directory);
            }
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution with /noautoresponse in, is an error
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryItselfWithNoAutoResponseSwitch()
        {
            var directory = _env.CreateFolder();
            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
            var projectPath = directory.CreateFile("my.proj", content).Path;
            directory.CreateFile(AutoResponseFileName, "/p:A=1 /noautoresponse");

            var msbuildParameters = "\"" + projectPath + "\"";

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeFalse();

            output.ShouldContain("MSB1027"); // msbuild.rsp cannot have /noautoresponse in it
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be ignored if cmd line has /noautoresponse
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryButCommandLineNoAutoResponseSwitch()
        {
            var directory = _env.CreateFolder();
            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");
            var projectPath = directory.CreateFile("my.proj", content).Path;
            directory.CreateFile(AutoResponseFileName, "/p:A=1 /noautoresponse");

            var msbuildParameters = "\"" + projectPath + "\" /noautoresponse";

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();
            output.ShouldContain("[A=]");
        }

        /// <summary>
        /// Directory.Build.rsp in the directory of the specified project/solution should be respected when searching the files (solution/proj) to build.
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryWithSolutionProjectDifferentNamesShouldBeRespected()
        {
            var directory = _env.CreateFolder();
            var content = ObjectModelHelpers.CleanupFileContents("<Project><Target Name='t'><Message Text='Completed'/></Target></Project>");
            directory.CreateFile("projectFile.proj", content);
            directory.CreateFile("solutionFile.sln", string.Empty);
            directory.CreateFile("Directory.Build.rsp", "-ignoreProjectExtensions:.sln");

            var msbuildParameters = "\"" + directory.Path + "\"";
            RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();
        }

        [Fact]
        public void ResponseFileNoticeIsPrintedOnSwitchError()
        {
            _env.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "en-US");
            var directory = _env.CreateFolder();
            var content = ObjectModelHelpers.CleanupFileContents("<Project><Target Name='t'><Message Text='Completed'/></Target></Project>");
            directory.CreateFile("foo.proj", content);
            var projectPath = directory.CreateFile("bar.proj", content).Path;
            var rspPath = directory.CreateFile("Directory.Build.rsp", "foo.proj").Path;

            string output = RunnerUtilities.ExecMSBuild($"\"{projectPath}\"", out var successfulExit, _output);

            successfulExit.ShouldBeFalse();
            int noticeIndex = output.IndexOf("Some command line switches were read from", StringComparison.OrdinalIgnoreCase);
            int errorIndex = output.IndexOf("MSB1008", StringComparison.OrdinalIgnoreCase);
            noticeIndex.ShouldBeGreaterThanOrEqualTo(0);
            errorIndex.ShouldBeGreaterThanOrEqualTo(0);
            noticeIndex.ShouldBeLessThan(errorIndex);
            output.ShouldContain(rspPath);
        }

        [Fact]
        public void ExplicitResponseFileNoticeIsPrintedOnSwitchError()
        {
            _env.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "en-US");
            var directory = _env.CreateFolder();
            var content = ObjectModelHelpers.CleanupFileContents("<Project><Target Name='t'><Message Text='Completed'/></Target></Project>");
            directory.CreateFile("foo.proj", content);
            var projectPath = directory.CreateFile("bar.proj", content).Path;
            var rspPath = directory.CreateFile("explicit.rsp", "foo.proj").Path;

            string output = RunnerUtilities.ExecMSBuild($"\"{projectPath}\" @\"{rspPath}\" -noAutoResponse", out var successfulExit, _output);

            successfulExit.ShouldBeFalse();
            int noticeIndex = output.IndexOf("Some command line switches were read from", StringComparison.OrdinalIgnoreCase);
            int errorIndex = output.IndexOf("MSB1008", StringComparison.OrdinalIgnoreCase);
            noticeIndex.ShouldBeGreaterThanOrEqualTo(0);
            errorIndex.ShouldBeGreaterThanOrEqualTo(0);
            noticeIndex.ShouldBeLessThan(errorIndex);
            output.ShouldContain(rspPath);
        }

        /// <summary>
        /// Any msbuild.rsp in the directory of the specified project/solution should be read, and should
        /// take priority over any other response files. Sanity test when there isn't one.
        /// </summary>
        [Fact]
        public void ResponseFileInProjectDirectoryNullCase()
        {
            var directory = _env.CreateFolder();
            string content = ObjectModelHelpers.CleanupFileContents("<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");

            var projectPath = directory.CreateFile("my.proj", content).Path;

            var msbuildParameters = "\"" + projectPath + "\"";

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain("[A=]");
        }

        /// <summary>
        /// A response file should support path replacement (%MSBuildThisFileDirectory% becomes full path to the
        /// rsp file directory).
        /// </summary>
        [Fact]
        public void ResponseFileSupportsThisFileDirectory()
        {
            var content = ObjectModelHelpers.CleanupFileContents(
                "<Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'><Target Name='t'><Warning Text='[A=$(A)]'/></Target></Project>");

            var directory = _env.CreateFolder();
            directory.CreateFile("Directory.Build.rsp", "/p:A=%MSBuildThisFileDirectory%");
            var projectPath = directory.CreateFile("my.proj", content).Path;

            var msbuildParameters = "\"" + projectPath + "\"";

            string output = RunnerUtilities.ExecMSBuild(msbuildParameters, out var successfulExit, _output);
            successfulExit.ShouldBeTrue();

            output.ShouldContain($"[A={directory.Path}{Path.DirectorySeparatorChar}]");
        }

        /// <summary>
        /// Test that low priority builds actually execute with low priority.
        /// </summary>
        [Fact(Skip = "https://github.com/dotnet/msbuild/issues/5229")]
        public void LowPriorityBuild()
        {
            RunPriorityBuildTest(expectedPrority: ProcessPriorityClass.BelowNormal, arguments: "/low");
        }

        /// <summary>
        /// Test that normal builds execute with normal priority.
        /// </summary>
        [Fact(Skip = "https://github.com/dotnet/msbuild/issues/5229")]
        public void NormalPriorityBuild()
        {
            // In case we are already running at a  different priority, validate
            // the build runs as the current priority, and not some hard coded priority.
            ProcessPriorityClass currentPriority = Process.GetCurrentProcess().PriorityClass;
            RunPriorityBuildTest(expectedPrority: currentPriority);
        }

        private void RunPriorityBuildTest(ProcessPriorityClass expectedPrority, params string[] arguments)
        {
            string[] aggregateArguments = arguments.Union(new[] { " /nr:false /v:diag " }).ToArray();

            string contents = ObjectModelHelpers.CleanupFileContents(@"
<Project DefaultTargets=""Build"">
 <Target Name=""Build"">
    <Message Text=""Task priority is '$([System.Diagnostics.Process]::GetCurrentProcess().PriorityClass)'""/>
 </Target>
</Project>
");
            // Set our test environment variables:
            //  - Disable in proc build to make sure priority is inherited by subprocesses.
            //  - Enable property functions so we can easily read our priority class.
            IDictionary<string, string> environmentVars = new Dictionary<string, string>
            {
                { "MSBUILDNOINPROCNODE", "1"},
                { "DISABLECONSOLECOLOR", "1"},
                { "MSBUILDENABLEALLPROPERTYFUNCTIONS", "1" },
            };

            string logContents = ExecuteMSBuildExeExpectSuccess(contents, envsToCreate: environmentVars, arguments: aggregateArguments);

            logContents.ShouldContain($@"Task priority is '{expectedPrority}'", customMessage: logContents);
        }

        /// <summary>
        /// Test the default file to build in cases involving at least one solution filter file.
        /// </summary>
        [Theory]
        [InlineData(new[] { "my.proj", "my.sln", "my.slnf" }, "my.sln")]
        [InlineData(new[] { "my.proj", "my.slnx", "my.slnf" }, "my.slnx")]
        [InlineData(new[] { "abc.proj", "bcd.csproj", "slnf.slnf", "other.slnf" }, "abc.proj")]
        [InlineData(new[] { "abc.sln", "slnf.slnf", "abc.slnf" }, "abc.sln")]
        [InlineData(new[] { "abc.slnx", "slnf.slnf", "abc.slnf" }, "abc.slnx")]
        [InlineData(new[] { "abc.csproj", "abc.slnf", "not.slnf" }, "abc.csproj")]
        [InlineData(new[] { "abc.slnf" }, "abc.slnf")]
        public void TestDefaultBuildWithSolutionFilter(string[] projects, string answer)
        {
            string[] extensionsToIgnore = Array.Empty<string>();
            IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe(answer, StringCompareShould.IgnoreCase);
        }

        #region IgnoreProjectExtensionTests

        /// <summary>
        /// Test the case where the extension is a valid extension but is not a project
        /// file extension. In this case no files should be ignored
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchOneProjNotFoundExtension()
        {
            string[] projects = { "my.proj" };
            string[] extensionsToIgnore = { ".phantomextension" };
            IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"
        }

        /// <summary>
        /// Test the case where two identical extensions are asked to be ignored
        /// </summary>
        [Fact]
        public void TestTwoIdenticalExtensionsToIgnore()
        {
            string[] projects = { "my.proj" };
            string[] extensionsToIgnore = { ".phantomextension", ".phantomextension" };
            IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"
        }

        /// <summary>
        /// Pass a null and an empty list of project extensions to ignore, this simulates the switch not being set on the commandline
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchNullandEmptyProjectsToIgnore()
        {
            string[] projects = { "my.proj" };
            string[] extensionsToIgnore = null;
            IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"

            extensionsToIgnore = Array.Empty<string>();
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"
        }

        /// <summary>
        /// Pass in one extension and a null value
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchNullInList()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "my.proj" };
                string[] extensionsToIgnore = { ".phantomextension", null };
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"
            });
        }

        /// <summary>
        /// Pass in one extension and an empty string
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchEmptyInList()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "my.proj" };
                string[] extensionsToIgnore = { ".phantomextension", string.Empty };
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"
            });
        }
        /// <summary>
        /// If only a dot is specified then the extension is invalid
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchExtensionWithoutDot()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "my.proj" };
                string[] extensionsToIgnore = { "phantomextension" };
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase);
            });
        }
        /// <summary>
        /// Put some junk into the extension, in this case there should be an exception
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchMalformed()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "my.proj" };
                string[] extensionsToIgnore = { ".C:\\boocatmoo.a" };
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("my.proj", StringCompareShould.IgnoreCase); // "Expected my.proj to be only project found"
            });
        }
        /// <summary>
        /// Test what happens if there are no project or solution files in the directory
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchWildcards()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "my.proj" };
                string[] extensionsToIgnore = { ".proj*", ".nativeproj?" };
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        [Fact]
        public void TestProcessProjectSwitch()
        {
            string[] projects = { "test.nativeproj", "test.vcproj" };
            string[] extensionsToIgnore = { ".phantomextension", ".vcproj" };
            IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.nativeproj", StringCompareShould.IgnoreCase); // "Expected test.nativeproj to be only project found"

            projects = new[] { "test.nativeproj", "test.vcproj", "test.proj" };
            extensionsToIgnore = new[] { ".phantomextension", ".vcproj" };
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.proj", StringCompareShould.IgnoreCase); // "Expected test.proj to be only project found"

            projects = new[] { "test.nativeproj", "test.vcproj" };
            extensionsToIgnore = new[] { ".vcproj" };
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.nativeproj", StringCompareShould.IgnoreCase); // "Expected test.nativeproj to be only project found"

            projects = new[] { "test.proj", "test.sln" };
            extensionsToIgnore = new[] { ".vcproj" };
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.sln", StringCompareShould.IgnoreCase); // "Expected test.sln to be only solution found"

            projects = new[] { "test.proj", "test.slnx" };
            extensionsToIgnore = new[] { ".vcproj" };
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.slnx", StringCompareShould.IgnoreCase); // "Expected test.slnx to be only solution found"

            projects = new[] { "test.proj", "test.sln", "test.proj~", "test.sln~" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.sln", StringCompareShould.IgnoreCase); // "Expected test.sln to be only solution found"

            projects = new[] { "test.proj", "test.slnx", "test.proj~", "test.sln~" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.slnx", StringCompareShould.IgnoreCase); // "Expected test.slnx to be only solution found"

            projects = new[] { "test.proj" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.proj", StringCompareShould.IgnoreCase); // "Expected test.proj to be only project found"

            projects = new[] { "test.proj", "test.proj~" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.proj", StringCompareShould.IgnoreCase); // "Expected test.proj to be only project found"

            projects = new[] { "test.sln" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.sln", StringCompareShould.IgnoreCase); // "Expected test.sln to be only solution found"

            projects = new[] { "test.slnx" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.slnx", StringCompareShould.IgnoreCase); // "Expected test.slnx to be only solution found"


            projects = new[] { "test.sln", "test.sln~" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.sln", StringCompareShould.IgnoreCase); // "Expected test.sln to be only solution found"

            projects = new[] { "test.sln~", "test.sln" };
            extensionsToIgnore = Array.Empty<string>();
            projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.sln", StringCompareShould.IgnoreCase); // "Expected test.sln to be only solution found"
        }

        /// <summary>
        /// Ignore .sln and .vcproj files to replicate Building_DF_LKG functionality
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchReplicateBuildingDFLKG()
        {
            string[] projects = { "test.proj", "test.sln", "Foo.vcproj" };
            string[] extensionsToIgnore = { ".sln", ".vcproj" };
            IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
            MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles).ShouldBe("test.proj"); // "Expected test.proj to be only project found"
        }

        [UnixOnlyFact]
        public void ResolveProjectPathAgainstLogicalCurrentDirectoryPreservesSymlinkFromPwd()
        {
            string root = _env.CreateFolder().Path;
            string realDirectory = Path.Combine(root, "real");
            string linkDirectory = Path.Combine(root, "link");
            Directory.CreateDirectory(realDirectory);

            string errorMessage = null;
            NativeMethodsShared.MakeSymbolicLink(linkDirectory, realDirectory, ref errorMessage).ShouldBeTrue(errorMessage);

            _env.SetCurrentDirectory(linkDirectory);
            _env.SetEnvironmentVariable("PWD", linkDirectory);
            ChangeWaves.ResetStateForTests();

            string relativeProjectPath = Path.Combine("MyApp", "MyApp.csproj");

            MSBuildApp.ResolveProjectPathAgainstLogicalCurrentDirectory(relativeProjectPath)
                .ShouldBe(Path.Combine(linkDirectory, relativeProjectPath));
        }

        [UnixOnlyFact]
        public void ResolveProjectPathAgainstLogicalCurrentDirectoryCanBeDisabledByChangeWave()
        {
            string root = _env.CreateFolder().Path;
            string realDirectory = Path.Combine(root, "real");
            string linkDirectory = Path.Combine(root, "link");
            Directory.CreateDirectory(realDirectory);

            string errorMessage = null;
            NativeMethodsShared.MakeSymbolicLink(linkDirectory, realDirectory, ref errorMessage).ShouldBeTrue(errorMessage);

            _env.SetCurrentDirectory(linkDirectory);
            _env.SetEnvironmentVariable("PWD", linkDirectory);
            _env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_10.ToString());
            ChangeWaves.ResetStateForTests();

            string relativeProjectPath = Path.Combine("MyApp", "MyApp.csproj");

            MSBuildApp.ResolveProjectPathAgainstLogicalCurrentDirectory(relativeProjectPath)
                .ShouldBe(relativeProjectPath);
        }

        [UnixOnlyFact]
        public void ResolveProjectPathAgainstLogicalCurrentDirectoryWithStalePwdReturnsUnchanged()
        {
            string root = _env.CreateFolder().Path;
            string currentDirectory = Path.Combine(root, "current");
            string stalePwdDirectory = Path.Combine(root, "elsewhere");
            Directory.CreateDirectory(currentDirectory);
            Directory.CreateDirectory(stalePwdDirectory);

            // PWD points at a real directory that is not the current working directory, so it is stale.
            _env.SetCurrentDirectory(currentDirectory);
            _env.SetEnvironmentVariable("PWD", stalePwdDirectory);
            ChangeWaves.ResetStateForTests();

            string relativeProjectPath = Path.Combine("MyApp", "MyApp.csproj");

            MSBuildApp.ResolveProjectPathAgainstLogicalCurrentDirectory(relativeProjectPath)
                .ShouldBe(relativeProjectPath);
        }

        [UnixOnlyFact]
        public void ResolveProjectPathAgainstLogicalCurrentDirectoryWithParentTraversalReturnsUnchanged()
        {
            string currentDirectory = _env.CreateFolder().Path;

            // PWD matches the current working directory, so the only guard that fires is the ".." segment check.
            _env.SetCurrentDirectory(currentDirectory);
            _env.SetEnvironmentVariable("PWD", currentDirectory);
            ChangeWaves.ResetStateForTests();

            string relativeProjectPath = Path.Combine("..", "sibling", "MyApp.csproj");

            MSBuildApp.ResolveProjectPathAgainstLogicalCurrentDirectory(relativeProjectPath)
                .ShouldBe(relativeProjectPath);
        }

        /// <summary>
        /// Test the case where we remove all of the project extensions that exist in the directory
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchRemovedAllprojects()
        {
            Should.Throw<InitializationException>(() =>
            {
                var projects = new[] { "test.nativeproj", "test.vcproj" };
                var extensionsToIgnore = new[] { ".nativeproj", ".vcproj" };
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test the case where there is a solution and a project in the same directory but they have different names
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchSlnProjDifferentNames()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "test.proj", "Different.sln" };
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test the case where there is a .slnx and a project in the same directory but they have different names
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchSlnxProjDifferentNames()
        {
            string[] projects = ["test.proj", "Different.slnx"];
            string[] extensionsToIgnore = null;

            Should.Throw<InitializationException>(() =>
            {
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test the case where we have two proj files in the same directory
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchTwoProj()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "test.proj", "Different.proj" };
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test the case where we have two native project files in the same directory
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchTwoNative()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "test.nativeproj", "Different.nativeproj" };
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test when there are two solutions in the same directory
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchTwoSolutions()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "test.sln", "Different.sln" };
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test when there are two solutions in the same directory - .sln and .slnx
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchSlnAndSlnx()
        {
            string[] projects = ["test.slnx", "Different.sln"];
            string[] extensionsToIgnore = null;

            Should.Throw<InitializationException>(() =>
            {
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        [Fact]
        public void TestProcessProjectSwitchTwoSlnx()
        {
            string[] projects = ["test.slnx", "Different.slnx"];
            string[] extensionsToIgnore = null;

            Should.Throw<InitializationException>(() =>
            {
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Check the case where there are more than two projects in the directory and one is a proj file
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchMoreThenTwoProj()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = { "test.nativeproj", "Different.csproj", "Another.proj" };
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Test what happens if there are no project or solution files in the directory
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchNoProjectOrSolution()
        {
            Should.Throw<InitializationException>(() =>
            {
                string[] projects = Array.Empty<string>();
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(projects);
                MSBuildApp.ProcessProjectSwitch(Array.Empty<string>(), extensionsToIgnore, projectHelper.GetFiles);
            });
        }
        /// <summary>
        /// Helper class to simulate directory work for ignore project extensions
        /// </summary>
        internal sealed class IgnoreProjectExtensionsHelper
        {
            private readonly List<string> _directoryFileNameList;

            /// <summary>
            /// Takes in a list of file names to simulate as being in a directory
            /// </summary>
            /// <param name="filesInDirectory"></param>
            internal IgnoreProjectExtensionsHelper(string[] filesInDirectory)
            {
                _directoryFileNameList = new List<string>();
                foreach (var file in filesInDirectory)
                {
                    _directoryFileNameList.Add(file);
                }
            }

            /// <summary>
            /// Mocks System.IO.GetFiles. Takes in known search patterns and returns files which
            /// are provided through the constructor
            /// </summary>
            /// <param name="path">not used</param>
            /// <param name="searchPattern">Pattern of files to return</param>
            /// <returns></returns>
            internal string[] GetFiles(string path, string searchPattern)
            {
                List<string> fileNamesToReturn = new List<string>();
                foreach (string file in _directoryFileNameList)
                {
                    if (string.Equals(searchPattern, "*.sln?", StringComparison.OrdinalIgnoreCase))
                    {
                        if (FileUtilities.IsSolutionFilename(file))
                        {
                            fileNamesToReturn.Add(file);
                        }
                    }
                    else if (string.Equals(searchPattern, "*.*proj", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Path.GetExtension(file).Contains("proj"))
                        {
                            fileNamesToReturn.Add(file);
                        }
                    }
                }
                return fileNamesToReturn.ToArray();
            }
        }

        /// <summary>
        /// Verifies that when a directory is specified that a project can be found.
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchDirectory()
        {
            string projectDirectory = Directory.CreateDirectory(Path.Combine(ObjectModelHelpers.TempProjectDir, Guid.NewGuid().ToString("N"))).FullName;

            try
            {
                string expectedProject = "project1.proj";
                string[] extensionsToIgnore = null;
                IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(new[] { expectedProject });
                string actualProject = MSBuildApp.ProcessProjectSwitch(new[] { projectDirectory }, extensionsToIgnore, projectHelper.GetFiles);

                actualProject.ShouldBe(expectedProject);
            }
            finally
            {
                RobustDelete(projectDirectory);
            }
        }

        /// <summary>
        /// Verifies that when a directory is specified and there are multiple projects that the correct error is thrown.
        /// </summary>
        [Fact]
        public void TestProcessProjectSwitchDirectoryMultipleProjects()
        {
            string projectDirectory = Directory.CreateDirectory(Path.Combine(ObjectModelHelpers.TempProjectDir, Guid.NewGuid().ToString("N"))).FullName;

            try
            {
                InitializationException exception = Should.Throw<InitializationException>(() =>
                {
                    string[] extensionsToIgnore = null;
                    IgnoreProjectExtensionsHelper projectHelper = new IgnoreProjectExtensionsHelper(new[] { "project1.proj", "project2.proj" });
                    MSBuildApp.ProcessProjectSwitch(new[] { projectDirectory }, extensionsToIgnore, projectHelper.GetFiles);
                });

                exception.Message.ShouldBe(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("AmbiguousProjectDirectoryError", projectDirectory));
            }
            finally
            {
                RobustDelete(projectDirectory);
            }
        }
        #endregion

        #region ProcessFileLoggerSwitches
        /// <summary>
        /// Test the case where no file logger switches are given, should be no file loggers attached
        /// </summary>
        [Fact]
        public void TestProcessFileLoggerSwitch1()
        {
            bool distributedFileLogger = false;
            string[] fileLoggerParameters = null;
            List<DistributedLoggerRecord> distributedLoggerRecords = new List<DistributedLoggerRecord>();

            var loggers = new List<ILogger>();
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords.Count.ShouldBe(0); // "Expected no distributed loggers to be attached"
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
        }

        /// <summary>
        /// Test the case where a central logger and distributed logger are attached
        /// </summary>
        [Fact]
        public void TestProcessFileLoggerSwitch2()
        {
            bool distributedFileLogger = true;
            string[] fileLoggerParameters = null;
            List<DistributedLoggerRecord> distributedLoggerRecords = new List<DistributedLoggerRecord>();

            var loggers = new List<ILogger>();
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected one distributed loggers to be attached"
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
        }

        /// <summary>
        /// Test the case where a central file logger is attached but no distributed logger
        /// </summary>
        [Fact]
        public void TestProcessFileLoggerSwitch3()
        {
            bool distributedFileLogger = false;
            string[] fileLoggerParameters = null;
            List<DistributedLoggerRecord> distributedLoggerRecords = new List<DistributedLoggerRecord>();

            var loggers = new List<ILogger>();
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords.Count.ShouldBe(0); // "Expected no distributed loggers to be attached"
            loggers.Count.ShouldBe(0); // "Expected a central loggers to be attached"

            // add a set of parameters and make sure the logger has those parameters
            distributedLoggerRecords = new List<DistributedLoggerRecord>();

            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "Parameter" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords.Count.ShouldBe(0); // "Expected no distributed loggers to be attached"
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"

            distributedLoggerRecords = new List<DistributedLoggerRecord>();

            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "Parameter1", "Parameter" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords.Count.ShouldBe(0); // "Expected no distributed loggers to be attached"
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
        }

        /// <summary>
        /// Test the case where a distributed file logger is attached but no central logger
        /// </summary>
        [Fact]
        public void TestProcessFileLoggerSwitch4()
        {
            bool distributedFileLogger = true;
            string[] fileLoggerParameters = null;
            List<DistributedLoggerRecord> distributedLoggerRecords = new List<DistributedLoggerRecord>();

            var loggers = new List<ILogger>();
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected a distributed logger to be attached"
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe($"logFile={Path.Combine(Directory.GetCurrentDirectory(), "MSBuild.log")}", StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"

            // Not add a set of parameters and make sure the logger has those parameters
            distributedLoggerRecords = new List<DistributedLoggerRecord>();

            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "verbosity=Normal;" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected a distributed logger to be attached"
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe($"{fileLoggerParameters[0]};logFile={Path.Combine(Directory.GetCurrentDirectory(), "MSBuild.log")}", StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"

            // Not add a set of parameters and make sure the logger has those parameters
            distributedLoggerRecords = new List<DistributedLoggerRecord>();

            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "verbosity=Normal", "" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected a distributed logger to be attached"
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe($"{fileLoggerParameters[0]};logFile={Path.Combine(Directory.GetCurrentDirectory(), "MSBuild.log")}", StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"

            // Not add a set of parameters and make sure the logger has those parameters
            distributedLoggerRecords = new List<DistributedLoggerRecord>();

            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "", "Parameter1" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected a distributed logger to be attached"
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe($";Parameter1;logFile={Path.Combine(Directory.GetCurrentDirectory(), "MSBuild.log")}", StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"

            // Not add a set of parameters and make sure the logger has those parameters
            distributedLoggerRecords = new List<DistributedLoggerRecord>();

            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "Parameter1", "verbosity=Normal;logfile=" + (NativeMethodsShared.IsWindows ? "c:\\temp\\cat.log" : "/tmp/cat.log") };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected a distributed logger to be attached"
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe(fileLoggerParameters[0] + ";" + fileLoggerParameters[1], StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"

            distributedLoggerRecords = new List<DistributedLoggerRecord>();
            loggers = new List<ILogger>();
            fileLoggerParameters = new[] { "Parameter1", "verbosity=Normal;logfile=" + Path.Combine("..", "cat.log") + ";Parameter1" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
            distributedLoggerRecords.Count.ShouldBe(1); // "Expected a distributed logger to be attached"
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe($"Parameter1;verbosity=Normal;logFile={Path.Combine(Directory.GetCurrentDirectory(), "..", "cat.log")};Parameter1", StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"

            loggers = new List<ILogger>();
            distributedLoggerRecords = new List<DistributedLoggerRecord>();
            fileLoggerParameters = new[] { "Parameter1", ";Parameter;", "", ";", ";Parameter", "Parameter;" };
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords[0].ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe($"Parameter1;Parameter;;;Parameter;Parameter;logFile={Path.Combine(Directory.GetCurrentDirectory(), "msbuild.log")}", StringCompareShould.IgnoreCase); // "Expected parameter in logger to match parameter passed in"
        }

        /// <summary>
        /// Verify when in single proc mode the file logger enables mp logging and does not show eventId
        /// </summary>
        [Fact]
        public void TestProcessFileLoggerSwitch5()
        {
            bool distributedFileLogger = false;
            string[] fileLoggerParameters = null;
            List<DistributedLoggerRecord> distributedLoggerRecords = new List<DistributedLoggerRecord>();

            var loggers = new List<ILogger>();
            MSBuildApp.ProcessDistributedFileLogger(
                           distributedFileLogger,
                           fileLoggerParameters,
                           distributedLoggerRecords);
            distributedLoggerRecords.Count.ShouldBe(0); // "Expected no distributed loggers to be attached"
            loggers.Count.ShouldBe(0); // "Expected no central loggers to be attached"
        }

        /// <summary>
        /// Verify that DistributedLoggerRecords with null CentralLogger don't cause exceptions when creating ProjectCollection
        /// This is a regression test for the issue where -dfl flag caused MSB1025 error due to null logger not being filtered.
        /// </summary>
        [Fact]
        public void TestNullCentralLoggerInDistributedLoggerRecord()
        {
            // Simulate the scenario when using -dfl flag
            // ProcessDistributedFileLogger creates a DistributedLoggerRecord with null CentralLogger
            var distributedLoggerRecords = new List<DistributedLoggerRecord>();
            bool distributedFileLogger = true;
            string[] fileLoggerParameters = null;

            MSBuildApp.ProcessDistributedFileLogger(
                distributedFileLogger,
                fileLoggerParameters,
                distributedLoggerRecords);

            // Verify that we have a distributed logger record with null central logger
            distributedLoggerRecords.Count.ShouldBe(1);
            distributedLoggerRecords[0].CentralLogger.ShouldBeNull();

            // This should not throw ArgumentNullException when creating ProjectCollection
            // The fix filters out null central loggers from the evaluationLoggers array
            var loggers = Array.Empty<ILogger>();
            Should.NotThrow(() =>
            {
                using var projectCollection = new ProjectCollection(
                    new Dictionary<string, string>(),
                    loggers: [.. loggers, .. distributedLoggerRecords.Select(d => d.CentralLogger).Where(l => l is not null)],
                    remoteLoggers: null,
                    toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                    maxNodeCount: 1,
                    onlyLogCriticalEvents: false,
                    loadProjectsReadOnly: true);
            });
        }
        #endregion

        #region ProcessConsoleLoggerSwitches
        [Fact]
        public void ProcessConsoleLoggerSwitches()
        {
            var loggers = new List<ILogger>();
            LoggerVerbosity verbosity = LoggerVerbosity.Normal;
            List<DistributedLoggerRecord> distributedLoggerRecords = new List<DistributedLoggerRecord>();
            string[] consoleLoggerParameters = { "Parameter1", ";Parameter;", "", ";", ";Parameter", "Parameter;" };

            MSBuildApp.ProcessConsoleLoggerSwitch(
                           true,
                           consoleLoggerParameters,
                           distributedLoggerRecords,
                           verbosity,
                           1,
                           loggers);
            loggers.ShouldBeEmpty("Expected no central loggers to be attached");
            distributedLoggerRecords.ShouldBeEmpty("Expected no distributed loggers to be attached");

            MSBuildApp.ProcessConsoleLoggerSwitch(
                           false,
                           consoleLoggerParameters,
                           distributedLoggerRecords,
                           verbosity,
                           1,
                           loggers);
            loggers.ShouldHaveSingleItem("Expected a central logger to be attached");
            loggers[0].ShouldBeOfType<ConsoleLogger>();
            loggers[0].Parameters.ShouldBe(
                "EnableMPLogging;SHOWPROJECTFILE=TRUE;Parameter1;Parameter;;;parameter;Parameter",
                "Expected parameter in logger to match parameters passed in",
                StringCompareShould.IgnoreCase);

            MSBuildApp.ProcessConsoleLoggerSwitch(
                          false,
                          consoleLoggerParameters,
                          distributedLoggerRecords,
                          verbosity,
                          2,
                          loggers);
            loggers.ShouldHaveSingleItem("Expected a central logger to be attached");
            distributedLoggerRecords.ShouldHaveSingleItem("Expected a distributed logger to be attached");
            DistributedLoggerRecord distributedLogger = distributedLoggerRecords[0];
            distributedLogger.CentralLogger.ShouldBeOfType<ConsoleLogger>();
            distributedLogger.CentralLogger.Parameters.ShouldBe(
                "SHOWPROJECTFILE=TRUE;Parameter1;Parameter;;;parameter;Parameter",
                "Expected parameter in logger to match parameters passed in",
                StringCompareShould.IgnoreCase);
            distributedLogger.ForwardingLoggerDescription.LoggerSwitchParameters.ShouldBe(
                "SHOWPROJECTFILE=TRUE;Parameter1;Parameter;;;Parameter;Parameter;FORWARDPROJECTCONTEXTEVENTS",
                "Expected parameter in logger to match parameter passed in + FORWARDPROJECTCONTEXTEVENTS",
                StringCompareShould.IgnoreCase);
        }
        #endregion

        [Fact]
        public void RestoreFirstReevaluatesImportGraph()
        {
            string guid = Guid.NewGuid().ToString("N");

            string projectContents = ObjectModelHelpers.CleanupFileContents($@"<Project>

  <PropertyGroup>
    <RestoreFirstProps>{Guid.NewGuid():N}.props</RestoreFirstProps>
  </PropertyGroup>

  <Import Project=""$(RestoreFirstProps)"" Condition=""Exists($(RestoreFirstProps))""/>

  <Target Name=""Build"">
    <Error Text=""PropertyA does not have a value defined"" Condition="" '$(PropertyA)' == '' "" />
    <Message Text=""PropertyA's value is &quot;$(PropertyA)&quot;"" />
  </Target>

  <Target Name=""Restore"">
    <ItemGroup>
      <Lines Include=""&lt;Project ToolsVersion=&quot;Current&quot;&gt;&lt;PropertyGroup&gt;&lt;PropertyA&gt;{guid}&lt;/PropertyA&gt;&lt;/PropertyGroup&gt;&lt;/Project&gt;"" />
    </ItemGroup>

    <WriteLinesToFile File=""$(RestoreFirstProps)"" Lines=""@(Lines)"" Overwrite=""true"" />
  </Target>

</Project>");

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, arguments: "/restore");

            logContents.ShouldContain(guid);
        }

        [Fact]
        public void RestoreFirstClearsProjectRootElementCache()
        {
            string guid1 = Guid.NewGuid().ToString("N");
            string guid2 = Guid.NewGuid().ToString("N");
            string restoreFirstProps = $"{Guid.NewGuid():N}.props";

            string projectContents = ObjectModelHelpers.CleanupFileContents($@"<Project>

  <PropertyGroup>
    <RestoreFirstProps>{restoreFirstProps}</RestoreFirstProps>
  </PropertyGroup>

  <Import Project=""$(RestoreFirstProps)"" Condition=""Exists($(RestoreFirstProps))""/>

  <Target Name=""Build"">
    <Error Text=""PropertyA does not have a value defined"" Condition="" '$(PropertyA)' == '' "" />
    <Message Text=""PropertyA's value is &quot;$(PropertyA)&quot;"" />
  </Target>

  <Target Name=""Restore"">
    <Message Text=""PropertyA's value is &quot;$(PropertyA)&quot;"" />
    <ItemGroup>
      <Lines Include=""&lt;Project ToolsVersion=&quot;Current&quot;&gt;&lt;PropertyGroup&gt;&lt;PropertyA&gt;{guid2}&lt;/PropertyA&gt;&lt;/PropertyGroup&gt;&lt;/Project&gt;"" />
    </ItemGroup>

    <WriteLinesToFile File=""$(RestoreFirstProps)"" Lines=""@(Lines)"" Overwrite=""true"" />
  </Target>

</Project>");

            IDictionary<string, string> preExistingProps = new Dictionary<string, string>
            {
                { restoreFirstProps, $@"<Project ToolsVersion=""Current"">
  <PropertyGroup>
    <PropertyA>{guid1}</PropertyA>
  </PropertyGroup>
</Project>"
                }
            };

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, filesToCreate: preExistingProps, arguments: "/restore");

            logContents.ShouldContain(guid1);
            logContents.ShouldContain(guid2);
        }

        [Fact]
        public void RestoreIgnoresMissingImports()
        {
            string guid1 = Guid.NewGuid().ToString("N");
            string guid2 = Guid.NewGuid().ToString("N");
            string restoreFirstProps = $"{Guid.NewGuid():N}.props";

            string projectContents = ObjectModelHelpers.CleanupFileContents($@"<Project>

  <PropertyGroup>
    <RestoreFirstProps>{restoreFirstProps}</RestoreFirstProps>
  </PropertyGroup>

  <Import Project=""$(RestoreFirstProps)"" />

  <Target Name=""Build"">
    <Error Text=""PropertyA does not have a value defined"" Condition="" '$(PropertyA)' == '' "" />
    <Message Text=""PropertyA's value is &quot;$(PropertyA)&quot;"" />
  </Target>

  <Target Name=""Restore"">
    <Message Text=""PropertyA's value is &quot;$(PropertyA)&quot;"" />
    <ItemGroup>
      <Lines Include=""&lt;Project ToolsVersion=&quot;Current&quot;&gt;&lt;PropertyGroup&gt;&lt;PropertyA&gt;{guid2}&lt;/PropertyA&gt;&lt;/PropertyGroup&gt;&lt;/Project&gt;"" />
    </ItemGroup>

    <WriteLinesToFile File=""$(RestoreFirstProps)"" Lines=""@(Lines)"" Overwrite=""true"" />
  </Target>

</Project>");

            IDictionary<string, string> preExistingProps = new Dictionary<string, string>
            {
                { restoreFirstProps, $@"<Project ToolsVersion=""Current"">
  <PropertyGroup>
    <PropertyA>{guid1}</PropertyA>
  </PropertyGroup>
</Project>"
                }
            };

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, filesToCreate: preExistingProps, arguments: "/restore");

            logContents.ShouldContain(guid1);
            logContents.ShouldContain(guid2);
        }

        /// <summary>
        /// When specifying /t:restore, fail when an SDK can't be resolved.  Previous behavior was to try and continue anyway but then "restore" would succeed and build workflows continue on.
        /// </summary>
        [Fact]
        public void RestoreFailsOnUnresolvedSdk()
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents(
$@"<Project>
  <Sdk Name=""UnresolvedSdk"" />
  <Target Name=""Restore"">
    <Message Text=""Restore target ran"" />
  </Target>
</Project>");

            string logContents = ExecuteMSBuildExeExpectFailure(projectContents, arguments: "/t:restore");

            logContents.ShouldContain("error MSB4236: The SDK 'UnresolvedSdk' specified could not be found.");
        }

        /// <summary>
        /// Verifies restore will run InitialTargets.
        /// </summary>
        [Fact]
        public void RestoreRunsInitialTargets()
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents(
                @"<Project DefaultTargets=""Build"" InitialTargets=""InitialTarget"">
  <Target Name=""InitialTarget"">
    <Message Text=""InitialTarget target ran&quot;"" />
  </Target>
  <Target Name=""Restore"">
    <Message Text=""Restore target ran&quot;"" />
  </Target>
  <Target Name=""Build"">
    <Message Text=""Build target ran&quot;"" />
  </Target>
</Project>");

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, arguments: "/t:restore");

            logContents.ShouldContain("InitialTarget target ran");
            logContents.ShouldContain("Restore target ran");
        }

        /// <summary>
        /// Regression test for dotnet/msbuild#14274 / dotnet/sdk#55245: restore must not inject the ExcludeRestorePackageImports
        /// global property. Doing so aligns MSBuild's restore evaluation with the global property set NuGet's inner restore walk
        /// uses, which makes a nonexistent &lt;ProjectReference&gt; leak into NuGet's _GenerateRestoreGraphProjectEntry MSBuild call
        /// (which does not skip nonexistent projects) and fail with MSB3202 instead of being skipped.
        /// </summary>
        [Fact]
        public void RestoreDoesNotInjectExcludeRestorePackageImports()
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents(
                @"<Project>
  <Target Name=""Restore"">
    <Message Text=""ExcludeRestorePackageImports=[$(ExcludeRestorePackageImports)]"" Importance=""High"" />
  </Target>
</Project>");

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, arguments: "/t:restore");

            // The property must remain empty; MSBuild must not set it during restore.
            logContents.ShouldContain("ExcludeRestorePackageImports=[]");
        }

        /// <summary>
        /// We check if there is only one target name specified and this logic caused a regression: https://github.com/dotnet/msbuild/issues/3317
        /// </summary>
        [Fact]
        public void MultipleTargetsDoesNotCrash()
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents($@"<Project>
  <Target Name=""Target1"">
    <Message Text=""7514CB1641A948D0A3930C5EC2DC1940"" />
  </Target>
  <Target Name=""Target2"">
    <Message Text=""E2C73B5843F94B63B067D9BEB2C4EC52"" />
  </Target>
</Project>");

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, arguments: "/t:Target1 /t:Target2");

            logContents.ShouldContain("7514CB1641A948D0A3930C5EC2DC1940", customMessage: logContents);
            logContents.ShouldContain("E2C73B5843F94B63B067D9BEB2C4EC52", customMessage: logContents);
        }

        [Theory]
        [InlineData("-logger:,\"nonExistentlogger.dll\",IsOptional;Foo", "nonExistentLogger.dll")]
        [InlineData("-logger:ClassA,\"nonExistentlogger.dll\",IsOptional;Foo", "ClassA")]
        [InlineData("-logger:,\"nonExistentlogger.dll\",IsOptional,OptionB,OptionC", "nonExistentLogger.dll")]
        [InlineData("-distributedlogger:,\"nonExistentlogger.dll\",IsOptional;Foo", "nonExistentLogger.dll")]
        [InlineData("-distributedlogger:ClassA,\"nonExistentlogger.dll\",IsOptional;Foo", "ClassA")]
        [InlineData("-distributedlogger:,\"nonExistentlogger.dll\",IsOptional,OptionB,OptionC", "nonExistentLogger.dll")]
        public void MissingOptionalLoggersAreIgnored(string logger, string expectedLoggerName)
        {
            string projectString =
                "<Project>" +
                "<Target Name=\"t\"><Message Text=\"Hello\"/></Target>" +
                "</Project>";
            var tempDir = _env.CreateFolder();
            var projectFile = tempDir.CreateFile("missingloggertest.proj", projectString);

            var parametersLoggerOptional = $"{logger} -verbosity:diagnostic \"{projectFile.Path}\"";

            var output = RunnerUtilities.ExecMSBuild(parametersLoggerOptional, out bool successfulExit, _output);
            successfulExit.ShouldBe(true);
            output.ShouldContain("Hello", customMessage: output);
            output.ShouldContain($"The specified logger \"{expectedLoggerName}\" could not be created and will not be used.", customMessage: output);
        }

        [Theory]
        [InlineData("-logger:,CustomLogger.dll", "CustomLogger.dll")]
        [InlineData("-logger:,Logger.dll", "Logger.dll")]
        public void LoggerThrowsIOExceptionWhenDllNotFound(string logger, string expectedLoggerName)
        {
            string projectString = "<Project><Target Name=\"t\"><Message Text=\"Hello\"/></Target></Project>";
            var tempDir = _env.CreateFolder();
            var projectFile = tempDir.CreateFile("iologgertest.proj", projectString);

            var parametersLogger = $"{logger} -verbosity:diagnostic \"{projectFile.Path}\"";

            var output = RunnerUtilities.ExecMSBuild(parametersLogger, out bool successfulExit, _output);
            successfulExit.ShouldBe(false);

            output.ShouldContain($"Cannot create an instance of the logger {expectedLoggerName}.", customMessage: output);
        }

        [Theory]
        [InlineData("-logger:,BadFile.dll", "BadFile.dll")]
        [InlineData("-distributedlogger:,BadFile.dll", "BadFile.dll")]
        public void LoggerThrowsBadImageFormatExceptionWhenFileIsInvalid(string logger, string expectedLoggerName)
        {
            string projectString = "<Project><Target Name=\"t\"><Message Text=\"Hello\"/></Target></Project>";
            var tempDir = _env.CreateFolder();
            var projectFile = tempDir.CreateFile("badimagetest.proj", projectString);

            var dllFilePath = Path.Combine(tempDir.Path, expectedLoggerName);
            File.WriteAllText(dllFilePath, "Invalid content, not a valid .NET assembly.");

            var loggerParam = $"\"{logger}\"";
            var parametersLogger = $"{loggerParam} -verbosity:diagnostic \"{projectFile.Path}\"";

            var output = RunnerUtilities.ExecMSBuild(parametersLogger, out bool successfulExit, _output);
            successfulExit.ShouldBe(false);

            output.ShouldContain($"Cannot create an instance of the logger {expectedLoggerName}.", customMessage: output);
        }

        [Theory]
        [InlineData("MemberAccessException", "-logger:,", "CustomLogger.dll")]
        [InlineData("MemberAccessException", "-distributedlogger:,", "CustomLogger.dll")]
        public void LoggerThrowsMemberAccessExceptionWhenClassIsInvalid(string memberAccess, string loggerTemplate, string expectedLoggerName)
        {
            using (var env = TestEnvironment.Create())
            {
                string projectContent = "<Project><Target Name=\"t\"><Message Text=\"Hello\"/></Target></Project>";
                var tempDir = _env.CreateFolder();

                (string projectFilePath, string tempLoggerProjDir) = CopyTestAssetsToTestEnv(tempDir, projectContent, memberAccess);

                string loggerBuildLog = RunnerUtilities.ExecBootstrapedMSBuild(
                    $"\"{Path.Combine(tempLoggerProjDir, "CustomLogger.csproj")}\" -restore -verbosity:n", out bool success);

                var loggerDllPath = Path.Combine(tempLoggerProjDir, "artifacts", "bin", "netstandard2.0", expectedLoggerName);
                var loggerSwitch = $"{loggerTemplate}\"{loggerDllPath}\"";
                var mainBuildParameters = $"\"{projectFilePath}\" -restore {loggerSwitch} -verbosity:diagnostic";

                string mainBuildLog = RunnerUtilities.ExecBootstrapedMSBuild(
                    mainBuildParameters,
                    out bool successfulExit);

                mainBuildLog.ShouldContain($"Cannot create an instance of the logger {loggerDllPath}.", customMessage: mainBuildLog);
            }
        }

        [Theory]
        [InlineData("TargetInvocationException", "-logger:,", "FaultyLogger.dll")]
        [InlineData("TargetInvocationException", "-distributedlogger:,", "FaultyLogger.dll")]
        public void LoggerThrowsTargetInvocationException(string targetInvocation, string loggerTemplate, string expectedLoggerName)
        {
            using (var env = TestEnvironment.Create())
            {
                string projectContent = "<Project><Target Name=\"t\"><Message Text=\"Hello\"/></Target></Project>";
                var tempDir = _env.CreateFolder();

                (string projectFilePath, string tempLoggerProjDir) = CopyTestAssetsToTestEnv(tempDir, projectContent, targetInvocation);

                string loggerBuildLog = RunnerUtilities.ExecBootstrapedMSBuild(
                $"{Path.Combine(tempLoggerProjDir, $"FaultyLogger.csproj")} -restore -verbosity:n", out bool success);

                var loggerDllPath = Path.Combine(tempLoggerProjDir, "artifacts", "bin", "netstandard2.0", expectedLoggerName);
                var loggerSwitch = $"{loggerTemplate}{loggerDllPath}";
                var mainBuildParameters = $"{projectFilePath} -restore {loggerSwitch} -verbosity:diagnostic";

                string mainBuildLog = RunnerUtilities.ExecBootstrapedMSBuild(
                    mainBuildParameters,
                    out bool successfulExit);

                successfulExit.ShouldBeFalse(mainBuildLog);
                mainBuildLog.ShouldContain("The logger failed unexpectedly.");
            }
        }

        [Theory]
        [InlineData("/interactive")]
        [InlineData("/p:NuGetInteractive=true")]
        [InlineData("/interactive /p:NuGetInteractive=true")]
        public void InteractiveSetsBuiltInProperty(string arguments)
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents(@"<Project>

  <Target Name=""Build"">
    <Message Text=""MSBuildInteractive = [$(MSBuildInteractive)]"" />
  </Target>

</Project>");

            string logContents = ExecuteMSBuildExeExpectSuccess(projectContents, arguments: arguments);

            logContents.ShouldContain("MSBuildInteractive = [true]");
        }

        /// <summary>
        /// Regression test for https://github.com/dotnet/msbuild/issues/4631
        /// </summary>
        [Fact]
        public void BinaryLogContainsImportedFiles()
        {
            var testProject = _env.CreateFile("Importer.proj", ObjectModelHelpers.CleanupFileContents(@"
            <Project>
                <Import Project=""TestProject.proj"" />

                <Target Name=""Build"">
                </Target>

            </Project>"));

            _env.CreateFile("TestProject.proj", @"
            <Project>
              <Target Name=""Build"">
                <Message Text=""Hello from TestProject!"" />
              </Target>
            </Project>
            ");

            string binLogLocation = _env.DefaultTestDirectory.Path;

            string output = RunnerUtilities.ExecMSBuild($"\"{testProject.Path}\" \"/bl:{binLogLocation}/output.binlog\"", out var success, _output);

            success.ShouldBeTrue(output);

            RunnerUtilities.ExecMSBuild($"\"{binLogLocation}/output.binlog\" \"/bl:{binLogLocation}/replay.binlog;ProjectImports=ZipFile\"", out success, _output);

            using ZipArchive archive = ZipFile.OpenRead($"{binLogLocation}/replay.ProjectImports.zip");
            archive.Entries.ShouldContain(e => e.FullName.EndsWith(".proj", StringComparison.OrdinalIgnoreCase), 2);
        }

        [Fact]
        public void MultipleBinaryLogsCreatesMultipleFiles()
        {
            var testProject = _env.CreateFile("TestProject.proj", @"
            <Project>
              <Target Name=""Build"">
                <Message Text=""Hello World!"" />
              </Target>
            </Project>
            ");

            string binLogLocation = _env.DefaultTestDirectory.Path;
            string binLog1 = Path.Combine(binLogLocation, "1.binlog");
            string binLog2 = Path.Combine(binLogLocation, "2.binlog");
            string binLog3 = Path.Combine(binLogLocation, "3.binlog");

            string output = RunnerUtilities.ExecMSBuild($"\"{testProject.Path}\" \"/bl:{binLog1}\" \"/bl:{binLog2}\" \"/bl:{binLog3}\"", out var success, _output);

            success.ShouldBeTrue(output);

            // Verify all three binlog files exist
            File.Exists(binLog1).ShouldBeTrue("First binlog file should exist");
            File.Exists(binLog2).ShouldBeTrue("Second binlog file should exist");
            File.Exists(binLog3).ShouldBeTrue("Third binlog file should exist");

            // Verify all files have content (are not empty)
            new FileInfo(binLog1).Length.ShouldBeGreaterThan(0, "First binlog should not be empty");
            new FileInfo(binLog2).Length.ShouldBeGreaterThan(0, "Second binlog should not be empty");
            new FileInfo(binLog3).Length.ShouldBeGreaterThan(0, "Third binlog should not be empty");

            // Verify all files are identical (have the same content)
            byte[] file1Bytes = File.ReadAllBytes(binLog1);
            byte[] file2Bytes = File.ReadAllBytes(binLog2);
            byte[] file3Bytes = File.ReadAllBytes(binLog3);

            file1Bytes.SequenceEqual(file2Bytes).ShouldBeTrue("First and second binlog should be identical");
            file1Bytes.SequenceEqual(file3Bytes).ShouldBeTrue("First and third binlog should be identical");
        }

        [Fact]
        public void MultipleBinaryLogsWithDuplicatesCreateDistinctFiles()
        {
            var testProject = _env.CreateFile("TestProject.proj", @"
            <Project>
              <Target Name=""Build"">
                <Message Text=""Hello World!"" />
              </Target>
            </Project>
            ");

            string binLogLocation = _env.DefaultTestDirectory.Path;
            string binLog1 = Path.Combine(binLogLocation, "1.binlog");
            string binLog2 = Path.Combine(binLogLocation, "2.binlog");

            // Specify binLog1 twice - should only create two distinct files
            string output = RunnerUtilities.ExecMSBuild($"\"{testProject.Path}\" \"/bl:{binLog1}\" \"/bl:{binLog2}\" \"/bl:{binLog1}\"", out var success, _output);

            success.ShouldBeTrue(output);

            // Verify both binlog files exist
            File.Exists(binLog1).ShouldBeTrue("First binlog file should exist");
            File.Exists(binLog2).ShouldBeTrue("Second binlog file should exist");

            // Verify both files are identical
            byte[] file1Bytes = File.ReadAllBytes(binLog1);
            byte[] file2Bytes = File.ReadAllBytes(binLog2);

            file1Bytes.SequenceEqual(file2Bytes).ShouldBeTrue("Binlog files should be identical");
        }

        [Fact]
        public void MultipleBinaryLogsWithDifferentConfigurationsCreatesSeparateLoggers()
        {
            var testProject = _env.CreateFile("TestProject.proj", @"
            <Project>
              <Import Project=""Imported.proj"" />
              <Target Name=""Build"">
                <Message Text=""Hello World!"" />
              </Target>
            </Project>
            ");

            _env.CreateFile("Imported.proj", @"
            <Project>
              <PropertyGroup>
                <TestProp>Value</TestProp>
              </PropertyGroup>
            </Project>
            ");

            string binLogLocation = _env.DefaultTestDirectory.Path;
            string binLog1 = Path.Combine(binLogLocation, "with-imports.binlog");
            string binLog2 = Path.Combine(binLogLocation, "no-imports.binlog");

            // One with default imports, one with ProjectImports=None
            string output = RunnerUtilities.ExecMSBuild($"\"{testProject.Path}\" \"/bl:{binLog1}\" \"/bl:{binLog2};ProjectImports=None\"", out var success, _output);

            success.ShouldBeTrue(output);

            // Verify both binlog files exist
            File.Exists(binLog1).ShouldBeTrue("First binlog file should exist");
            File.Exists(binLog2).ShouldBeTrue("Second binlog file should exist");

            // Verify files are different sizes (one has imports embedded, one doesn't)
            long size1 = new FileInfo(binLog1).Length;
            long size2 = new FileInfo(binLog2).Length;

            size1.ShouldBeGreaterThan(size2, "Binlog with imports should be larger than one without");
        }

        [Theory]
        [InlineData("-warnaserror", "", "", false)]
        [InlineData("-warnaserror -warnnotaserror:FOR123", "", "", true)]
        [InlineData("-err: -warnnotaserror:FOR1234", "", "", false)]
        [InlineData("-warnaserror", "", "FOR123", true)]
        [InlineData("-warnaserror:FOR123", "", "FOR123", false)]
        [InlineData("", "FOR123", "FOR123", false)]
        [InlineData("", "", "FOR123", true)]
        [InlineData("-warnaserror:FOR1234 -warnnotaserror:FOR123", "", "", false)] // The task should fire as a warning, but this should fail for having warnnotaserror used incorrectly.
        public void EndToEndWarnAsErrors(string switches, string errorCodes, string notErrorCodes, bool expectedSuccess)
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents(@$"<Project>
<PropertyGroup>
<MSBuildWarningsAsErrors>{errorCodes}</MSBuildWarningsAsErrors>
<MSBuildWarningsNotAsErrors>{notErrorCodes}</MSBuildWarningsNotAsErrors>
</PropertyGroup>
  <Target Name=""IssueWarning"">
    <Warning Text=""Warning!"" Code=""FOR123"" />
  </Target>

</Project>");

            TransientTestProjectWithFiles testProject = _env.CreateTestProjectWithFiles(projectContents);

            RunnerUtilities.ExecMSBuild($"\"{testProject.ProjectFile}\" {switches} ", out bool success, _output);

            success.ShouldBe(expectedSuccess);
        }

        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        [Fact]
        public void BuildSlnOutOfProc()
        {
            string solutionFileContents =
@"Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 16
Project('{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}') = 'TestProject', 'TestProject.proj', '{6185CC21-BE89-448A-B3C0-D1C27112E595}'
EndProject
Global
GlobalSection(SolutionConfigurationPlatforms) = preSolution
    Debug|Mixed Platforms = Debug|Mixed Platforms
    Release|Any CPU = Release|Any CPU
EndGlobalSection
GlobalSection(ProjectConfigurationPlatforms) = postSolution
    {6185CC21-BE89-448A-B3C0-D1C27112E595}.Debug|Mixed Platforms.ActiveCfg = CSConfig1|Any CPU
    {6185CC21-BE89-448A-B3C0-D1C27112E595}.Debug|Mixed Platforms.Build.0 = CSConfig1|Any CPU
EndGlobalSection
EndGlobal
                ".Replace("'", "\"");

            var testSolution = _env.CreateFile("TestSolution.sln", ObjectModelHelpers.CleanupFileContents(solutionFileContents));

            string testMessage = "Hello from TestProject!";
            _env.CreateFile("TestProject.proj", @$"
            <Project>
              <Target Name=""Build"">
                <Message Text=""{testMessage}"" />
              </Target>
            </Project>
            ");

            _env.SetEnvironmentVariable("MSBUILDNOINPROCNODE", "1");

            string output = RunnerUtilities.ExecMSBuild($"\"{testSolution.Path}\" /p:Configuration=Debug", out var success, _output);

            success.ShouldBeTrue(output);
            output.ShouldContain(testMessage);
        }

        /// <summary>
        /// Helper task used by <see cref="EndToEndMinimumMessageImportance"/> to verify <see cref="TaskLoggingHelper.LogsMessagesOfImportance"/>.
        /// </summary>
        public class MessageImportanceCheckingTask : Task
        {
            public int ExpectedMinimumMessageImportance { get; set; }

            public override bool Execute()
            {
                bool shouldLogHigh = Log.LogsMessagesOfImportance(MessageImportance.High);
                bool shouldLogNormal = Log.LogsMessagesOfImportance(MessageImportance.Normal);
                bool shouldLogLow = Log.LogsMessagesOfImportance(MessageImportance.Low);
                var value = (MessageImportance)ExpectedMinimumMessageImportance;
                var result = value switch
                {
                    MessageImportance.High - 1 => !shouldLogHigh && !shouldLogNormal && !shouldLogLow,
                    MessageImportance.High => shouldLogHigh && !shouldLogNormal && !shouldLogLow,
                    MessageImportance.Normal => shouldLogHigh && shouldLogNormal && !shouldLogLow,
                    MessageImportance.Low => shouldLogHigh && shouldLogNormal && shouldLogLow,
                    _ => false
                };
                if (!result)
                {
                    var enumName =
                        value == MessageImportance.High - 1
                        ? "Nothing"
#if NET
                        : Enum.GetName(value);
#else
                        : Enum.GetName(typeof(MessageImportance), value);
#endif

                    Log.LogError($"Expected minimum message importance {enumName} did not match actual logging behavior:\n" +
                                 $"\tShouldLogHigh={shouldLogHigh}, ShouldLogNormal={shouldLogNormal}, ShouldLogLow={shouldLogLow}");
                }
                return result;
            }
        }

        [Theory]
        [InlineData("", true)]
        [InlineData("/tl:true", false)]
        [InlineData("/nologo", false)]
        [InlineData("/getProperty:p", false)]
        public void EndToEndVersionMessage(string arguments, bool shouldContainVersionMessage)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            string projectContents = ObjectModelHelpers.CleanupFileContents("""
                                                                            <Project>
                                                                                <Target Name="Hello">
                                                                                </Target>
                                                                            </Project>
                                                                            """);

            TransientTestProjectWithFiles testProject = testEnvironment.CreateTestProjectWithFiles(projectContents);

            string output = RunnerUtilities.ExecMSBuild($"{arguments} \"{testProject.ProjectFile}\"", out bool success, _output);
            success.ShouldBeTrue();

            string expectedVersionString =
                ResourceUtilities.FormatResourceStringStripCodeAndKeyword("MSBuildVersionMessage",
                    ProjectCollection.DisplayVersion, NativeMethodsShared.FrameworkName);

            if (shouldContainVersionMessage)
            {
                output.ShouldContain(expectedVersionString);
            }
            else
            {
                output.ShouldNotContain(expectedVersionString);
            }
        }

        [Theory]
        [MemberData(nameof(MinimumMessageImportanceTestData))]
        public void EndToEndMinimumMessageImportance_InProc(string arguments, MessageImportance expectedMinimumMessageImportance)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();

            string projectContents = GenerateMessageImportanceProjectFile(expectedMinimumMessageImportance);

            TransientTestProjectWithFiles testProject = testEnvironment.CreateTestProjectWithFiles(projectContents);

            // If /bl is specified, set a path for the binlog that is defined by the test environment
            string pattern = @"/v:(\w+)\s/b";
            Match match = Regex.Match(arguments, pattern);
            if (match.Success)
            {
                string binlogPath = Path.Combine(testProject.TestRoot, match.Groups[1] + ".binlog");
                arguments = arguments.Replace("/bl", $"/bl:{binlogPath}");
            }

            // Build in-proc only.
            RunnerUtilities.ExecMSBuild($"{arguments} \"{testProject.ProjectFile}\"", out bool success, _output);
            success.ShouldBeTrue();
        }

        [Theory]
        [MemberData(nameof(MinimumMessageImportanceTestData))]
        public void EndToEndMinimumMessageImportance_OutOfProc(string arguments, MessageImportance expectedMinimumMessageImportance)
        {
            using var testEnvironment = TestEnvironment.Create();

            // NOTE for this test: out of proc nodes _always_ log every message, so we rewrite the expected minimum message importance to accept every message.
            expectedMinimumMessageImportance = MessageImportance.Low;

            string projectContents = GenerateMessageImportanceProjectFile(expectedMinimumMessageImportance);

            TransientTestProjectWithFiles testProject = testEnvironment.CreateTestProjectWithFiles(projectContents);

            // If /bl is specified, set a path for the binlog that is defined by the test environment
            string pattern = @"/v:(\w+)\s/b";
            Match match = Regex.Match(arguments, pattern);
            if (match.Success)
            {
                string binlogPath = Path.Combine(testProject.TestRoot, match.Groups[1] + ".binlog");
                arguments = arguments.Replace("/bl", $"/bl:{binlogPath}");
            }

            // Build out-of-proc only.
            testEnvironment.SetEnvironmentVariable("MSBUILDNOINPROCNODE", "1");
            testEnvironment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");
            RunnerUtilities.ExecMSBuild($"{arguments} \"{testProject.ProjectFile}\"", out bool success, _output);
            success.ShouldBeTrue();
        }

        [Theory]
        [InlineData("-v:diag -m:1 -tl:off")]
        [InlineData("-v:diag -m -tl:off")]
        [InlineData("-v:m -m:1 -tl:off")]
        [InlineData("-v:m -m -tl:off")]
        [InlineData("-v:diag -m:1 -tl:on")]
        [InlineData("-v:diag -m -tl:on")]
        [InlineData("-v:m -m:1 -tl:on")]
        [InlineData("-v:m -m -tl:on")]
        public void PreprocessProjectWell(string arguments)
        {
            string projectContents = ObjectModelHelpers.CleanupFileContents(
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>netstandard2.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            TransientTestProjectWithFiles testProject = testEnvironment.CreateTestProjectWithFiles(projectContents);
            var preprocessFile = Path.Combine(testProject.TestRoot, "Preprocess.xml");
            arguments += $" -pp:{preprocessFile}";

            string output = RunnerUtilities.ExecBootstrapedMSBuild($"{arguments} \"{testProject.ProjectFile}\"", out bool success, outputHelper: _output, attachProcessId: false);
            success.ShouldBeTrue();
            File.Exists(preprocessFile).ShouldBeTrue();
        }

#if FEATURE_ASSEMBLYLOADCONTEXT
        /// <summary>
        /// Ensure that tasks get loaded into their own <see cref="System.Runtime.Loader.AssemblyLoadContext"/>.
        /// </summary>
        /// <remarks>
        /// When loading a task from a test assembly in a test within that assembly, the assembly is already loaded
        /// into the default context. So put the test here and isolate the task into an MSBuild that runs in its
        /// own process, causing it to newly load the task (test) assembly in a new ALC.
        /// </remarks>
        [Fact]
        public void TasksGetAssemblyLoadContexts()
        {
            string customTaskPath = Assembly.GetExecutingAssembly().Location;

            string projectContents = $@"<Project ToolsVersion=`msbuilddefaulttoolsversion` xmlns=`msbuildnamespace`>
  <UsingTask TaskName=`ValidateAssemblyLoadContext` AssemblyFile=`{customTaskPath}` />

  <Target Name=`Build`>
    <ValidateAssemblyLoadContext />
  </Target>
</Project>";

            ExecuteMSBuildExeExpectSuccess(projectContents);
        }

#endif

        [Fact]
        public void ThrowsWhenMaxCpuCountTooLargeForMultiThreadedAndForceAllTasksOutOfProc()
        {
            string projectContent = """
                <Project>
                </Project>
                """;
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEALLTASKSOUTOFPROC", "1");
            string project = testEnvironment.CreateTestProjectWithFiles("project.proj", projectContent).ProjectFile;

            MSBuildApp.Execute([@"c:\bin\msbuild.exe", project, "/m:257 /mt"]).ShouldBe(MSBuildApp.ExitType.SwitchError);
        }

        [Fact]
        public void MSBuildForceMultiThreadedEnvironmentVariableEnablesMultiThreadedMode()
        {
            // When MSBUILDFORCEMULTITHREADED=1 is set, IsMultiThreadedEnabled should return true
            // even when the -multiThreaded / -mt switch is not passed on the command line.
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", "1");
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineSwitches switches = new CommandLineSwitches();
            switches.IsParameterizedSwitchSet(CommandLineSwitches.ParameterizedSwitch.MultiThreaded).ShouldBeFalse();

            MSBuildApp.IsMultiThreadedEnabled(switches).ShouldBeTrue();
        }

        [Theory]
        [InlineData("/mt", null, true)]
        [InlineData("/mt:true", null, true)]
        [InlineData("/mt:false", null, false)]
        [InlineData("/mt:false", "/mt", true)]
        [InlineData("/mt", "/mt:false", false)]
        [InlineData("/mt:false", "/mt:true", true)]
        [InlineData("/mt:true", "/mt:false", false)]
        public void MultiThreadedSwitchUsesLatestValue(string firstArgument, string secondArgument, bool expected)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();
            parser.GatherCommandLineSwitches(
                secondArgument is null ? [firstArgument] : [firstArgument, secondArgument],
                switches);

            switches.HaveErrors().ShouldBeFalse();
            MSBuildApp.IsMultiThreadedEnabled(switches).ShouldBe(expected);
        }

        [Fact]
        public void MSBuildForceMultiThreadedEnvironmentVariableOverridesSwitch()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", "1");
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();
            parser.GatherCommandLineSwitches(["/mt:false"], switches);

            MSBuildApp.IsMultiThreadedEnabled(switches).ShouldBeTrue();
        }

        [Fact]
        public void MSBuildEnableMultiThreadedEnvironmentVariableEnablesMultiThreadedModeByDefault()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", "1");

            MSBuildApp.IsMultiThreadedEnabled(new CommandLineSwitches()).ShouldBeTrue();
        }

        [Fact]
        public void MultiThreadedSwitchOverridesEnableEnvironmentVariable()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", "1");

            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();
            parser.GatherCommandLineSwitches(["/mt:false"], switches);

            MSBuildApp.IsMultiThreadedEnabled(switches).ShouldBeFalse();
        }

        [Theory]
        // Auto-response-file value, command-line value, expected result. The command line has higher
        // priority, so its value must win regardless of what the response file supplied.
        [InlineData("/mt", "/mt:false", false)]
        [InlineData("/mt:true", "/mt:false", false)]
        [InlineData("/mt:false", "/mt", true)]
        [InlineData("/mt:false", "/mt:true", true)]
        public void MultiThreadedSwitchFromCommandLineWinsOverResponseFile(string responseFileArgument, string commandLineArgument, bool expected)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineParser parser = new CommandLineParser();

            CommandLineSwitches switchesFromAutoResponseFile = new CommandLineSwitches();
            parser.GatherCommandLineSwitches([responseFileArgument], switchesFromAutoResponseFile);

            CommandLineSwitches switchesNotFromAutoResponseFile = new CommandLineSwitches();
            parser.GatherCommandLineSwitches([commandLineArgument], switchesNotFromAutoResponseFile);

            // Uses the production merge so a regression in response-file priority is caught here.
            CommandLineSwitches combined = MSBuildApp.CombineSwitchesRespectingPriority(
                switchesFromAutoResponseFile,
                switchesNotFromAutoResponseFile,
                string.Empty);

            MSBuildApp.IsMultiThreadedEnabled(combined).ShouldBe(expected);
        }

        [Fact]
        public void MultiThreadedSwitchRejectsInvalidBooleanValue()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();
            parser.GatherCommandLineSwitches(["/mt:invalid"], switches);

            CommandLineSwitchException exception = Should.Throw<CommandLineSwitchException>(
                () => MSBuildApp.IsMultiThreadedEnabled(switches));
            exception.Message.ShouldContain("MSB1072");
        }

        [Fact]
        public void PrecomputeIsDisabledByDefault()
        {
            MSBuildApp.IsPrecomputeEnabled(new CommandLineSwitches()).ShouldBeFalse();
        }

        [Theory]
        [InlineData("/precompute", null, true)]
        [InlineData("/precompute:true", null, true)]
        [InlineData("/precompute:false", null, false)]
        [InlineData("/precompute:false", "/precompute", true)]
        [InlineData("/precompute", "/precompute:false", false)]
        [InlineData("/precompute:false", "/precompute:true", true)]
        [InlineData("/precompute:true", "/precompute:false", false)]
        public void PrecomputeSwitchUsesLatestValue(string firstArgument, string secondArgument, bool expected)
        {
            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();
            parser.GatherCommandLineSwitches(
                secondArgument is null ? [firstArgument] : [firstArgument, secondArgument],
                switches);

            switches.HaveErrors().ShouldBeFalse();
            MSBuildApp.IsPrecomputeEnabled(switches).ShouldBe(expected);
        }

        [Theory]
        [InlineData("/precompute", "/precompute:false", false)]
        [InlineData("/precompute:true", "/precompute:false", false)]
        [InlineData("/precompute:false", "/precompute", true)]
        [InlineData("/precompute:false", "/precompute:true", true)]
        public void PrecomputeSwitchFromCommandLineWinsOverResponseFile(string responseFileArgument, string commandLineArgument, bool expected)
        {
            CommandLineParser parser = new CommandLineParser();

            CommandLineSwitches switchesFromAutoResponseFile = new CommandLineSwitches();
            parser.GatherCommandLineSwitches([responseFileArgument], switchesFromAutoResponseFile);

            CommandLineSwitches switchesNotFromAutoResponseFile = new CommandLineSwitches();
            parser.GatherCommandLineSwitches([commandLineArgument], switchesNotFromAutoResponseFile);

            CommandLineSwitches combined = MSBuildApp.CombineSwitchesRespectingPriority(
                switchesFromAutoResponseFile,
                switchesNotFromAutoResponseFile,
                string.Empty);

            MSBuildApp.IsPrecomputeEnabled(combined).ShouldBe(expected);
        }

        [Fact]
        public void PrecomputeSwitchRejectsInvalidBooleanValue()
        {
            CommandLineSwitches switches = new CommandLineSwitches();
            CommandLineParser parser = new CommandLineParser();
            parser.GatherCommandLineSwitches(["/precompute:invalid"], switches);

            CommandLineSwitchException exception = Should.Throw<CommandLineSwitchException>(
                () => MSBuildApp.IsPrecomputeEnabled(switches));
            exception.Message.ShouldContain("MSB1074");
        }

#if FEATURE_REPORTFILEACCESSES
        /// <summary>
        /// Regression coverage for https://github.com/dotnet/msbuild/issues/14825.
        /// </summary>
        [Fact]
        public void MultiThreadedAndReportFileAccessesAreRejected()
        {
            CommandLineSwitchException exception = Should.Throw<CommandLineSwitchException>(
                () => MSBuildApp.VerifyBuildModeCompatibility(multiThreaded: true, reportFileAccesses: true));

            exception.Message.ShouldContain("MSB1073");
            exception.Message.ShouldContain("Multi-threaded mode");
            exception.Message.ShouldContain("-reportFileAccesses");
            exception.Message.ShouldContain("MSBUILDFORCEMULTITHREADED");
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void MultiThreadedOrReportFileAccessesRemainValidIndividually(bool multiThreaded, bool reportFileAccesses)
        {
            Should.NotThrow(() => MSBuildApp.VerifyBuildModeCompatibility(multiThreaded, reportFileAccesses));
        }

        [Fact]
        public void MultiThreadedAndReportFileAccessesCommandLineReturnsSwitchError()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);
            string project = testEnvironment.CreateTestProjectWithFiles(
                "project.proj",
                "<Project />").ProjectFile;

            MSBuildApp.Execute([BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project, "-mt", "-reportFileAccesses"])
                .ShouldBe(MSBuildApp.ExitType.SwitchError);
        }

#endif

        [Fact]
        public void MultiThreadedWithNoInProcNodeIsRejected()
        {
            CommandLineSwitchException exception = Should.Throw<CommandLineSwitchException>(
                () => MSBuildApp.VerifyInProcNodeCompatibility(multiThreaded: true, inProcNodeDisabled: true));

            exception.Message.ShouldContain("MSB1087");
            exception.Message.ShouldContain("MSBUILDNOINPROCNODE");
            exception.Message.ShouldContain("-mt:false");
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void MultiThreadedOrNoInProcNodeRemainValidIndividually(bool multiThreaded, bool inProcNodeDisabled)
        {
            Should.NotThrow(() => MSBuildApp.VerifyInProcNodeCompatibility(multiThreaded, inProcNodeDisabled));
        }

        [Fact]
        public void MultiThreadedWithNoInProcNodeCommandLineReturnsSwitchError()
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create(_output);
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDNOINPROCNODE", "1");
            string project = testEnvironment.CreateTestProjectWithFiles(
                "project.proj",
                "<Project />").ProjectFile;

            MSBuildApp.Execute([BuildEnvironmentHelper.Instance.CurrentMSBuildExePath, project, "-mt"])
                .ShouldBe(MSBuildApp.ExitType.SwitchError);
        }

        [Fact]
        public void MSBuildForceMultiThreadedEnvironmentVariableUnsetDoesNotEnableMultiThreadedMode()
        {
            // When the env var is not set and the switch is not passed, IsMultiThreadedEnabled should return false.
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", null);
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineSwitches switches = new CommandLineSwitches();
            MSBuildApp.IsMultiThreadedEnabled(switches).ShouldBeFalse();
        }

        [Fact]
        public void MSBuildForceMultiThreadedEnvironmentVariableNonOneValueDoesNotEnableMultiThreadedMode()
        {
            // The env var is only honored when set to exactly "1", matching other MSBUILDFORCE* flags.
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDFORCEMULTITHREADED", "true");
            testEnvironment.SetEnvironmentVariable("MSBUILDENABLEMULTITHREADED", null);

            CommandLineSwitches switches = new CommandLineSwitches();
            MSBuildApp.IsMultiThreadedEnabled(switches).ShouldBeFalse();
        }

        [Theory]
        // MSBUILDUSESERVER value, -mt build, expected server use, expected reason.
        [InlineData("1", false, true, "EnvVar")]
        [InlineData("1", true, true, "EnvVar")]
        [InlineData("0", true, false, "")]
        [InlineData("0", false, false, "")]
        [InlineData("false", true, false, "")] // any explicit non-"1" value opts out
        [InlineData("true", true, false, "")]
        [InlineData(null, true, true, "ImpliedByMt")]
        [InlineData(null, false, false, "")]
        [InlineData("", true, true, "ImpliedByMt")] // empty is treated as unset
        public void ShouldUseMSBuildServerDecisionTree(string useServerValue, bool isMultiThreaded, bool expectedUseServer, string expectedReason)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDUSESERVER", useServerValue);

            bool useServer = MSBuildApp.ShouldUseMSBuildServer(isMultiThreaded, out string reason);

            useServer.ShouldBe(expectedUseServer);
            reason.ShouldBe(expectedReason);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SdkAutoServerSettingUsesServerAndIsConsumed(bool isMultiThreaded)
        {
            using TestEnvironment testEnvironment = TestEnvironment.Create();
            testEnvironment.SetEnvironmentVariable("MSBUILDUSESERVER", "auto");

            bool sdkRequestsServer = MSBuildApp.ConsumeSdkServerDefault();
            bool useServer = MSBuildApp.ShouldUseMSBuildServer(isMultiThreaded, out string reason, sdkRequestsServer);

            sdkRequestsServer.ShouldBeTrue();
            Environment.GetEnvironmentVariable("MSBUILDUSESERVER").ShouldBeNull();
            useServer.ShouldBeTrue();
            reason.ShouldBe("EnvVar");
        }

        private string CopyMSBuild()
        {
            string dest = null;
            try
            {
                string source = Path.GetDirectoryName(RunnerUtilities.PathToCurrentlyRunningMsBuildExe);
                dest = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

                Directory.CreateDirectory(dest);

                // Copy MSBuild.exe & dependent files (they will not be in the GAC so they must exist next to msbuild.exe)
                var filesToCopy = Directory
                    .EnumerateFiles(source);

                var directoriesToCopy = Directory
                    .EnumerateDirectories(source)
                    .Where(d =>
                    {
                        if (Path.GetFileName(d).Equals("TestTemp", StringComparison.InvariantCultureIgnoreCase))
                        {
                            return false;
                        }
                        return true;
                    });

                foreach (var file in filesToCopy)
                {
                    File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
                }

                foreach (var directory in directoriesToCopy)
                {
                    string dirName = Path.GetFileName(directory);
                    string destSubDir = Path.Combine(dest, dirName);
                    FileUtilities.CopyDirectory(directory, destSubDir);
                }

                return dest;
            }
            catch (Exception)
            {
                RobustDelete(dest);
                throw;
            }
        }

        private string ExecuteMSBuildExeExpectSuccess(string projectContents, IDictionary<string, string> filesToCreate = null, IDictionary<string, string> envsToCreate = null, params string[] arguments)
        {
            (bool result, string output) = ExecuteMSBuildExe(projectContents, filesToCreate, envsToCreate, arguments);

            result.ShouldBeTrue(output);

            return output;
        }

        private string ExecuteMSBuildExeExpectFailure(string projectContents, IDictionary<string, string> filesToCreate = null, IDictionary<string, string> envsToCreate = null, params string[] arguments)
        {
            (bool result, string output) = ExecuteMSBuildExe(projectContents, filesToCreate, envsToCreate, arguments);

            result.ShouldBeFalse(output);

            return output;
        }

        private (bool result, string output) ExecuteMSBuildExe(string projectContents, IDictionary<string, string> filesToCreate = null, IDictionary<string, string> envsToCreate = null, params string[] arguments)
        {
            TransientTestProjectWithFiles testProject = _env.CreateTestProjectWithFiles(projectContents, Array.Empty<string>());

            if (filesToCreate != null)
            {
                foreach (var item in filesToCreate)
                {
                    File.WriteAllText(Path.Combine(testProject.TestRoot, item.Key), item.Value);
                }
            }

            if (envsToCreate != null)
            {
                foreach (var env in envsToCreate)
                {
                    _env.SetEnvironmentVariable(env.Key, env.Value);
                }
            }

            string output = RunnerUtilities.ExecMSBuild($"\"{testProject.ProjectFile}\" {string.Join(" ", arguments)}", out var success, _output);

            return (success, output);
        }

        private (string projectFilePath, string tempLoggerProjDir) CopyTestAssetsToTestEnv(TransientTestFolder tempDir, string projectContent, string folderName)
        {
            var testAssetsPath = Path.Combine(TestAssetsRootPath, folderName);
            var loggerProjDir = Path.Combine(testAssetsPath, "LoggerProject");

            var projectFile = tempDir.CreateFile("loggerproject.proj", projectContent);

            var tempLoggerProjDir = Path.Combine(tempDir.Path, "LoggerProject");
            Directory.CreateDirectory(tempLoggerProjDir);

            foreach (var file in Directory.GetFiles(loggerProjDir, "*.*", SearchOption.AllDirectories))
            {
                var relativePath = file.Substring(loggerProjDir.Length + 1);
                var destPath = Path.Combine(tempLoggerProjDir, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                File.Copy(file, destPath, true);
            }
            return (projectFile.Path, tempLoggerProjDir);
        }

        public void Dispose()
        {
            _env.Dispose();
        }
    }
}
