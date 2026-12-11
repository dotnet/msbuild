// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Microsoft.Build.TaskAuthoring.Analyzer.Tests;

public class ToolTaskArgumentListAnalyzerTests
{
    private const string UtilitiesStubs = """
        namespace Microsoft.Build.Utilities
        {
            public abstract class ToolTask
            {
                protected virtual string GenerateCommandLineCommands() => "";
                protected virtual string GenerateResponseFileCommands() => "";
                protected virtual System.Collections.Generic.IEnumerable<string>? GenerateCommandLineArguments() => null;
                protected virtual System.Collections.Generic.IEnumerable<string>? GenerateResponseFileArguments() => null;
            }

            public class CommandLineBuilder
            {
                public void AppendTextUnquoted(string? text) { }
                public void AppendSwitchUnquotedIfNotNull(string switchName, string? parameter) { }
                public void AppendSwitchUnquotedIfNotNull(string switchName, string[]? parameters, string delimiter) { }
                public void AppendSwitchIfNotNull(string switchName, string? parameter) { }
                public void AppendSwitch(string switchName) { }
            }
        }
        """;

    private const string LegacyUtilitiesStubs = """
        namespace Microsoft.Build.Utilities
        {
            public abstract class ToolTask
            {
                protected virtual string GenerateCommandLineCommands() => "";
                protected virtual string GenerateResponseFileCommands() => "";
            }
        }
        """;

    [Fact]
    public async Task StringCommandLineOverride_ProducesWarning()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public class MyTool : Microsoft.Build.Utilities.ToolTask
            {
                protected override string GenerateCommandLineCommands() => "--link-attributes a b";
            }
            """);

        Diagnostic diagnostic = diagnostics.Single();
        diagnostic.Id.ShouldBe(DiagnosticIds.PreferToolTaskArgumentList);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().ShouldContain("GenerateCommandLineArguments");
    }

    [Fact]
    public async Task StringResponseFileOverride_ProducesWarning()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public class MyTool : Microsoft.Build.Utilities.ToolTask
            {
                protected override string GenerateResponseFileCommands() => "";
                protected override System.Collections.Generic.IEnumerable<string>? GenerateCommandLineArguments() => null;
            }
            """);

        diagnostics.Single().GetMessage().ShouldContain("GenerateResponseFileArguments");
    }

    [Fact]
    public async Task StringOverrideWithArgumentOverride_DoesNotProduceDiagnostic()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public class MyTool : Microsoft.Build.Utilities.ToolTask
            {
                protected override string GenerateCommandLineCommands() => "";
                protected override System.Collections.Generic.IEnumerable<string>? GenerateCommandLineArguments() => ["a b"];
            }
            """);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task ArgumentOverrideInBaseClass_DoesNotProduceDiagnostic()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public abstract class MyToolBase : Microsoft.Build.Utilities.ToolTask
            {
                protected override System.Collections.Generic.IEnumerable<string>? GenerateCommandLineArguments() => null;
            }

            public class MyTool : MyToolBase
            {
                protected override string GenerateCommandLineCommands() => "";
            }
            """);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task ToolTaskWithoutArgumentLists_DoesNotProduceDiagnostic()
    {
        var diagnostics = await GetDiagnosticsAsync(
            """
            public class MyTool : Microsoft.Build.Utilities.ToolTask
            {
                protected override string GenerateCommandLineCommands() => "";
            }
            """,
            LegacyUtilitiesStubs);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task MethodWithSameNameOutsideToolTask_DoesNotProduceDiagnostic()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public class Base
            {
                protected virtual string GenerateCommandLineCommands() => "";
            }

            public class Derived : Base
            {
                protected override string GenerateCommandLineCommands() => "";
            }
            """);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task RawTextFromVariable_ProducesInfo()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public static class Builder
            {
                public static void Add(Microsoft.Build.Utilities.CommandLineBuilder builder, string path, string[] values)
                {
                    builder.AppendTextUnquoted(path);
                    builder.AppendSwitchUnquotedIfNotNull("/out:", path);
                    builder.AppendSwitchUnquotedIfNotNull("/r:", values, ",");
                    builder.AppendTextUnquoted("a b");
                    builder.AppendTextUnquoted("\"");
                }
            }
            """);

        diagnostics.Length.ShouldBe(5);
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == DiagnosticIds.RawCommandLineText && diagnostic.Severity == DiagnosticSeverity.Info);
    }

    [Fact]
    public async Task SafeRawText_DoesNotProduceDiagnostic()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public static class Builder
            {
                public static void Add(Microsoft.Build.Utilities.CommandLineBuilder builder, bool value, string path)
                {
                    builder.AppendTextUnquoted(",");
                    builder.AppendTextUnquoted(" ");
                    builder.AppendSwitchUnquotedIfNotNull("/debug", value ? "+" : "-");
                    builder.AppendSwitchUnquotedIfNotNull("/target:" + "library", null);
                    builder.AppendSwitchIfNotNull("/out:", path);
                }
            }
            """);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task SwitchNameBuiltFromValue_ProducesInfo()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public static class Builder
            {
                public static void Add(Microsoft.Build.Utilities.CommandLineBuilder builder, string name, string value)
                {
                    builder.AppendSwitch("/D" + value);
                    builder.AppendSwitch($"/D{value}");
                    builder.AppendSwitchIfNotNull("/r:" + name + "=", value);
                }
            }
            """);

        diagnostics.Length.ShouldBe(3);
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == DiagnosticIds.RawCommandLineText);
    }

    [Fact]
    public async Task SwitchNameFromConstantsOrParameter_DoesNotProduceDiagnostic()
    {
        var diagnostics = await GetDiagnosticsAsync("""
            public static class Builder
            {
                private const string Prefix = "/";

                public static void Add(Microsoft.Build.Utilities.CommandLineBuilder builder, string switchName, bool newLine, string value)
                {
                    builder.AppendSwitch(switchName);
                    builder.AppendSwitch("/compile" + (newLine ? "\n" : string.Empty));
                    builder.AppendSwitchIfNotNull(Prefix + "out:", value);
                }
            }
            """);

        diagnostics.ShouldBeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(string source, string stubs = UtilitiesStubs)
    {
        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            [CSharpSyntaxTree.ParseText(source, path: "Test.cs"), CSharpSyntaxTree.ParseText(stubs, path: "Stubs.cs")],
            TestHelpers.GetCoreReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithNullableContextOptions(NullableContextOptions.Enable));

        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new ToolTaskArgumentListAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();

        return diagnostics.Where(d => d.Location.SourceTree?.FilePath == "Test.cs").ToImmutableArray();
    }
}
