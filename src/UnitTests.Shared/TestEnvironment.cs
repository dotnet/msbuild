// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.Debugging;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Build.UnitTests.Shared;
using Microsoft.Win32;
using Shouldly;
using Xunit;
using CommonWriterType = System.Action<string, string, System.Collections.Generic.IEnumerable<string>>;
using TempPaths = System.Collections.Generic.Dictionary<string, string>;

#nullable disable

namespace Microsoft.Build.UnitTests
{
    public partial class TestEnvironment : IDisposable
    {
        /// <summary>
        ///     List of test invariants to assert value does not change.
        /// </summary>
        private readonly List<TestInvariant> _invariants = new List<TestInvariant>();

        /// <summary>
        ///     List of test variants which need to be reverted when the test completes.
        /// </summary>
        private readonly List<TransientTestState> _variants = new List<TransientTestState>();

        public ITestOutputHelper Output { get; }

        private readonly Lazy<TransientTestFolder> _defaultTestDirectory;

        private bool _disposed;

        public TransientTestFolder DefaultTestDirectory => _defaultTestDirectory.Value;

        /// <summary>
        /// Creates a new test environment with optional configuration for test output handling,
        /// build error monitoring, and .NET environment setup.
        /// </summary>
        /// <param name="output">
        /// Test output helper for capturing and displaying test output.
        /// If null, a default output handler is used.
        /// </param>
        /// <param name="ignoreBuildErrorFiles">
        /// When false (default), the test environment monitors for MSBuild error files
        /// (MSBuild_*.txt) in the temp directory and treats their presence as test failures.
        /// Set to true to disable this monitoring for tests that expect build failures.
        /// </param>
        /// <returns>
        /// A configured TestEnvironment instance with the specified settings applied.
        /// </returns>
        public static TestEnvironment Create(ITestOutputHelper output = null, bool ignoreBuildErrorFiles = false)
        {
            var env = new TestEnvironment(output ?? new DefaultOutput());

            // In most cases, if MSBuild wrote an MSBuild_*.txt to the temp path something went wrong.
            if (!ignoreBuildErrorFiles)
            {
                env.WithInvariant(new BuildFailureLogInvariant());
            }

            // Clear these two environment variables first in case pre-setting affects the test.
            env.SetEnvironmentVariable("MSBUILDLIVELOGGER", null);
            env.SetEnvironmentVariable("MSBUILDTERMINALLOGGER", null);
            env.SetEnvironmentVariable("MSBUILDUSESERVER", null);

            return env;
        }

        private TestEnvironment(ITestOutputHelper output)
        {
            Output = output;
            _defaultTestDirectory = new Lazy<TransientTestFolder>(() => CreateFolder());
            SetDefaultInvariant();
        }

        public void Dispose()
        {
            Cleanup();
            GC.SuppressFinalize(this);
        }

        ~TestEnvironment()
        {
            Cleanup();
        }

        /// <summary>
        ///     Revert / cleanup variants and then assert invariants.
        /// </summary>
        private void Cleanup()
        {
            if (!_disposed)
            {
                _disposed = true;

                // Reset test variants in reverse order to get back to original state.
                for (int i = _variants.Count - 1; i >= 0; i--)
                {
                    _variants[i].Revert();
                }

                // Assert invariants
                foreach (var item in _invariants)
                {
                    item.AssertInvariant(Output);
                }

                SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
                ChangeWaves.ResetStateForTests();
                BuildEnvironmentHelper.ResetInstance_ForUnitTestsOnly();
            }
        }

        /// <summary>
        ///     Evaluate the test with the given invariant.
        /// </summary>
        /// <param name="invariant">Test invariant to assert unchanged on completion.</param>
        public T WithInvariant<T>(T invariant) where T : TestInvariant
        {
            _invariants.Add(invariant);
            return invariant;
        }

        /// <summary>
        ///     Evaluate the test with the given transient test state.
        /// </summary>
        /// <returns>Test state to revert on completion.</returns>
        public T WithTransientTestState<T>(T transientState) where T : TransientTestState
        {
            _variants.Add(transientState);
            return transientState;
        }

        /// <summary>
        ///     Clears all test invariants. This should only be used if there is a known
        ///     issue with a test!
        /// </summary>
        public void ClearTestInvariants()
        {
            _invariants.Clear();
        }

        #region Common test variants

        private void SetDefaultInvariant()
        {
            // Temp folder should not change before and after a test
            WithInvariant(new StringInvariant("Path.GetTempPath()", Path.GetTempPath));

            // Temp folder should not change before and after a test
            WithInvariant(new StringInvariant("Directory.GetCurrentDirectory", Directory.GetCurrentDirectory));

            WithEnvironmentInvariant();
        }

        /// <summary>
        ///     Creates a test invariant that asserts an environment variable does not change during the test.
        /// </summary>
        /// <param name="environmentVariableName">Name of the environment variable.</param>
        public TestInvariant WithEnvironmentVariableInvariant(string environmentVariableName)
        {
            return WithInvariant(new StringInvariant(environmentVariableName,
                () => Environment.GetEnvironmentVariable(environmentVariableName)));
        }
        /// <summary>
        /// Creates a test invariant which asserts that the environment variables do not change
        /// </summary>
        public TestInvariant WithEnvironmentInvariant()
        {
            return WithInvariant(new EnvironmentInvariant());
        }

        /// <summary>
        ///     Creates a string invariant that will assert the value is the same before and after the test.
        /// </summary>
        /// <param name="name">Name of the item to keep track of.</param>
        /// <param name="value">Delegate to get the value for the invariant.</param>
        public TestInvariant WithStringInvariant(string name, Func<string> value)
        {
            return WithInvariant(new StringInvariant(name, value));
        }

        /// <summary>
        /// Creates a new temp path
        /// </summary>
        public TransientTempPath CreateNewTempPath()
        {
            var folder = CreateFolder();
            return SetTempPath(folder.Path, true);
        }

        /// <summary>
        /// Creates a new temp path with a custom subfolder
        /// </summary>
        public TransientTempPath CreateNewTempPathWithSubfolder(string subfolder)
        {
            var folder = CreateFolder(null, true, subfolder);
            return WithTransientTestState(SetTempPath(folder.Path, true));
        }

        /// <summary>
        /// Creates a new temp path
        /// Sets all OS temp environment variables to the new path
        ///
        /// Cleanup:
        /// - restores OS temp environment variables
        /// </summary>
        public TransientTempPath SetTempPath(string tempPath, bool deleteTempDirectory = false)
        {
            return WithTransientTestState(new TransientTempPath(tempPath, deleteTempDirectory));
        }

        /// <summary>
        ///     Creates a test variant that corresponds to a temporary file which will be deleted when the test completes.
        /// </summary>
        /// <param name="extension">Extensions of the file (defaults to '.tmp')</param>
        public TransientTestFile CreateFile(string extension = ".tmp")
        {
            return WithTransientTestState(new TransientTestFile(extension, createFile: true, expectedAsOutput: false));
        }

        public TransientTestFile CreateFile(string fileName, string contents = "")
        {
            return CreateFile(DefaultTestDirectory, fileName, contents);
        }

        public TransientTestFile CreateFile(TransientTestFolder transientTestFolder, string fileName, string contents = "")
        {
            return WithTransientTestState(new TransientTestFile(transientTestFolder.Path, fileName, contents));
        }

        /// <summary>
        ///     Creates a test variant that corresponds to a temporary file under a specific temporary folder. File will
        ///     be cleaned up when the test completes.
        /// </summary>
        /// <param name="transientTestFolder"></param>
        /// <param name="extension">Extension of the file (defaults to '.tmp')</param>
        public TransientTestFile CreateFile(TransientTestFolder transientTestFolder, string extension = ".tmp")
        {
            return WithTransientTestState(new TransientTestFile(transientTestFolder.Path, extension,
                createFile: true, expectedAsOutput: false));
        }


        /// <summary>
        ///     Gets a transient test file associated with a unique file name but does not create the file.
        /// </summary>
        /// <param name="extension">Extension of the file (defaults to '.tmp')</param>
        /// <returns></returns>
        public TransientTestFile GetTempFile(string extension = ".tmp")
        {
            return WithTransientTestState(new TransientTestFile(extension, createFile: false, expectedAsOutput: false));
        }

        /// <summary>
        ///     Gets a transient test file under a specified folder associated with a unique file name but does not create the file.
        /// </summary>
        /// <param name="transientTestFolder">Temp folder</param>
        /// <param name="extension">Extension of the file (defaults to '.tmp')</param>
        /// <returns></returns>
        public TransientTestFile GetTempFile(TransientTestFolder transientTestFolder, string extension = ".tmp")
        {
            return WithTransientTestState(new TransientTestFile(transientTestFolder.Path, extension,
                createFile: false, expectedAsOutput: false));
        }

        /// <summary>
        ///     Create a temp file name that is expected to exist when the test completes.
        /// </summary>
        /// <param name="extension">Extension of the file (defaults to '.tmp')</param>
        /// <returns></returns>
        public TransientTestFile ExpectFile(string extension = ".tmp")
        {
            return WithTransientTestState(new TransientTestFile(extension, createFile: false, expectedAsOutput: true));
        }

        /// <summary>
        ///     Create a temp file name that is expected to exist under specified folder when the test completes.
        /// </summary>
        /// <param name="folderPath">Folder path of the file.</param>
        /// <param name="extension">Extension of the file (defaults to '.tmp')</param>
        /// <returns></returns>
        public TransientTestFile ExpectFile(string folderPath, string extension = ".tmp")
        {
            return WithTransientTestState(new TransientTestFile(folderPath, extension, createFile: false, expectedAsOutput: true));
        }

        /// <summary>
        ///     Creates a test variant used to add a unique temporary folder during a test. Will be deleted when the test
        ///     completes.
        /// </summary>
        public TransientTestFolder CreateFolder(string folderPath = null, bool createFolder = true, string subfolder = null)
        {
            var folder = WithTransientTestState(new TransientTestFolder(folderPath, createFolder, subfolder));

            Assert.True(!(createFolder ^ FileSystems.Default.DirectoryExists(folder.Path)));

            return folder;
        }

        /// <summary>
        ///     Creates a test variant used to add a unique temporary folder during a test. Will be deleted when the test
        ///     completes.
        /// </summary>
        public TransientTestFolder CreateFolder(bool createFolder)
        {
            return CreateFolder(null, createFolder);
        }

        /// <summary>
        ///  Creates a uniquely named registry key under <c>HKEY_CURRENT_USER</c> that is deleted, along with its
        ///  subkeys and values, when this test environment is disposed.
        /// </summary>
        /// <returns>
        ///  The created registry key.
        /// </returns>
        [SupportedOSPlatform("windows")]
        public TransientTestRegistryKey CreateRegistryKey()
            => WithTransientTestState(new TransientTestRegistryKey());

        /// <summary>
        /// Creates a debugger which can be used to write to from anywhere in the msbuild code base
        /// It also enables logging in the out of proc nodes, but the given writer object would not be available in the nodes, set one in OutOfProcNode
        /// </summary>
        public TransientPrintLineDebugger CreatePrintLineDebugger(CommonWriterType writer)
        {
            return WithTransientTestState(new TransientPrintLineDebugger(this, writer));
        }

        /// <summary>
        /// Creates a debugger which can be used to write to from (hopefully) anywhere in the msbuild code base using the ITestOutputWriter in this TestEnvironmentHelper
        /// Will not work for out of proc nodes since the output writer does not reach into those
        public TransientPrintLineDebugger CreatePrintLineDebuggerWithTestOutputHelper()
        {
            Assumed.NotNull(Output);
            return WithTransientTestState(new TransientPrintLineDebugger(this, OutPutHelperWriter(Output)));

            CommonWriterType OutPutHelperWriter(ITestOutputHelper output)
            {
                return (id, callsite, args) => output.WriteLine(PrintLineDebuggerWriters.SimpleFormat(id, callsite, args));
            }
        }

        /// <summary>
        /// Gets the original value of an environment variable. Can be needed to assert in a test.
        /// </summary>
        public string GetEnvironmentVariable(string variableName)
        {
            for (int i = 0; i < _variants.Count; i++)
            {
                if (_variants[i] is TransientTestEnvironmentVariable ttev && ttev.EnvironmentVariableName == variableName)
                {
                    return ttev.OriginalValue;
                }
            }

            return null;
        }

        /// <summary>
        ///     Create an test variant used to change the value of an environment variable during a test. Original value
        ///     will be restored when complete.
        /// </summary>
        public TransientTestState SetEnvironmentVariable(string environmentVariableName, string newValue)
        {
            return WithTransientTestState(new TransientTestEnvironmentVariable(environmentVariableName, newValue));
        }

        /// <summary>
        ///  Sets an AppContext switch until this test environment is disposed, then restores its prior state.
        /// </summary>
        /// <param name="switchName">The name of the switch to set.</param>
        /// <param name="value"><see langword="true"/> to enable the switch; <see langword="false"/> to disable it.</param>
        /// <exception cref="ArgumentException"><paramref name="switchName"/> is <see langword="null"/> or empty.</exception>
        /// <exception cref="InvalidOperationException">The runtime's AppContext switch table field could not be found.</exception>
        public void SetAppContextSwitch(string switchName, bool value)
        {
            var state = new TransientAppContextSwitch(switchName);
            state.Set(value);
            WithTransientTestState(state);
        }

        /// <summary>
        ///  Clears an AppContext switch until this test environment is disposed, then restores its prior state.
        /// </summary>
        /// <param name="switchName">The name of the switch to clear.</param>
        /// <exception cref="ArgumentException"><paramref name="switchName"/> is <see langword="null"/> or empty.</exception>
        /// <exception cref="InvalidOperationException">The runtime's AppContext switch table field could not be found.</exception>
        public void ClearAppContextSwitch(string switchName)
        {
            var state = new TransientAppContextSwitch(switchName);
            state.Clear();
            WithTransientTestState(state);
        }

        public TransientTestState SetCurrentDirectory(string newWorkingDirectory)
        {
            return WithTransientTestState(new TransientWorkingDirectory(newWorkingDirectory));
        }

        /// <summary>
        /// Register process ID to be finished/killed after tests ends.
        /// </summary>
        public TransientTestProcess WithTransientProcess(int processId)
        {
            TransientTestProcess transientTestProcess = new(processId);
            return WithTransientTestState(transientTestProcess);
        }

        /// <summary>
        /// Register transient debug engine.
        /// Usable for tests which investigating might need msbuild debug logs.
        /// </summary>
        public TransientDebugEngine WithTransientDebugEngineForNewProcesses(bool state)
        {
            TransientDebugEngine transient = new(state);
            return WithTransientTestState(transient);
        }

        #endregion

#nullable enable
        private sealed class TransientAppContextSwitch : TransientTestState
        {
            // AppContext has no public API for removing a switch, so use reflection to access the runtime's
            // private switch table. Read and write the entry directly so cleanup can restore either the
            // original entry or its absence without a lookup that could repopulate the table.
#if NETFRAMEWORK
            private const string SwitchTableFieldName = "s_switchMap";
#else
            private const string SwitchTableFieldName = "s_switches";
#endif

            private static readonly FieldInfo? s_switchTableField =
                typeof(AppContext).GetField(SwitchTableFieldName, BindingFlags.NonPublic | BindingFlags.Static);

            private readonly string _switchName;
            private readonly object? _originalEntry;

            public TransientAppContextSwitch(string switchName)
            {
                ArgumentException.ThrowIfNullOrEmpty(switchName);
                _switchName = switchName;

                // Preserve the actual table entry, not a value supplied by runtime configuration.
                if (GetSwitchTable() is { } switches)
                {
                    lock (switches)
                    {
                        _originalEntry = switches[switchName];
                    }
                }
            }

            public void Set(bool value)
                => AppContext.SetSwitch(_switchName, value);

            public void Clear()
                => WriteEntry(null);

            public override void Revert()
                => WriteEntry(_originalEntry);

            /// <summary>
            ///  Reads the runtime's AppContext switch table without initializing it.
            /// </summary>
            /// <returns>
            ///  The switch table, or <see langword="null"/> if the runtime has not created it yet.
            /// </returns>
            /// <exception cref="InvalidOperationException">The switch table field could not be found.</exception>
            private static IDictionary? GetSwitchTable()
            {
                if (s_switchTableField is null)
                {
                    throw new InvalidOperationException($"Could not find the AppContext switch table field '{SwitchTableFieldName}' on this runtime.");
                }

                return (IDictionary?)s_switchTableField.GetValue(null);
            }

            private void WriteEntry(object? entry)
            {
                if (GetSwitchTable() is { } switches)
                {
                    lock (switches)
                    {
                        if (entry is null)
                        {
                            switches.Remove(_switchName);
                        }
                        else
                        {
                            switches[_switchName] = entry;
                        }
                    }
                }
            }
        }
#nullable disable

        private sealed class DefaultOutput : ITestOutputHelper
        {
            // Probably unreachable. Don't bother implementing it unless we hit this exception.
            public string Output => throw new InvalidOperationException();

            public void Write(string message)
                => Console.Write(message);

            public void Write(string format, params object[] args)
                => Console.Write(format, args);

            public void WriteLine(string message)
            {
                Console.WriteLine(message);
            }

            public void WriteLine(string format, params object[] args)
            {
                Console.WriteLine(format, args);
            }
        }

        /// <summary>
        /// MSBuild launches the debugger on ErrorUtilities exceptions when in DEBUG. Disable this in tests that assert these exceptions.
        /// </summary>
        public void DoNotLaunchDebugger()
        {
            SetEnvironmentVariable("MSBUILDDONOTLAUNCHDEBUGGER", "1");
        }
    }

    /// <summary>
    ///     Things that are expected not to change and should be asserted before and after running.
    /// </summary>
    public abstract class TestInvariant
    {
        public abstract void AssertInvariant(ITestOutputHelper output);
    }

    /// <summary>
    ///     Things that are expected to change and should be reverted after running.
    /// </summary>
    public abstract class TransientTestState
    {
        public abstract void Revert();
    }

    public class StringInvariant : TestInvariant
    {
        private readonly Func<string> _accessorFunc;
        private readonly string _name;
        private readonly string _originalValue;

        public StringInvariant(string name, Func<string> accessorFunc)
        {
            _name = name;
            _accessorFunc = accessorFunc;
            _originalValue = accessorFunc();
        }

        public override void AssertInvariant(ITestOutputHelper output)
        {
            var currentValue = _accessorFunc();

            // Something like the following might be preferrable, but the assertion method truncates the values leaving us without
            //  useful information.  So use Assert.True instead
            //  Assert.Equal($"{_name}: {_originalValue}", $"{_name}: {_accessorFunc()}");

            Assert.True(currentValue == _originalValue, $"Expected {_name} to be '{_originalValue}', but it was '{currentValue}'");
        }
    }

    public class EnvironmentInvariant : TestInvariant
    {
        private readonly IDictionary _initialEnvironment;

        public EnvironmentInvariant()
        {
            _initialEnvironment = Environment.GetEnvironmentVariables();
        }

        public override void AssertInvariant(ITestOutputHelper output)
        {
            var environment = Environment.GetEnvironmentVariables();

            AssertDictionaryInclusion(_initialEnvironment, environment, "added");
            AssertDictionaryInclusion(environment, _initialEnvironment, "removed");

            void AssertDictionaryInclusion(IDictionary superset, IDictionary subset, string operation)
            {
                foreach (var key in subset.Keys)
                {
                    if (key is "_MSBUILDTLENABLED"
                        or "MSBuildLoadMicrosoftTargetsReadOnly"
                        or "MSBUILDLOADALLFILESASWRITEABLE"
                        || IsInstrumentationEnvironmentVariable((string)key))
                    {
                        continue;
                    }

                    // workaround for https://github.com/dotnet/msbuild/pull/3866
                    // if the initial environment had empty keys, then MSBuild will accidentally remove them via Environment.SetEnvironmentVariable
                    if (operation != "removed" || !string.IsNullOrEmpty((string)subset[key]))
                    {
                        superset.Contains(key).ShouldBe(true, $"environment variable {operation}: {key}");
                        superset[key].ShouldBe(subset[key]);
                    }
                }
            }

            // Skip env vars injected by .NET profiler-based instrumentation tools (e.g. Clever Test Selection,
            // code coverage). These are set by the host process for the test runner but are not present in the
            // parent process, so they appear as "added" entries that would otherwise fail this invariant.
            static bool IsInstrumentationEnvironmentVariable(string key) =>
                key.StartsWith("CORECLR_PROFILER", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("COR_PROFILER", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CORECLR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("COR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MicrosoftInstrumentationEngine_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MicrosoftCodeCoverage", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CleverTestsSelection", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CTS_", StringComparison.OrdinalIgnoreCase);
        }
    }

    public class BuildFailureLogInvariant : TestInvariant
    {
        private const string MSBuildLogFiles = "MSBuild_*.txt";
        private readonly string[] _originalFiles;

        public BuildFailureLogInvariant()
        {
            _originalFiles = GetMSBuildLogFiles();
        }

        private string[] GetMSBuildLogFiles()
        {
            List<string> files = new();
            string debugPath = FileUtilities.TempFileDirectory;
            if (debugPath != null)
            {
                try
                {
                    files.AddRange(Directory.GetFiles(debugPath, MSBuildLogFiles));
                }
                catch (DirectoryNotFoundException)
                {
                    // Temp folder might have been deleted by other TestEnvironment logic
                }
            }

            debugPath = DebugUtils.DebugPath;
            if (debugPath != null)
            {
                try
                {
                    files.AddRange(Directory.GetFiles(debugPath, MSBuildLogFiles));
                }
                catch (DirectoryNotFoundException)
                {
                    // Debug folder might not have been created
                }
            }

            try
            {
                files.AddRange(Directory.GetFiles(Path.GetTempPath(), MSBuildLogFiles));
            }
            catch (DirectoryNotFoundException)
            {
                // Temp folder might have been deleted by other TestEnvironment logic
            }

            return files.Distinct(StringComparer.InvariantCultureIgnoreCase).ToArray();
        }

        public override void AssertInvariant(ITestOutputHelper output)
        {
            var newFiles = GetMSBuildLogFiles();

            int newFilesCount = newFiles.Length;
            foreach (FileInfo file in newFiles.Except(_originalFiles).Select(f => new FileInfo(f)))
            {
                string contents = File.ReadAllText(file.FullName);

                // Delete the file so we don't pollute the build machine
                FileUtilities.DeleteNoThrow(file.FullName);

                // Ignore clean shutdown trace logs.
                if (Regex.IsMatch(file.Name, @"MSBuild_NodeShutdown_\d+\.txt") &&
                    Regex.IsMatch(contents, @"Node shutting down with reason BuildComplete and exception:\s*"))
                {
                    newFilesCount--;
                    continue;
                }

                // Communication or coordinator trace file.
                // This is probably fine, but add it to the test output, because it was likely turned on for a reason.
                if (Regex.IsMatch(file.Name, @"MSBuild_CommTrace_PID_\d+\.txt") ||
                    Regex.IsMatch(file.Name, @"MSBuild_CoordinatorTrace_PID_\d+\.txt"))
                {
                    output.WriteLine($"{file.Name}: {contents}");
                    newFilesCount--;
                    continue;
                }

                output.WriteLine($"Build Error File {file.Name}: {contents}");
            }

            // Assert file count is equal minus any files that were OK
            Assert.Equal(_originalFiles.Length, newFilesCount);
        }
    }

    public class CustomConditionInvariant : TestInvariant
    {
        private readonly Func<bool> _condition;

        public CustomConditionInvariant(Func<bool> condition)
        {
            _condition = condition;
        }

        public override void AssertInvariant(ITestOutputHelper output)
        {
            _condition().ShouldBeTrue();
        }
    }

    public class TransientTempPath : TransientTestState
    {
        private const string TMP = "TMP";
        private const string TMPDIR = "TMPDIR";
        private const string TEMP = "TEMP";

        private readonly bool _deleteTempDirectory;

        private readonly TempPaths _oldtempPaths;

        public string TempPath { get; }

        public TransientTempPath(string tempPath, bool deleteTempDirectory)
        {
            TempPath = tempPath;
            _deleteTempDirectory = deleteTempDirectory;

            // Ensure the temp directory exists before setting it as TMPDIR
            // This is required because Directory.CreateTempSubdirectory() expects TMPDIR to exist
            Directory.CreateDirectory(tempPath);

            _oldtempPaths = SetTempPath(tempPath);

            // Clear the cached temp directory so FileUtilities picks up the new TMPDIR/TMP/TEMP
            FileUtilities.ClearTempFileDirectory();
        }

        private static TempPaths SetTempPath(string tempPath)
        {
            var oldTempPaths = GetTempPaths();

            foreach (var key in oldTempPaths.Keys)
            {
                Environment.SetEnvironmentVariable(key, tempPath);
            }

            return oldTempPaths;
        }

        private static TempPaths SetTempPaths(TempPaths tempPaths)
        {
            var oldTempPaths = GetTempPaths();

            foreach (var key in oldTempPaths.Keys)
            {
                Environment.SetEnvironmentVariable(key, tempPaths[key]);
            }

            return oldTempPaths;
        }

        private static TempPaths GetTempPaths()
        {
            var tempPaths = new TempPaths
            {
                [TMP] = Environment.GetEnvironmentVariable(TMP),
                [TEMP] = Environment.GetEnvironmentVariable(TEMP)
            };

            if (NativeMethodsShared.IsUnixLike)
            {
                tempPaths[TMPDIR] = Environment.GetEnvironmentVariable(TMPDIR);
            }

            return tempPaths;
        }

        public override void Revert()
        {
            SetTempPaths(_oldtempPaths);

            // Clear the cached temp directory so FileUtilities picks up the restored TMPDIR/TMP/TEMP
            FileUtilities.ClearTempFileDirectory();

            if (_deleteTempDirectory)
            {
                FileUtilities.DeleteDirectoryNoThrow(TempPath, recursive: true);
            }
        }
    }

    public class TransientTestProcess : TransientTestState
    {
        private readonly int _processId;

        public TransientTestProcess(int processId)
        {
            _processId = processId;
        }

        public override void Revert()
        {
            if (_processId > -1)
            {
                try
                {
                    using Process process = Process.GetProcessById(_processId);
                    process.KillTree(1000);
                }
                catch
                {
                    // ignore if process is already dead
                }
            }
        }
    }

    public class TransientDebugEngine : TransientTestState
    {
        private readonly string _previousDebugEngineEnv;
        private readonly string _previousDebugPath;

        public TransientDebugEngine(bool enabled)
        {
            _previousDebugEngineEnv = Environment.GetEnvironmentVariable("MSBuildDebugEngine");
            _previousDebugPath = Environment.GetEnvironmentVariable("MSBUILDDEBUGPATH");

            if (enabled)
            {
                Environment.SetEnvironmentVariable("MSBuildDebugEngine", "1");
                Environment.SetEnvironmentVariable("MSBUILDDEBUGPATH", FileUtilities.TempFileDirectory);
            }
            else
            {
                Environment.SetEnvironmentVariable("MSBuildDebugEngine", null);
                Environment.SetEnvironmentVariable("MSBUILDDEBUGPATH", null);
            }
        }

        public override void Revert()
        {
            Environment.SetEnvironmentVariable("MSBuildDebugEngine", _previousDebugEngineEnv);
            Environment.SetEnvironmentVariable("MSBUILDDEBUGPATH", _previousDebugPath);
        }
    }

    public class TransientTestFile : TransientTestState
    {
        private readonly bool _expectedAsOutput;

        public TransientTestFile(string extension, bool createFile, bool expectedAsOutput)
        {
            _expectedAsOutput = expectedAsOutput;
            Path = FileUtilities.GetTemporaryFile(null, null, extension, createFile);
        }

        public TransientTestFile(string rootPath, string extension, bool createFile, bool expectedAsOutput)
        {
            _expectedAsOutput = expectedAsOutput;
            Path = FileUtilities.GetTemporaryFile(rootPath, null, extension, createFile);
        }

        public TransientTestFile(string rootPath, string fileName, string contents = null)
        {
            Path = System.IO.Path.Combine(rootPath, fileName);

            File.WriteAllText(Path, contents ?? string.Empty);
        }

        public string Path { get; }

        public override void Revert()
        {
            try
            {
                if (_expectedAsOutput)
                {
                    Assert.True(FileSystems.Default.FileExists(Path), $"A file expected as an output does not exist: {Path}");
                }
            }
            finally
            {
                FileUtilities.DeleteNoThrow(Path);
            }
        }

        public void Delete()
        {
            File.Delete(Path);
        }
    }

    public class TransientTestFolder : TransientTestState
    {
        public TransientTestFolder(string folderPath = null, bool createFolder = true, string subfolder = null)
        {
            Path = folderPath ?? FileUtilities.GetTemporaryDirectory(createFolder, subfolder);

            if (createFolder)
            {
                Directory.CreateDirectory(Path);
            }
        }

        public TransientTestFolder CreateDirectory(string directoryName)
        {
            return new TransientTestFolder(System.IO.Path.Combine(Path, directoryName));
        }

        public TransientTestFile CreateFile(string fileName, string contents = null)
        {
            return new TransientTestFile(Path, fileName, contents);
        }

        public string Path { get; }

        public override void Revert()
        {
            // Basic checks to make sure we're not deleting something very obviously wrong (e.g.
            // the entire temp drive).
            Path.ShouldNotBeNullOrEmpty();
            Path.ShouldNotBe(@"\");
            Path.ShouldNotBe(@"/");
            System.IO.Path.GetFullPath(Path).ShouldNotBe(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
            System.IO.Path.IsPathRooted(Path).ShouldBeTrue($"{Path} is not rooted");

            FileUtilities.DeleteDirectoryNoThrow(Path, true);
        }
    }

    public class TransientTestEnvironmentVariable : TransientTestState
    {
        private readonly string _environmentVariableName;
        private readonly string _originalValue;

        public TransientTestEnvironmentVariable(string environmentVariableName, string newValue)
        {
            _environmentVariableName = environmentVariableName;
            _originalValue = Environment.GetEnvironmentVariable(environmentVariableName);

            Environment.SetEnvironmentVariable(environmentVariableName, newValue);
        }

        public string EnvironmentVariableName => _environmentVariableName;

        public string OriginalValue => _originalValue;

        public override void Revert()
            => Environment.SetEnvironmentVariable(_environmentVariableName, _originalValue);
    }

    /// <summary>
    ///  A uniquely named registry key under <c>HKEY_CURRENT_USER</c> that is deleted, along with its subkeys and values,
    ///  when reverted.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class TransientTestRegistryKey : TransientTestState
    {
        internal TransientTestRegistryKey()
        {
            // A unique name keeps test processes that run at the same time, such as the .NET and .NET Framework
            // runs, from creating or deleting each other's keys.
            SubKeyPath = $@"Software\Microsoft\MSBuild_test_{Guid.NewGuid():N}";
            Key = Registry.CurrentUser.CreateSubKey(SubKeyPath);
            Name = Key.Name;
        }

        /// <summary>
        ///  Gets the open, writable registry key.
        /// </summary>
        public RegistryKey Key { get; }

        /// <summary>
        ///  Gets the full name of the registry key, starting with <c>HKEY_CURRENT_USER</c>.
        /// </summary>
        public string Name { get; }

        /// <summary>
        ///  Gets the path of the registry key relative to <c>HKEY_CURRENT_USER</c>.
        /// </summary>
        public string SubKeyPath { get; }

        public override void Revert()
        {
            Key.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(SubKeyPath, throwOnMissingSubKey: false);
        }
    }

    public class TransientWorkingDirectory : TransientTestState
    {
        private readonly string _originalValue;

        public TransientWorkingDirectory(string newWorkingDirectory)
        {
            _originalValue = Directory.GetCurrentDirectory();
            Directory.SetCurrentDirectory(newWorkingDirectory);
        }

        public override void Revert()
        {
            Directory.SetCurrentDirectory(_originalValue);
        }
    }

    public class TransientZipArchive : TransientTestState
    {
        private TransientZipArchive()
        {
        }

        public string Path { get; set; }

        public static TransientZipArchive Create(TransientTestFolder source, TransientTestFolder destination, string filename = "test.zip")
        {
            Directory.CreateDirectory(destination.Path);

            string path = System.IO.Path.Combine(destination.Path, filename);

            ZipFile.CreateFromDirectory(source.Path, path);

            return new TransientZipArchive
            {
                Path = path
            };
        }

        public override void Revert()
        {
            FileUtilities.DeleteNoThrow(Path);
        }
    }

    public class TransientPrintLineDebugger : TransientTestState
    {
        private readonly PrintLineDebugger _printLineDebugger;

        public TransientPrintLineDebugger(TestEnvironment environment, CommonWriterType writer)
        {
            _printLineDebugger = PrintLineDebugger.Create(writer);
        }

        public override void Revert()
        {
            _printLineDebugger.Dispose();
        }
    }
}
