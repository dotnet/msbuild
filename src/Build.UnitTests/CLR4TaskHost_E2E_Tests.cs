// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET
using System;
using System.IO;
using System.Security;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests;

public class CLR4TaskHost_E2E_Tests(ITestOutputHelper output)
{
    public static bool DesktopBootstrapAvailable =>
        OperatingSystem.IsWindows()
        && File.Exists(Path.Combine(DesktopBin, "amd64", "MSBuild.exe"))
        && File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe"));

    private static string DesktopBin => Path.Combine(RunnerUtilities.BootstrapRootPath, "net472", "MSBuild", "Current", "Bin");

    [Theory(Skip = "Requires the desktop bootstrap and .NET Framework compiler.", SkipUnless = nameof(DesktopBootstrapAvailable))]
    [InlineData(true, "", false)]
    [InlineData(false, "", false)]
    [InlineData(true, "change", false)]
    [InlineData(true, "case", false)]
    [InlineData(true, "remove", false)]
    [InlineData(true, "remove-parent", false)]
    [InlineData(true, "", true)]
    public void FrameworkHostUsesItsOwnExecutableWithoutLeakingIt(bool defaultFirst, string action, bool disableChangeWave)
    {
        using TestEnvironment env = TestEnvironment.Create(output);
        string assembly = CreateTaskAssembly(env);
        ConfigureDesktopHost(env, disableChangeWave);
        string hostPath = Path.Combine(DesktopBin, "amd64", "MSBuild.exe");
        string first = defaultFirst
            ? $"""<ReportHost Action="{(action == "remove-parent" ? "remove" : string.Empty)}"><Output TaskParameter="ExePath" PropertyName="Before" /></ReportHost>"""
            : "<PropertyGroup><Before>$([System.Environment]::GetEnvironmentVariable('MSBUILD_EXE_PATH'))</Before></PropertyGroup>";
        string expected = action switch
        {
            "change" => "task-changed-path",
            "case" => SecurityElement.Escape(hostPath.ToLowerInvariant()),
            "remove" or "remove-parent" => string.Empty,
            _ => "$(Before)",
        };
        string projectPath = env.CreateFile("FrameworkHost.proj", $"""
            <Project>
              <UsingTask TaskName="ReportHost" AssemblyFile="{SecurityElement.Escape(assembly)}" />
              <Target Name="Build">
                {first}
                <ReportHost MSBuildRuntime="CLR4" MSBuildArchitecture="x64" Action="{action}">
                  <Output TaskParameter="ExePath" PropertyName="HostPath" />
                  <Output TaskParameter="ProcessId" PropertyName="HostPid" />
                </ReportHost>
                <ReportHost MSBuildRuntime="CLR4" MSBuildArchitecture="x64">
                  <Output TaskParameter="ExePath" PropertyName="SecondHostPath" />
                  <Output TaskParameter="ProcessId" PropertyName="SecondHostPid" />
                </ReportHost>
                <ReportHost><Output TaskParameter="ExePath" PropertyName="After" /></ReportHost>
                <Error Condition="'$(HostPath)' != '{SecurityElement.Escape(hostPath)}'" Text="Wrong host executable: $(HostPath)" />
                <Error Condition="'$(SecondHostPath)' != '$(HostPath)' or '$(SecondHostPid)' != '$(HostPid)'" Text="Host was not reused with its own executable path." />
                <Error Condition="$([System.String]::Equals('$(After)', '{expected}')) != 'True'" Text="Wrong parent executable: $(After), before $(Before)" />
              </Target>
            </Project>
            """).Path;

        string result = RunnerUtilities.ExecBootstrapedMSBuild($"\"{projectPath}\" -nr:false -v:n -bl:\"{Path.ChangeExtension(projectPath, ".binlog")}\"", out bool success, outputHelper: output);
        success.ShouldBeTrue(result);
    }

    [Theory(Skip = "Requires the desktop bootstrap.", SkipUnless = nameof(DesktopBootstrapAvailable))]
    [InlineData(false)]
    [InlineData(true)]
    public void FrameworkTaskCanLoadByGacAssemblyName(bool runtimeOnTask)
    {
        using TestEnvironment env = TestEnvironment.Create(output);
        ConfigureDesktopHost(env, false);
        string registration = runtimeOnTask ? string.Empty : """Runtime="CLR4" Architecture="x64" """;
        string invocation = runtimeOnTask ? """MSBuildRuntime="CLR4" MSBuildArchitecture="x64" """ : string.Empty;
        string projectPath = env.CreateFile("FrameworkGac.proj", $"""
            <Project>
              <UsingTask TaskName="Microsoft.Build.Tasks.Exec"
                         AssemblyName="Microsoft.Build.Tasks.v4.0, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"
                         {registration} />
              <Target Name="Build">
                <Exec Command="echo CLR4_GAC_SUCCESS" {invocation} />
              </Target>
            </Project>
            """).Path;
        string result = RunnerUtilities.ExecBootstrapedMSBuild($"\"{projectPath}\" -nr:false -v:n -bl:\"{Path.ChangeExtension(projectPath, ".binlog")}\"", out bool success, outputHelper: output);
        success.ShouldBeTrue(result);
        result.ShouldContain("CLR4_GAC_SUCCESS");
    }

    [Theory(Skip = "Requires the desktop bootstrap and .NET Framework compiler.", SkipUnless = nameof(DesktopBootstrapAvailable))]
    [InlineData("PathInput")]
    [InlineData("EnumInput")]
    public void FrameworkHostRejectsParametersThatRequireHostConversion(string parameter)
    {
        using TestEnvironment env = TestEnvironment.Create(output);
        string assembly = CreateTaskAssembly(env);
        ConfigureDesktopHost(env, false);
        string projectPath = env.CreateFile("UnsupportedParameter.proj", $"""
            <Project>
              <UsingTask TaskName="ReportHost" AssemblyFile="{SecurityElement.Escape(assembly)}" Runtime="CLR4" Architecture="x64" />
              <Target Name="Build"><ReportHost {parameter}="value" /></Target>
            </Project>
            """).Path;
        string result = RunnerUtilities.ExecBootstrapedMSBuild($"\"{projectPath}\" -nr:false -v:n -bl:\"{Path.ChangeExtension(projectPath, ".binlog")}\"", out bool success, outputHelper: output);
        success.ShouldBeFalse(result);
        result.ShouldContain(parameter);
        result.ShouldNotContain("TASK_EXECUTED");
    }

    [Theory(Skip = "Requires the desktop bootstrap.", SkipUnless = nameof(DesktopBootstrapAvailable))]
    [InlineData("Microsoft.Build.Tasks.Core")]
    [InlineData("Microsoft.Build.Tasks.v4.0, Version=4.0.0.1, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
    public void FrameworkTaskDoesNotLoadAnUnresolvedAssemblyFromTheSdk(string assemblyName)
    {
        using TestEnvironment env = TestEnvironment.Create(output);
        ConfigureDesktopHost(env, false);
        string projectPath = env.CreateFile("UnresolvedAssembly.proj", $"""
            <Project>
              <UsingTask TaskName="Microsoft.Build.Tasks.Exec" AssemblyName="{assemblyName}" Runtime="CLR4" Architecture="x64" />
              <Target Name="Build"><Exec Command="echo WRONG_ASSEMBLY_EXECUTED" /></Target>
            </Project>
            """).Path;
        string result = RunnerUtilities.ExecBootstrapedMSBuild($"\"{projectPath}\" -nr:false -v:n -bl:\"{Path.ChangeExtension(projectPath, ".binlog")}\"", out bool success, outputHelper: output);
        success.ShouldBeFalse(result);
        result.ShouldContain(assemblyName);
        result.ShouldNotContain("WRONG_ASSEMBLY_EXECUTED");
    }

    private void ConfigureDesktopHost(TestEnvironment env, bool disableChangeWave)
    {
        env.SetEnvironmentVariable("VSINSTALLDIR", Path.Combine(RunnerUtilities.BootstrapRootPath, "net472"));
        env.SetEnvironmentVariable("VisualStudioVersion", MSBuildConstants.CurrentVisualStudioVersion);
        env.SetEnvironmentVariable("MSBUILDTASKHOST_EXE_NAME", null);
        env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disableChangeWave ? "18.13" : null);
    }

    private string CreateTaskAssembly(TestEnvironment env)
    {
        string folder = env.CreateFolder().Path;
        string source = Path.Combine(folder, "ReportHost.cs");
        string assembly = Path.Combine(folder, "ReportHost.dll");
        File.WriteAllText(source, """
            using System;
            using System.Diagnostics;
            using System.IO;
            using Microsoft.Build.Framework;
            public enum ExampleEnum { Value }
            public class ReportHost : ITask
            {
                public IBuildEngine BuildEngine { get; set; }
                public ITaskHost HostObject { get; set; }
                public string Action { get; set; }
                public FileInfo PathInput { get; set; }
                public ExampleEnum EnumInput { get; set; }
                [Output] public string ExePath { get; set; }
                [Output] public int ProcessId { get; set; }
                public bool Execute()
                {
                    ExePath = Environment.GetEnvironmentVariable("MSBUILD_EXE_PATH") ?? "";
                    ProcessId = Process.GetCurrentProcess().Id;
                    Environment.SetEnvironmentVariable("CLR4_TEST_CHANGED", "yes");
                    if (Action == "change") Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", "task-changed-path");
                    if (Action == "case") Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", ExePath.ToLowerInvariant());
                    if (Action == "remove") Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", null);
                    Console.WriteLine("TASK_EXECUTED");
                    return true;
                }
            }
            """);
        string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe");
        string framework = Path.Combine(DesktopBin, "Microsoft.Build.Framework.dll");
        string result = RunnerUtilities.ExecMSBuild(compiler, $"/nologo /target:library /out:\"{assembly}\" /reference:\"{framework}\" \"{source}\"", out bool success, outputHelper: output);
        success.ShouldBeTrue(result);
        return assembly;
    }
}
#endif
