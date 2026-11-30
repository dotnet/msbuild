// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests
{
    public class TaskEnvironment_Tests
    {
        private readonly ITestOutputHelper _output;

        public TaskEnvironment_Tests(ITestOutputHelper output) => _output = output;

        private const string StubEnvironmentName = "Stub";
        private const string MultithreadedEnvironmentName = "Multithreaded";

        public static TheoryData<string> EnvironmentTypes =>
            new TheoryData<string>
            {
                StubEnvironmentName,
                MultithreadedEnvironmentName
            };

        // CA2000 is suppressed because the caller is responsible for disposal via DisposeTaskEnvironment
#pragma warning disable CA2000
        private static TaskEnvironment CreateTaskEnvironment(string environmentType)
        {
            return environmentType switch
            {
                StubEnvironmentName => TaskEnvironment.Fallback,
                MultithreadedEnvironmentName => TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(GetResolvedTempPath()),
                _ => throw new ArgumentException($"Unknown environment type: {environmentType}")
            };
        }
#pragma warning restore CA2000

        private static void DisposeTaskEnvironment(TaskEnvironment taskEnvironment)
        {
            taskEnvironment?.Dispose();
        }

        private static void AssertTempPathAndDispose(TaskEnvironment taskEnvironment, string expected)
        {
            try
            {
                taskEnvironment.GetTempPath().Value.ShouldBe(expected);
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
            }
        }

        /// <summary>
        /// Gets the fully resolved temp directory path. On macOS, Path.GetTempPath() returns paths starting with "/var/..."
        /// which is a symbolic link that resolves to "/private/var/...".
        /// The StubTaskEnvironmentDriver uses Directory.SetCurrentDirectory which resolves symlinks, while
        /// MultiThreadedTaskEnvironmentDriver stores the path as-is.
        /// This method ensures we get the canonical path to avoid test failures when comparing paths between the two drivers.
        /// </summary>
        /// <returns>The fully resolved temp directory path</returns>
        private static string GetResolvedTempPath()
        {
            string tempPath = Path.GetFullPath(Path.GetTempPath());

            // On macOS, /tmp is typically a symbolic link to /private/tmp
            // And /var is typically a symbolic link to /private/var
            // We need to manually resolve this because StubTaskEnvironmentDriver (via Directory.SetCurrentDirectory)
            // will resolve the symlink, but MultiThreadedTaskEnvironmentDriver will not.
            // By resolving it here, we ensure both drivers operate on the same canonical path string.
#if NET5_0_OR_GREATER
            bool IsMacOS = OperatingSystem.IsMacOS();
#else
            bool IsMacOS = Microsoft.Build.Framework.OperatingSystem.IsMacOS();
#endif
            if (IsMacOS)
            {
                // On macOS, /tmp -> /private/tmp and /var -> /private/var
                if (tempPath.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase) || string.Equals(tempPath, "/tmp", StringComparison.OrdinalIgnoreCase))
                {
                    tempPath = "/private" + tempPath;
                }
                else if (tempPath.StartsWith("/var/", StringComparison.OrdinalIgnoreCase) || string.Equals(tempPath, "/var", StringComparison.OrdinalIgnoreCase))
                {
                    tempPath = "/private" + tempPath;
                }
            }
            
            return tempPath;
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_SetAndGetEnvironmentVariable_ShouldWork(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string testVarName = $"MSBUILD_TEST_VAR_{environmentType}_{Guid.NewGuid():N}";
            string testVarValue = $"test_value_{environmentType}";

            try
            {
                taskEnvironment.SetEnvironmentVariable(testVarName, testVarValue);
                var retrievedValue = taskEnvironment.GetEnvironmentVariable(testVarName);

                retrievedValue.ShouldBe(testVarValue);

                var allVariables = taskEnvironment.GetEnvironmentVariables();
                allVariables.TryGetValue(testVarName, out string? actualValue).ShouldBeTrue();
                actualValue.ShouldBe(testVarValue);
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_SetEnvironmentVariableToNull_ShouldRemoveVariable(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string testVarName = $"MSBUILD_REMOVE_TEST_{environmentType}_{Guid.NewGuid():N}";
            string testVarValue = "value_to_remove";

            try
            {
                taskEnvironment.SetEnvironmentVariable(testVarName, testVarValue);
                taskEnvironment.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);

                taskEnvironment.SetEnvironmentVariable(testVarName, null);
                taskEnvironment.GetEnvironmentVariable(testVarName).ShouldBeNull();

                var allVariables = taskEnvironment.GetEnvironmentVariables();
                allVariables.TryGetValue(testVarName, out string? actualValue).ShouldBeFalse();
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        /// <summary>
        /// Regression test for the task-host environment-delta self-clear bug. In multithreaded mode
        /// <see cref="TaskEnvironment.GetEnvironmentVariables"/> returns the driver's backing dictionary by
        /// reference, so the "environment unchanged" task-host completion path can pass that very dictionary
        /// back to SetEnvironment. A naive Clear()-then-copy implementation would self-empty the environment
        /// because the source and destination are the same object; this verifies the environment is preserved.
        /// </summary>
        [Fact]
        public void TaskEnvironment_SetEnvironment_WithAliasedDictionary_PreservesEnvironment()
        {
            var taskEnvironment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(GetResolvedTempPath());
            try
            {
                string testVarName = $"MSBUILD_ALIAS_TEST_{Guid.NewGuid():N}";
                taskEnvironment.SetEnvironmentVariable(testVarName, "alias_value");

                int countBefore = taskEnvironment.GetEnvironmentVariables().Count;
                countBefore.ShouldBeGreaterThan(1);

                // Pass the driver's own (aliased) dictionary back to SetEnvironment, exactly as the
                // task-host "environment unchanged" path does for the multithreaded driver.
                var aliased = (IDictionary<string, string>)taskEnvironment.GetEnvironmentVariables();
                taskEnvironment.SetEnvironment(aliased);

                var after = taskEnvironment.GetEnvironmentVariables();
                after.Count.ShouldBe(countBefore);
                after.TryGetValue(testVarName, out string? value).ShouldBeTrue();
                value.ShouldBe("alias_value");
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
            }
        }

        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14626", TestPlatforms.Linux)]
        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_SetEnvironment_ShouldReplaceAllVariables(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string prefix = $"MSBUILD_SET_ENV_TEST_{environmentType}_{Guid.NewGuid():N}";
            string var1Name = $"{prefix}_VAR1";
            string var2Name = $"{prefix}_VAR2";
            string var3Name = $"{prefix}_VAR3";

            var originalEnvironment = taskEnvironment.GetEnvironmentVariables().ToDictionary(k => k.Key, v => v.Value);

            try
            {
                taskEnvironment.SetEnvironmentVariable(var1Name, "initial_value1");
                taskEnvironment.SetEnvironmentVariable(var2Name, "initial_value2");

                var newEnvironment = new Dictionary<string, string>
                {
                    [var2Name] = "updated_value2", // Update existing
                    [var3Name] = "new_value3"      // Add new
                    // var1Name is intentionally omitted to test removal
                };

                taskEnvironment.SetEnvironment(newEnvironment);

                taskEnvironment.GetEnvironmentVariable(var1Name).ShouldBeNull(); // Should be removed
                taskEnvironment.GetEnvironmentVariable(var2Name).ShouldBe("updated_value2"); // Should be updated
                taskEnvironment.GetEnvironmentVariable(var3Name).ShouldBe("new_value3"); // Should be added
            }
            finally
            {
                taskEnvironment.SetEnvironment(originalEnvironment);
                DisposeTaskEnvironment(taskEnvironment);
                Environment.SetEnvironmentVariable(var1Name, null);
                Environment.SetEnvironmentVariable(var2Name, null);
                Environment.SetEnvironmentVariable(var3Name, null);
            }
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_SetAndGetProjectDirectory_ShouldWork(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string originalDirectory = Directory.GetCurrentDirectory();
            string testDirectory = GetResolvedTempPath().TrimEnd(Path.DirectorySeparatorChar);
            string alternateDirectory = Path.GetDirectoryName(testDirectory)!;

            try
            {
                // Set project directory
                taskEnvironment.ProjectDirectory = new AbsolutePath(testDirectory, ignoreRootedCheck: true);
                var retrievedDirectory = taskEnvironment.ProjectDirectory;

                retrievedDirectory.Value.ShouldBe(testDirectory);

                // Change to alternate directory
                taskEnvironment.ProjectDirectory = new AbsolutePath(alternateDirectory, ignoreRootedCheck: true);
                var newRetrievedDirectory = taskEnvironment.ProjectDirectory;

                newRetrievedDirectory.Value.ShouldBe(alternateDirectory);

                // Verify behavior differs based on environment type
                if (environmentType == StubEnvironmentName)
                {
                    // Stub should change system current directory
                    Directory.GetCurrentDirectory().ShouldBe(alternateDirectory);
                }
                else
                {
                    // Multithreaded should not change system current directory
                    Directory.GetCurrentDirectory().ShouldBe(originalDirectory);
                }
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
                Directory.SetCurrentDirectory(originalDirectory);
            }
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_GetAbsolutePath_ShouldResolveCorrectly(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string baseDirectory = GetResolvedTempPath();
            string relativePath = Path.Combine("subdir", "file.txt");
            string originalDirectory = Directory.GetCurrentDirectory();

            try
            {
                taskEnvironment.ProjectDirectory = new AbsolutePath(baseDirectory, ignoreRootedCheck: true);

                var absolutePath = taskEnvironment.GetAbsolutePath(relativePath);

                Path.IsPathRooted(absolutePath.Value).ShouldBeTrue();
                string expectedPath = Path.Combine(baseDirectory, relativePath);
                absolutePath.Value.ShouldBe(expectedPath);
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
                Directory.SetCurrentDirectory(originalDirectory);
            }
        }

        [WindowsOnlyTheory]
        [InlineData("")]
        [InlineData("app.trustinfo")]
        public void FallbackResolvesOtherDriveRelativePathsUsingProcessState(string relativePath)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();
            char currentDrive = char.ToUpperInvariant(Path.GetPathRoot(Directory.GetCurrentDirectory())![0]);
            string path = (currentDrive == 'C' ? "D:" : "C:") + relativePath;

            AbsolutePath absolutePath = TaskEnvironment.Fallback.GetAbsolutePath(path);

            absolutePath.Value.ShouldBe(Path.GetFullPath(path));
            absolutePath.OriginalValue.ShouldBe(path);
        }

        [WindowsOnlyTheory]
        [InlineData("")]
        [InlineData("app.trustinfo")]
        public void FallbackDriveRelativeResolutionCanBeDisabled(string relativePath)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_11.ToString());
            ChangeWaves.ResetStateForTests();
            char currentDrive = char.ToUpperInvariant(Path.GetPathRoot(Directory.GetCurrentDirectory())![0]);
            string path = (currentDrive == 'C' ? "D:" : "C:") + relativePath;

            AbsolutePath absolutePath = TaskEnvironment.Fallback.GetAbsolutePath(path);

            absolutePath.Value.ShouldBe(Path.Combine(Directory.GetCurrentDirectory(), relativePath));
            absolutePath.OriginalValue.ShouldBe(path);
        }

#if NETFRAMEWORK
        [WindowsOnlyTheory]
        [InlineData(" ")]
        [InlineData("  ")]
        public void FallbackResolvesDriveRelativePathsWithLeadingSpaces(string leadingSpaces)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();
            char currentDrive = char.ToUpperInvariant(Path.GetPathRoot(Directory.GetCurrentDirectory())![0]);
            string path = leadingSpaces + (currentDrive == 'C' ? "D:" : "C:") + "app.trustinfo";

            AbsolutePath absolutePath = TaskEnvironment.Fallback.GetAbsolutePath(path);

            absolutePath.Value.ShouldBe(Path.GetFullPath(path));
            absolutePath.OriginalValue.ShouldBe(path);
        }
#endif

        [WindowsOnlyFact]
        public void FallbackDriveRelativePathsDeferInvalidCharacterValidation()
        {
            AbsolutePath absolutePath = TaskEnvironment.Fallback.GetAbsolutePath("C:invalid|file.txt");

            File.Exists(absolutePath).ShouldBeFalse();
            absolutePath.OriginalValue.ShouldBe("C:invalid|file.txt");
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_GetAbsolutePath_WithAlreadyAbsolutePath_ShouldReturnUnchanged(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string absoluteInputPath = Path.Combine(GetResolvedTempPath(), "already", "absolute", "path.txt");

            try
            {
                var resultPath = taskEnvironment.GetAbsolutePath(absoluteInputPath);
                resultPath.Value.ShouldBe(absoluteInputPath);
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
            }
        }

        [Fact]
        public void TaskEnvironment_Fallback_GetTempPath_MatchesPathGetTempPath()
        {
            TaskEnvironment.Fallback.GetTempPath().Value.ShouldBe(Path.GetTempPath());
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_MultiThreaded_GetTempPath_MatchesPathGetTempPath()
        {
            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(GetResolvedTempPath());

            AssertTempPathAndDispose(taskEnvironment, Path.GetTempPath());
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_PrefersTmpOverTemp()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string tmpDirectory = Path.Combine(GetResolvedTempPath(), "tmp");
            string tempDirectory = Path.Combine(GetResolvedTempPath(), "temp");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TMP"] = tmpDirectory,
                ["TEMP"] = tempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, tmpDirectory + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_UsesTempWhenTmpIsEmpty()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string tempDirectory = Path.Combine(GetResolvedTempPath(), "temp");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TMP"] = string.Empty,
                ["TEMP"] = tempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, tempDirectory + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_ResolvesRelativeTmpAgainstProjectDirectory()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            const string relativeTempDirectory = "relative-temp";
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TMP"] = relativeTempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            string expected =
                Path.GetFullPath(Path.Combine(projectDirectory, relativeTempDirectory)) + Path.DirectorySeparatorChar;
            AssertTempPathAndDispose(taskEnvironment, expected);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_UsesUserProfile()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string userProfile = Path.Combine(GetResolvedTempPath(), "user-profile");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["USERPROFILE"] = userProfile,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, userProfile + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_ResolvesRelativeUserProfileAgainstProjectDirectory()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            const string relativeUserProfile = "user-profile";
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["USERPROFILE"] = relativeUserProfile,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            string expected =
                Path.GetFullPath(Path.Combine(projectDirectory, relativeUserProfile)) + Path.DirectorySeparatorChar;
            AssertTempPathAndDispose(taskEnvironment, expected);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_IgnoresSystemRootAndUsesWindowsDirectory()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SYSTEMROOT"] = Path.Combine(GetResolvedTempPath(), "system-root"),
            };
            TaskEnvironment taskEnvironment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(
                projectDirectory,
                environmentVariables);

            string windowsDirectory = Path.GetDirectoryName(Environment.SystemDirectory)!;
            AssertTempPathAndDispose(taskEnvironment, windowsDirectory + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_WithGetTempPath2UsesSystemTemp()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string systemTempDirectory = Path.Combine(GetResolvedTempPath(), "system-temp");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TMP"] = Path.Combine(GetResolvedTempPath(), "tmp"),
                ["SystemTemp"] = systemTempDirectory,
            };
            using var driver = new MultiThreadedTaskEnvironmentDriver(projectDirectory, environmentVariables);

            driver.GetTempPath(useSystemTemp: true).Value.ShouldBe(
                systemTempDirectory + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_WithGetTempPath2UsesDefaultSystemTemp()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TMP"] = Path.Combine(GetResolvedTempPath(), "tmp"),
            };
            using var driver = new MultiThreadedTaskEnvironmentDriver(projectDirectory, environmentVariables);

            string windowsDirectory = Path.GetDirectoryName(Environment.SystemDirectory)!;
            driver.GetTempPath(useSystemTemp: true).Value.ShouldBe(
                Path.Combine(windowsDirectory, "SystemTemp") + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_WithoutGetTempPath2IgnoresSystemTemp()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string tempDirectory = Path.Combine(GetResolvedTempPath(), "tmp");
            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TMP"] = tempDirectory,
                ["SystemTemp"] = Path.Combine(GetResolvedTempPath(), "system-temp"),
            };
            using var driver = new MultiThreadedTaskEnvironmentDriver(projectDirectory, environmentVariables);

            driver.GetTempPath(useSystemTemp: false).Value.ShouldBe(
                tempDirectory + Path.DirectorySeparatorChar);
        }

        [WindowsOnlyFact]
        public void TaskEnvironment_GetTempPath_OnWindows_IsIsolatedPerTaskEnvironment()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string firstTempDirectory = Path.Combine(GetResolvedTempPath(), "first");
            string secondTempDirectory = Path.Combine(GetResolvedTempPath(), "second");

            TaskEnvironment first = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(
                projectDirectory,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TMP"] = firstTempDirectory });
            TaskEnvironment second = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(
                projectDirectory,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TMP"] = secondTempDirectory });

            try
            {
                first.GetTempPath().Value.ShouldBe(firstTempDirectory + Path.DirectorySeparatorChar);
                second.GetTempPath().Value.ShouldBe(secondTempDirectory + Path.DirectorySeparatorChar);
            }
            finally
            {
                DisposeTaskEnvironment(first);
                DisposeTaskEnvironment(second);
            }
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_UsesTmpDir()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            string tempDirectory = Path.Combine(GetResolvedTempPath(), "task-temp");
            var environmentVariables = new Dictionary<string, string>
            {
                ["TMPDIR"] = tempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, tempDirectory + Path.DirectorySeparatorChar);
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_ResolvesRelativeTmpDirAgainstProjectDirectory()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            const string relativeTempDirectory = "task-temp";
            var environmentVariables = new Dictionary<string, string>
            {
                ["TMPDIR"] = relativeTempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            string expected =
                Path.GetFullPath(Path.Combine(projectDirectory, relativeTempDirectory)) + Path.DirectorySeparatorChar;
            AssertTempPathAndDispose(taskEnvironment, expected);
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_PreservesBackslashInTmpDir()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            const string tempDirectory = "/tmp/task\\temp";
            var environmentVariables = new Dictionary<string, string>
            {
                ["TMPDIR"] = tempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, tempDirectory + Path.DirectorySeparatorChar);
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_PreservesRelativeSegmentsInTmpDir()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            const string tempDirectory = "/tmp/link/../task-temp";
            var environmentVariables = new Dictionary<string, string>
            {
                ["TMPDIR"] = tempDirectory,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, tempDirectory + Path.DirectorySeparatorChar);
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_UsesDefaultWhenTmpDirIsEmpty()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            var environmentVariables = new Dictionary<string, string>
            {
                ["TMPDIR"] = string.Empty,
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, "/tmp/");
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_IgnoresTmpAndTemp()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            var environmentVariables = new Dictionary<string, string>
            {
                ["TMP"] = "/tmp/from-tmp",
                ["TEMP"] = "/tmp/from-temp",
            };

            TaskEnvironment taskEnvironment =
                TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, environmentVariables);

            AssertTempPathAndDispose(taskEnvironment, "/tmp/");
        }

        [UnixOnlyFact]
        public void TaskEnvironment_GetTempPath_OnUnix_UsesDefaultWhenTmpDirIsUnavailable()
        {
            string projectDirectory = Path.Combine(GetResolvedTempPath(), "project");
            TaskEnvironment taskEnvironment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(
                projectDirectory,
                new Dictionary<string, string>());

            AssertTempPathAndDispose(taskEnvironment, "/tmp/");
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_GetProcessStartInfo_ShouldConfigureCorrectly(string environmentType)
        {
            var taskEnvironment = CreateTaskEnvironment(environmentType);
            string testDirectory = GetResolvedTempPath();
            string testVarName = $"MSBUILD_PROCESS_TEST_{environmentType}_{Guid.NewGuid():N}";
            string testVarValue = "process_test_value";
            string originalDirectory = Directory.GetCurrentDirectory();

            try
            {
                taskEnvironment.ProjectDirectory = new AbsolutePath(testDirectory, ignoreRootedCheck: true);
                taskEnvironment.SetEnvironmentVariable(testVarName, testVarValue);

                var processStartInfo = taskEnvironment.GetProcessStartInfo();

                processStartInfo.ShouldNotBeNull();

                if (environmentType == StubEnvironmentName)
                {
                    // Stub should reflect system environment, but working directory should be empty
                    processStartInfo.WorkingDirectory.ShouldBe(string.Empty);
                }
                else
                {
                    // Multithreaded should reflect isolated environment
                    processStartInfo.WorkingDirectory.ShouldBe(testDirectory);
                }

                processStartInfo.Environment.TryGetValue(testVarName, out string? actualValue).ShouldBeTrue();
                actualValue.ShouldBe(testVarValue);
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
                Environment.SetEnvironmentVariable(testVarName, null);
                Directory.SetCurrentDirectory(originalDirectory);
            }
        }

        [Fact]
        public void TaskEnvironment_GetProcessStartInfo_DoesNotRestoreRemovedVariables()
        {
            string testVarName = $"MSBUILD_REMOVED_{Guid.NewGuid():N}";
            Environment.SetEnvironmentVariable(testVarName, "ambient");
            TaskEnvironment taskEnvironment = CreateTaskEnvironment(MultithreadedEnvironmentName);

            try
            {
                taskEnvironment.SetEnvironmentVariable(testVarName, null);

                taskEnvironment.GetProcessStartInfo().Environment.ContainsKey(testVarName).ShouldBeFalse();
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        [Fact]
        public void TaskEnvironment_StubEnvironment_ShouldAffectSystemEnvironment()
        {
            string testVarName = $"MSBUILD_STUB_ISOLATION_TEST_{Guid.NewGuid():N}";
            string testVarValue = "stub_test_value";

            var stubEnvironment = TaskEnvironment.Fallback;

            try
            {
                // Set variable in stub environment
                stubEnvironment.SetEnvironmentVariable(testVarName, testVarValue);

                // Stub should affect system environment
                Environment.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);
                stubEnvironment.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);

                // Remove from stub environment
                stubEnvironment.SetEnvironmentVariable(testVarName, null);

                // System environment should also be affected
                Environment.GetEnvironmentVariable(testVarName).ShouldBeNull();
                stubEnvironment.GetEnvironmentVariable(testVarName).ShouldBeNull();
            }
            finally
            {
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        [Fact]
        public void TaskEnvironment_MultithreadedEnvironment_ShouldBeIsolatedFromSystem()
        {
            string testVarName = $"MSBUILD_MULTITHREADED_ISOLATION_TEST_{Guid.NewGuid():N}";
            string testVarValue = "multithreaded_test_value";

            var multithreadedEnvironment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(
                GetResolvedTempPath(),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

            try
            {
                // Verify system and environement doesn't have the test variable initially
                Environment.GetEnvironmentVariable(testVarName).ShouldBeNull();
                multithreadedEnvironment.GetEnvironmentVariable(testVarName).ShouldBeNull();

                // Set variable in multithreaded environment
                multithreadedEnvironment.SetEnvironmentVariable(testVarName, testVarValue);

                // Multithreaded should have the value but system should not
                multithreadedEnvironment.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);
                Environment.GetEnvironmentVariable(testVarName).ShouldBeNull();
            }
            finally
            {
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        [Fact]
        public void TaskEnvironment_Fallback_ReadsProcessEnvironment()
        {
            string testVarName = $"MSBUILD_DEFAULT_ENV_TEST_{Guid.NewGuid():N}";
            string testVarValue = "default_env_test_value";

            try
            {
                Environment.SetEnvironmentVariable(testVarName, testVarValue);

                TaskEnvironment.Fallback.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);
            }
            finally
            {
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        [Fact]
        public void TaskEnvironment_CreateWithProjectDirectoryAndEnvironment_SnapshotsCurrentEnvironment()
        {
            string testVarName = $"MSBUILD_CREATE_MT_TEST_{Guid.NewGuid():N}";
            string testVarValue = "snapshot_test_value";
            string projectDir = GetResolvedTempPath();

            try
            {
                Environment.SetEnvironmentVariable(testVarName, testVarValue);

                TaskEnvironment env = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDir);

                env.ShouldNotBeNull();
                env.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);
                env.ProjectDirectory.Value.ShouldBe(projectDir);

                // Changing the process env var after snapshot should not affect the isolated environment.
                Environment.SetEnvironmentVariable(testVarName, "changed_after_snapshot");
                env.GetEnvironmentVariable(testVarName).ShouldBe(testVarValue);
            }
            finally
            {
                Environment.SetEnvironmentVariable(testVarName, null);
            }
        }

        [Fact]
        public void TaskEnvironment_CreateWithProjectDirectoryAndEnvironment_WithCustomEnvironment_UsesProvidedDictionary()
        {
            string excludedVarName = $"MSBUILD_EXCLUDED_VAR_{Guid.NewGuid():N}";
            string projectDir = GetResolvedTempPath();

            try
            {
                // Set a process-level env var that should NOT appear in the custom environment.
                Environment.SetEnvironmentVariable(excludedVarName, "process_level_value");

                var customEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["MY_CUSTOM_VAR"] = "custom_value",
                    ["ANOTHER_VAR"] = "another_value"
                };

                TaskEnvironment env = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDir, customEnv);

                env.ShouldNotBeNull();
                env.GetEnvironmentVariable("MY_CUSTOM_VAR").ShouldBe("custom_value");
                env.GetEnvironmentVariable("ANOTHER_VAR").ShouldBe("another_value");
                env.GetEnvironmentVariable(excludedVarName).ShouldBeNull();
                env.ProjectDirectory.Value.ShouldBe(projectDir);
            }
            finally
            {
                Environment.SetEnvironmentVariable(excludedVarName, null);
            }
        }

        [Fact]
        public void TaskEnvironment_CreateWithProjectDirectoryAndEnvironment_ReturnsIsolatedInstances()
        {
            string projectDir = GetResolvedTempPath();

            TaskEnvironment env1 = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDir);
            TaskEnvironment env2 = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDir);

            env1.ShouldNotBeSameAs(env2);

            string testVarName = $"MSBUILD_ISOLATION_TEST_{Guid.NewGuid():N}";
            env1.SetEnvironmentVariable(testVarName, "only_in_env1");

            env1.GetEnvironmentVariable(testVarName).ShouldBe("only_in_env1");
            env2.GetEnvironmentVariable(testVarName).ShouldNotBe("only_in_env1");
        }

        [Fact]
        public void TaskEnvironment_CreateWithProjectDirectoryAndEnvironment_NullProjectDirectory_Throws()
        {
            Should.Throw<ArgumentNullException>(() => TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(null!));
        }

        [Fact]
        public void TaskEnvironment_CreateWithProjectDirectoryAndEnvironment_EmptyProjectDirectory_Throws()
        {
            Should.Throw<ArgumentException>(() => TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(string.Empty));
        }

        [Theory]
        [MemberData(nameof(EnvironmentTypes))]
        public void TaskEnvironment_GetAbsolutePath_WithInvalidPathChars_ShouldNotThrow(string environmentType)
        {
            // Construct a path containing an invalid path character
            char invalidChar = Path.GetInvalidPathChars().FirstOrDefault();
            string invalidPath = "invalid" + invalidChar + "path";

            var taskEnvironment = CreateTaskEnvironment(environmentType);

            try
            {
                // Should not throw on invalid path characters
                var absolutePath = taskEnvironment.GetAbsolutePath(invalidPath);

                // The result should contain the invalid path combined with the base directory
                absolutePath.Value.ShouldNotBeNullOrEmpty();
                absolutePath.Value.ShouldContain(invalidPath);
            }
            finally
            {
                DisposeTaskEnvironment(taskEnvironment);
            }
        }
    }
}
