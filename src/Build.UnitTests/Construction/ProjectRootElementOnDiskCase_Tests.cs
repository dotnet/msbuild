// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.Construction;

/// <summary>
/// A project file reached through a path whose case differs from the file on disk is evaluated under its on-disk spelling (Windows only).
/// </summary>
public class ProjectRootElementOnDiskCase_Tests
{
    private const string DirectoryName = "OnDiskCaseDir";
    private const string ProjectName = "OnDiskCaseProject";

    private readonly ITestOutputHelper _output;

    public ProjectRootElementOnDiskCase_Tests(ITestOutputHelper output)
    {
        _output = output;
    }

    [WindowsOnlyFact]
    public void WrongCasePath_ReservedPropertiesUseOnDiskCase()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        ChangeWaves.ResetStateForTests();
        (string onDiskPath, string wrongCasePath) = CreateProject(env);

        using ProjectCollection collection = new();
        ProjectInstance instance = ProjectInstance.FromFile(wrongCasePath, new ProjectOptions { ProjectCollection = collection });

        AssertOnDiskCase(instance, onDiskPath);
    }

    /// <summary>
    /// A reused node keeps loaded project files in its <see cref="ProjectCollection"/>'s cache, which matches paths case-insensitively, so whichever spelling loads a file first must not decide what later loads see.
    /// </summary>
    [WindowsOnlyTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoSpellingsInOneCollection_BothUseOnDiskCase(bool wrongCaseFirst)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        ChangeWaves.ResetStateForTests();
        (string onDiskPath, string wrongCasePath) = CreateProject(env);

        using ProjectCollection collection = new();
        ProjectOptions options = new() { ProjectCollection = collection };
        ProjectInstance first = ProjectInstance.FromFile(wrongCaseFirst ? wrongCasePath : onDiskPath, options);
        ProjectInstance second = ProjectInstance.FromFile(wrongCaseFirst ? onDiskPath : wrongCasePath, options);

        AssertOnDiskCase(first, onDiskPath);
        AssertOnDiskCase(second, onDiskPath);
    }

    [WindowsOnlyFact]
    public void WrongCasePath_ChangeWaveDisabled_KeepsGivenSpelling()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_15.ToString());
        ChangeWaves.ResetStateForTests();
        (_, string wrongCasePath) = CreateProject(env);

        using ProjectCollection collection = new();
        ProjectInstance instance = ProjectInstance.FromFile(wrongCasePath, new ProjectOptions { ProjectCollection = collection });

        instance.FullPath.ShouldBe(wrongCasePath);
        instance.GetPropertyValue("MSBuildProjectName").ShouldBe(ProjectName.ToUpperInvariant());
        instance.GetPropertyValue("MSBuildProjectFullPath").ShouldBe(wrongCasePath);
    }

    [WindowsOnlyFact]
    public void WrongCaseImport_ThisFilePropertiesUseOnDiskCase()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        ChangeWaves.ResetStateForTests();
        (string onDiskPath, _) = CreateProject(env);
        string directory = Path.GetDirectoryName(onDiskPath)!;
        File.WriteAllText(Path.Combine(directory, "Imported.Props"), "<Project><PropertyGroup><ImportedFile>$(MSBuildThisFile)</ImportedFile><ImportedName>$(MSBuildThisFileName)</ImportedName></PropertyGroup></Project>");
        File.WriteAllText(onDiskPath, "<Project><Import Project=\"$(MSBuildThisFileDirectory)IMPORTED.PROPS\" /></Project>");

        using ProjectCollection collection = new();
        ProjectInstance instance = ProjectInstance.FromFile(onDiskPath, new ProjectOptions { ProjectCollection = collection });

        instance.GetPropertyValue("ImportedFile").ShouldBe("Imported.Props");
        instance.GetPropertyValue("ImportedName").ShouldBe("Imported");
    }

    /// <summary>
    /// Creates <c>OnDiskCaseDir\OnDiskCaseProject.proj</c> and returns its path as created and with the directory, file name and extension upper-cased.
    /// </summary>
    /// <remarks>
    /// The root is expanded to long names first, since a path through an 8.3 short name is deliberately left alone (a temp directory under a long user name often has one).
    /// </remarks>
    private static (string OnDiskPath, string WrongCasePath) CreateProject(TestEnvironment env)
    {
        string root = env.CreateFolder(createFolder: true).Path;
        if (NativeMethodsShared.IsWindows)
        {
            root = NativeMethodsShared.GetLongFilePath(root);
        }
        string directory = Path.Combine(root, DirectoryName);
        Directory.CreateDirectory(directory);
        string onDiskPath = Path.Combine(directory, ProjectName + ".proj");
        File.WriteAllText(onDiskPath, "<Project />");

        string wrongCasePath = Path.Combine(root, DirectoryName.ToUpperInvariant(), (ProjectName + ".proj").ToUpperInvariant());
        return (onDiskPath, wrongCasePath);
    }

    /// <remarks>
    /// The temporary root is compared case-insensitively, since its spelling on disk is outside the test's control.
    /// </remarks>
    private static void AssertOnDiskCase(ProjectInstance instance, string onDiskPath)
    {
        string fullPath = instance.GetPropertyValue("MSBuildProjectFullPath");
        fullPath.ShouldBe(onDiskPath, StringCompareShould.IgnoreCase);
        fullPath.ShouldEndWith(Path.Combine(DirectoryName, ProjectName + ".proj"), Case.Sensitive);
        instance.FullPath.ShouldBe(fullPath);
        instance.GetPropertyValue("MSBuildProjectName").ShouldBe(ProjectName);
        instance.GetPropertyValue("MSBuildProjectFile").ShouldBe(ProjectName + ".proj");
        instance.GetPropertyValue("MSBuildProjectExtension").ShouldBe(".proj");
        instance.GetPropertyValue("MSBuildProjectDirectory").ShouldEndWith(DirectoryName, Case.Sensitive);
    }
}
