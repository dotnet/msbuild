// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests;

public class MSBuildTaskHostTests(ITestOutputHelper testOutput) : IDisposable
{
    private static string AssemblyLocation
        => field ??= Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory);

    private static string TestAssetsRootPath
        => field ??= Path.Combine(AssemblyLocation, "TestAssets");

    private readonly TestEnvironment _environment = TestEnvironment.Create(testOutput);

    public void Dispose()
        => _environment.Dispose();

    [ActiveIssue("https://github.com/dotnet/msbuild/issues/13933", TestPlatforms.Windows)]
    [WindowsNet35OnlyFact]
    public void CompileNet35WinFormsApp()
    {
        TransientTestFolder testFolder = _environment.CreateFolder(createFolder: true);

        CopyFilesRecursively(Path.Combine(TestAssetsRootPath, "Net35WinFormsApp"), testFolder.Path);
        string projectFilePath = Path.Combine(testFolder.Path, "TestNet35WinForms.csproj");

        _ = RunnerUtilities.ExecBootstrapedMSBuild($"{projectFilePath}", out bool success, outputHelper: testOutput);
        success.ShouldBeTrue();
    }

    /// <summary>
    ///  Verifies that the CLR2 task host can load its localized resources. The task asks the build engine to build
    ///  a project, which the task host refuses by logging MSB5022 from its satellite assembly for the UI culture
    ///  that MSBuild passes to it.
    /// </summary>
    [WindowsNet35OnlyFact]
    public void BuildEngineCallbackErrorIsLocalized()
    {
        TransientTestFolder testFolder = _environment.CreateFolder(createFolder: true);

        CopyFilesRecursively(Path.Combine(TestAssetsRootPath, "Net35BuildEngineCallbackTask"), testFolder.Path);
        string projectFilePath = Path.Combine(testFolder.Path, "RunBuildEngineCallbackTask.proj");

        _environment.SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "de");

        string output = RunnerUtilities.ExecBootstrapedMSBuild($"\"{projectFilePath}\"", out bool success, outputHelper: testOutput);

        success.ShouldBeFalse(customMessage: output);

        // Only the ASCII prefix of the German message is checked, so the assertion doesn't depend on console encoding.
        output.ShouldContain("MSB5022: Der MSBuild-Aufgabenhost", customMessage: output);
    }

    private static void CopyFilesRecursively(string sourcePath, string targetPath)
    {
        // First Create all directories
        foreach (string dirPath in Directory.GetDirectories(sourcePath, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dirPath.Replace(sourcePath, targetPath));
        }

        // Then copy all the files & Replaces any files with the same name
        foreach (string newPath in Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories))
        {
            File.Copy(newPath, newPath.Replace(sourcePath, targetPath), overwrite: true);
        }
    }
}
