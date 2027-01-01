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
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.Debugging;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Win32;
using Shouldly;
using Xunit;
using CommonWriterType = System.Action<string, string, System.Collections.Generic.IEnumerable<string>>;

namespace Microsoft.Build.UnitTests;

/// <summary>
///  Manages temporary changes that a test makes, such as files, folders, environment variables, and AppContext
///  switches, and checks that values which must not change are unchanged at the end of the test.
/// </summary>
/// <remarks>
///  When disposed, a test environment reverts its changes in reverse order and then asserts its invariants.
/// </remarks>
public partial class TestEnvironment : IDisposable
{
    /// <summary>
    ///  Values that are asserted to be unchanged when the test completes.
    /// </summary>
    private readonly List<TestInvariant> _invariants = [];

    /// <summary>
    ///  Changes that are reverted when the test completes.
    /// </summary>
    private readonly List<TransientTestState> _variants = [];

    private readonly Lazy<TransientTestFolder> _defaultTestDirectory;

    private bool _disposed;

    private TestEnvironment(ITestOutputHelper output)
    {
        Output = output;
        _defaultTestDirectory = new Lazy<TransientTestFolder>(() => CreateFolder());
        SetDefaultInvariants();
    }

    ~TestEnvironment()
        => Cleanup();

    /// <summary>
    ///  Gets the helper that receives test output.
    /// </summary>
    public ITestOutputHelper Output { get; }

    /// <summary>
    ///  Gets a temporary folder that is created on first use and deleted when this test environment is disposed.
    /// </summary>
    public TransientTestFolder DefaultTestDirectory => _defaultTestDirectory.Value;

    /// <summary>
    ///  Creates a test environment.
    /// </summary>
    /// <param name="output">
    ///  The helper that receives test output. If <see langword="null"/>, output is written to the console.
    /// </param>
    /// <param name="ignoreBuildErrorFiles">
    ///  <see langword="true"/> to skip checking for MSBuild error files (<c>MSBuild_*.txt</c>) when the test
    ///  environment is disposed; otherwise, <see langword="false"/>. Pass <see langword="true"/> for tests that
    ///  expect build failures.
    /// </param>
    /// <returns>
    ///  The new test environment.
    /// </returns>
    public static TestEnvironment Create(ITestOutputHelper? output = null, bool ignoreBuildErrorFiles = false)
    {
        var env = new TestEnvironment(output ?? new DefaultOutput());

        // In most cases, if MSBuild wrote an MSBuild_*.txt to the temp path something went wrong.
        if (!ignoreBuildErrorFiles)
        {
            env.WithInvariant(new BuildFailureLogInvariant());
        }

        // Clear these environment variables first in case pre-setting affects the test.
        env.SetEnvironmentVariable("MSBUILDLIVELOGGER", null);
        env.SetEnvironmentVariable("MSBUILDTERMINALLOGGER", null);
        env.SetEnvironmentVariable("MSBUILDUSESERVER", null);

        return env;
    }

    public void Dispose()
    {
        Cleanup();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///  Reverts changes in reverse order and then asserts invariants.
    /// </summary>
    private void Cleanup()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Revert changes in reverse order to get back to the original state.
        for (int i = _variants.Count - 1; i >= 0; i--)
        {
            _variants[i].Revert();
        }

        foreach (TestInvariant invariant in _invariants)
        {
            invariant.AssertInvariant(Output);
        }

        SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
        ChangeWaves.ResetStateForTests();
        BuildEnvironmentHelper.ResetInstance_ForUnitTestsOnly();
    }

    /// <summary>
    ///  Adds an invariant that is asserted when this test environment is disposed.
    /// </summary>
    /// <typeparam name="T">The type of the invariant.</typeparam>
    /// <param name="invariant">The invariant to assert.</param>
    /// <returns>
    ///  The <paramref name="invariant"/>.
    /// </returns>
    public T WithInvariant<T>(T invariant)
        where T : TestInvariant
    {
        _invariants.Add(invariant);
        return invariant;
    }

    /// <summary>
    ///  Adds a change that is reverted when this test environment is disposed.
    /// </summary>
    /// <typeparam name="T">The type of the change.</typeparam>
    /// <param name="transientState">The change to revert.</param>
    /// <returns>
    ///  The <paramref name="transientState"/>.
    /// </returns>
    public T WithTransientTestState<T>(T transientState)
        where T : TransientTestState
    {
        _variants.Add(transientState);
        return transientState;
    }

    /// <summary>
    ///  Removes all invariants. Use this only for a test with a known issue.
    /// </summary>
    public void ClearTestInvariants()
        => _invariants.Clear();

    private void SetDefaultInvariants()
    {
        // The temp folder should not change during a test.
        WithInvariant(new StringInvariant("Path.GetTempPath()", Path.GetTempPath));

        // The current directory should not change during a test.
        WithInvariant(new StringInvariant("Directory.GetCurrentDirectory", Directory.GetCurrentDirectory));

        WithEnvironmentInvariant();
    }

    /// <summary>
    ///  Adds an invariant that asserts an environment variable does not change during the test.
    /// </summary>
    /// <param name="environmentVariableName">The name of the environment variable.</param>
    /// <returns>
    ///  The new invariant.
    /// </returns>
    public TestInvariant WithEnvironmentVariableInvariant(string environmentVariableName)
        => WithInvariant(new StringInvariant(environmentVariableName, () => Environment.GetEnvironmentVariable(environmentVariableName)));

    /// <summary>
    ///  Adds an invariant that asserts no environment variables are added, removed, or changed during the test.
    /// </summary>
    /// <returns>
    ///  The new invariant.
    /// </returns>
    public TestInvariant WithEnvironmentInvariant()
        => WithInvariant(new EnvironmentInvariant());

    /// <summary>
    ///  Adds an invariant that asserts a string value is the same before and after the test.
    /// </summary>
    /// <param name="name">The name of the value, used in the failure message.</param>
    /// <param name="value">A delegate that gets the value.</param>
    /// <returns>
    ///  The new invariant.
    /// </returns>
    public TestInvariant WithStringInvariant(string name, Func<string?> value)
        => WithInvariant(new StringInvariant(name, value));

    /// <summary>
    ///  Creates a temporary folder and makes it the temp path for the duration of the test.
    /// </summary>
    /// <returns>
    ///  The new temp path. The folder is deleted when this test environment is disposed.
    /// </returns>
    public TransientTempPath CreateNewTempPath()
        => SetTempPath(CreateFolder().Path, deleteTempDirectory: true);

    /// <summary>
    ///  Creates a temporary folder with the given subfolder and makes the subfolder the temp path for the duration
    ///  of the test.
    /// </summary>
    /// <param name="subfolder">The name of the subfolder.</param>
    /// <returns>
    ///  The new temp path. The folder is deleted when this test environment is disposed.
    /// </returns>
    public TransientTempPath CreateNewTempPathWithSubfolder(string subfolder)
        => SetTempPath(CreateFolder(subfolder: subfolder).Path, deleteTempDirectory: true);

    /// <summary>
    ///  Sets the operating system's temp path environment variables to <paramref name="tempPath"/> and restores them
    ///  when this test environment is disposed.
    /// </summary>
    /// <param name="tempPath">The new temp path. The folder is created if it does not exist.</param>
    /// <param name="deleteTempDirectory">
    ///  <see langword="true"/> to delete <paramref name="tempPath"/> when this test environment is disposed;
    ///  otherwise, <see langword="false"/>.
    /// </param>
    /// <returns>
    ///  The new temp path.
    /// </returns>
    public TransientTempPath SetTempPath(string tempPath, bool deleteTempDirectory = false)
        => WithTransientTestState(new TransientTempPath(tempPath, deleteTempDirectory));

    /// <summary>
    ///  Creates an empty, uniquely named file in the temp folder that is deleted when this test environment is
    ///  disposed.
    /// </summary>
    /// <param name="extension">The extension of the file.</param>
    /// <returns>
    ///  The new file.
    /// </returns>
    public TransientTestFile CreateFile(string extension = ".tmp")
        => WithTransientTestState(new TransientTestFile(extension, createFile: true, expectedAsOutput: false));

    /// <summary>
    ///  Creates a file in <see cref="DefaultTestDirectory"/> that is deleted when this test environment is disposed.
    /// </summary>
    /// <param name="fileName">The name of the file.</param>
    /// <param name="contents">The contents of the file.</param>
    /// <returns>
    ///  The new file.
    /// </returns>
    public TransientTestFile CreateFile(string fileName, string? contents = "")
        => CreateFile(DefaultTestDirectory, fileName, contents);

    /// <summary>
    ///  Creates a file in a folder that is deleted when this test environment is disposed.
    /// </summary>
    /// <param name="transientTestFolder">The folder that contains the file.</param>
    /// <param name="fileName">The name of the file.</param>
    /// <param name="contents">The contents of the file.</param>
    /// <returns>
    ///  The new file.
    /// </returns>
    public TransientTestFile CreateFile(TransientTestFolder transientTestFolder, string fileName, string? contents = "")
        => WithTransientTestState(new TransientTestFile(transientTestFolder.Path, fileName, contents));

    /// <summary>
    ///  Creates an empty, uniquely named file in a folder that is deleted when this test environment is disposed.
    /// </summary>
    /// <param name="transientTestFolder">The folder that contains the file.</param>
    /// <param name="extension">The extension of the file.</param>
    /// <returns>
    ///  The new file.
    /// </returns>
    public TransientTestFile CreateFile(TransientTestFolder transientTestFolder, string extension = ".tmp")
        => WithTransientTestState(new TransientTestFile(transientTestFolder.Path, extension, createFile: true, expectedAsOutput: false));

    /// <summary>
    ///  Gets a unique file name in the temp folder without creating the file. The file is deleted when this test
    ///  environment is disposed, if it exists.
    /// </summary>
    /// <param name="extension">The extension of the file.</param>
    /// <returns>
    ///  The file.
    /// </returns>
    public TransientTestFile GetTempFile(string extension = ".tmp")
        => WithTransientTestState(new TransientTestFile(extension, createFile: false, expectedAsOutput: false));

    /// <summary>
    ///  Gets a unique file name in a folder without creating the file. The file is deleted when this test
    ///  environment is disposed, if it exists.
    /// </summary>
    /// <param name="transientTestFolder">The folder that contains the file.</param>
    /// <param name="extension">The extension of the file.</param>
    /// <returns>
    ///  The file.
    /// </returns>
    public TransientTestFile GetTempFile(TransientTestFolder transientTestFolder, string extension = ".tmp")
        => WithTransientTestState(new TransientTestFile(transientTestFolder.Path, extension, createFile: false, expectedAsOutput: false));

    /// <summary>
    ///  Gets a unique file name in the temp folder for a file that the test is expected to create. When this test
    ///  environment is disposed, it asserts that the file exists and then deletes it.
    /// </summary>
    /// <param name="extension">The extension of the file.</param>
    /// <returns>
    ///  The file.
    /// </returns>
    public TransientTestFile ExpectFile(string extension = ".tmp")
        => WithTransientTestState(new TransientTestFile(extension, createFile: false, expectedAsOutput: true));

    /// <summary>
    ///  Gets a unique file name in a folder for a file that the test is expected to create. When this test
    ///  environment is disposed, it asserts that the file exists and then deletes it.
    /// </summary>
    /// <param name="folderPath">The path of the folder that contains the file.</param>
    /// <param name="extension">The extension of the file.</param>
    /// <returns>
    ///  The file.
    /// </returns>
    public TransientTestFile ExpectFile(string folderPath, string extension = ".tmp")
        => WithTransientTestState(new TransientTestFile(folderPath, extension, createFile: false, expectedAsOutput: true));

    /// <summary>
    ///  Creates a folder that is deleted, along with its contents, when this test environment is disposed.
    /// </summary>
    /// <param name="folderPath">
    ///  The path of the folder. If <see langword="null"/>, a uniquely named folder in the temp folder is used.
    /// </param>
    /// <param name="createFolder">
    ///  <see langword="true"/> to create the folder; otherwise, <see langword="false"/>.
    /// </param>
    /// <param name="subfolder">
    ///  The name of a subfolder to use within a uniquely named temp folder. Ignored when <paramref name="folderPath"/>
    ///  is not <see langword="null"/>.
    /// </param>
    /// <returns>
    ///  The folder.
    /// </returns>
    public TransientTestFolder CreateFolder(string? folderPath = null, bool createFolder = true, string? subfolder = null)
    {
        TransientTestFolder folder = WithTransientTestState(new TransientTestFolder(folderPath, createFolder, subfolder));

        FileSystems.Default.DirectoryExists(folder.Path).ShouldBe(createFolder);

        return folder;
    }

    /// <summary>
    ///  Gets a uniquely named folder in the temp folder that is deleted, along with its contents, when this test
    ///  environment is disposed.
    /// </summary>
    /// <param name="createFolder">
    ///  <see langword="true"/> to create the folder; otherwise, <see langword="false"/>.
    /// </param>
    /// <returns>
    ///  The folder.
    /// </returns>
    public TransientTestFolder CreateFolder(bool createFolder)
        => CreateFolder(folderPath: null, createFolder);

    /// <summary>
    ///  Creates a folder in which lookups are case-sensitive, or skips the test if the machine cannot provide one.
    /// </summary>
    public TransientTestFolder CreateCaseSensitiveFolder()
    {
        TransientTestFolder folder = CreateFolder(createFolder: true);

        if (NativeMethods.IsWindows)
        {
            // Needs Windows 10 version 1803 or later on NTFS. The directory must be empty.
            using Process fsutil = Process.Start(new ProcessStartInfo("fsutil.exe", $"file setCaseSensitiveInfo \"{folder.Path}\" enable")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }) ?? throw new InvalidOperationException("Could not start fsutil.exe.");
            string fsutilOutput = fsutil.StandardOutput.ReadToEnd() + fsutil.StandardError.ReadToEnd();
            fsutil.WaitForExit();
            if (fsutil.ExitCode != 0)
            {
                Assert.Skip($"Cannot enable per-directory case sensitivity: {fsutilOutput}");
            }
        }
        else
        {
            string probe = Path.Combine(folder.Path, "Case.probe");
            File.WriteAllText(probe, string.Empty);
            bool caseSensitive = !File.Exists(Path.Combine(folder.Path, "cASE.PROBE"));
            File.Delete(probe);
            if (!caseSensitive)
            {
                Assert.Skip("The temporary directory is on a case-insensitive file system.");
            }
        }

        return folder;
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
    ///  Enables print-line debugging anywhere in the MSBuild code base until this test environment is disposed.
    /// </summary>
    /// <param name="writer">The writer that receives debug output.</param>
    /// <returns>
    ///  The print-line debugger.
    /// </returns>
    /// <remarks>
    ///  This also enables logging in out-of-proc nodes, but <paramref name="writer"/> isn't available there. Set a
    ///  writer in <c>OutOfProcNode</c> instead.
    /// </remarks>
    public TransientPrintLineDebugger CreatePrintLineDebugger(CommonWriterType writer)
        => WithTransientTestState(new TransientPrintLineDebugger(this, writer));

    /// <summary>
    ///  Enables print-line debugging anywhere in the MSBuild code base until this test environment is disposed,
    ///  writing to <see cref="Output"/>.
    /// </summary>
    /// <returns>
    ///  The print-line debugger.
    /// </returns>
    /// <remarks>
    ///  This doesn't work for out-of-proc nodes, because <see cref="Output"/> isn't available there.
    /// </remarks>
    public TransientPrintLineDebugger CreatePrintLineDebuggerWithTestOutputHelper()
        => CreatePrintLineDebugger((id, callsite, args) => Output.WriteLine(PrintLineDebuggerWriters.SimpleFormat(id, callsite, args)));

    /// <summary>
    ///  Gets the value an environment variable had before this test environment first changed it.
    /// </summary>
    /// <param name="variableName">The name of the environment variable.</param>
    /// <returns>
    ///  The original value, or <see langword="null"/> if the variable was unset or this test environment hasn't
    ///  changed it.
    /// </returns>
    public string? GetEnvironmentVariable(string variableName)
    {
        foreach (TransientTestState variant in _variants)
        {
            if (variant is TransientTestEnvironmentVariable variable && variable.EnvironmentVariableName == variableName)
            {
                return variable.OriginalValue;
            }
        }

        return null;
    }

    /// <summary>
    ///  Sets an environment variable until this test environment is disposed, then restores its original value.
    /// </summary>
    /// <param name="environmentVariableName">The name of the environment variable.</param>
    /// <param name="newValue">The new value, or <see langword="null"/> to unset the variable.</param>
    /// <returns>
    ///  The change.
    /// </returns>
    public TransientTestState SetEnvironmentVariable(string environmentVariableName, string? newValue)
        => WithTransientTestState(new TransientTestEnvironmentVariable(environmentVariableName, newValue));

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

    /// <summary>
    ///  Sets the current directory until this test environment is disposed, then restores the original directory.
    /// </summary>
    /// <param name="newWorkingDirectory">The new current directory.</param>
    /// <returns>
    ///  The change.
    /// </returns>
    public TransientTestState SetCurrentDirectory(string newWorkingDirectory)
        => WithTransientTestState(new TransientWorkingDirectory(newWorkingDirectory));

    /// <summary>
    ///  Registers a process to be killed, along with its child processes, when this test environment is disposed.
    /// </summary>
    /// <param name="processId">The ID of the process.</param>
    /// <returns>
    ///  The registered process.
    /// </returns>
    public TransientTestProcess WithTransientProcess(int processId)
        => WithTransientTestState(new TransientTestProcess(processId));

    /// <summary>
    ///  Enables or disables MSBuild debug logging for new processes until this test environment is disposed.
    /// </summary>
    /// <param name="state">
    ///  <see langword="true"/> to enable debug logging; <see langword="false"/> to disable it.
    /// </param>
    /// <returns>
    ///  The change.
    /// </returns>
    /// <remarks>
    ///  Use this for tests whose investigation might need MSBuild debug logs.
    /// </remarks>
    public TransientDebugEngine WithTransientDebugEngineForNewProcesses(bool state)
        => WithTransientTestState(new TransientDebugEngine(state));

    /// <summary>
    ///  Prevents MSBuild from launching the debugger on <c>ErrorUtilities</c> exceptions in DEBUG builds. Use this in
    ///  tests that assert those exceptions.
    /// </summary>
    public void DoNotLaunchDebugger()
        => SetEnvironmentVariable("MSBUILDDONOTLAUNCHDEBUGGER", "1");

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
                throw new InvalidOperationException(
                    $"Could not find the AppContext switch table field '{SwitchTableFieldName}' on this runtime.");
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

    /// <summary>
    ///  Writes test output to the console when no output helper is provided.
    /// </summary>
    private sealed class DefaultOutput : ITestOutputHelper
    {
        // Probably unreachable. Don't bother implementing it unless we hit this exception.
        public string Output => throw new InvalidOperationException();

        public void Write(string message)
            => Console.Write(message);

        public void Write(string format, params object?[] args)
            => Console.Write(format, args);

        public void WriteLine(string message)
            => Console.WriteLine(message);

        public void WriteLine(string format, params object?[] args)
            => Console.WriteLine(format, args);
    }
}

/// <summary>
///  A value that is expected not to change during a test and is asserted when the test completes.
/// </summary>
public abstract class TestInvariant
{
    /// <summary>
    ///  Asserts that the value has not changed.
    /// </summary>
    /// <param name="output">The helper that receives test output.</param>
    public abstract void AssertInvariant(ITestOutputHelper output);
}

/// <summary>
///  A change that a test makes and that is reverted when the test completes.
/// </summary>
public abstract class TransientTestState
{
    /// <summary>
    ///  Reverts the change.
    /// </summary>
    public abstract void Revert();
}

/// <summary>
///  Asserts that a string value is the same before and after a test.
/// </summary>
public class StringInvariant : TestInvariant
{
    private readonly string _name;
    private readonly Func<string?> _accessorFunc;
    private readonly string? _originalValue;

    /// <summary>
    ///  Initializes a new instance of the <see cref="StringInvariant"/> class and records the current value.
    /// </summary>
    /// <param name="name">The name of the value, used in the failure message.</param>
    /// <param name="accessorFunc">A delegate that gets the value.</param>
    public StringInvariant(string name, Func<string?> accessorFunc)
    {
        _name = name;
        _accessorFunc = accessorFunc;
        _originalValue = accessorFunc();
    }

    public override void AssertInvariant(ITestOutputHelper output)
    {
        string? currentValue = _accessorFunc();

        currentValue.ShouldBe(_originalValue, $"{_name} changed during the test.");
    }
}

/// <summary>
///  Asserts that no environment variables are added, removed, or changed during a test.
/// </summary>
public class EnvironmentInvariant : TestInvariant
{
    private readonly IDictionary _initialEnvironment = Environment.GetEnvironmentVariables();

    public override void AssertInvariant(ITestOutputHelper output)
    {
        IDictionary environment = Environment.GetEnvironmentVariables();

        AssertDictionaryInclusion(_initialEnvironment, environment, "added");
        AssertDictionaryInclusion(environment, _initialEnvironment, "removed");

        static void AssertDictionaryInclusion(IDictionary superset, IDictionary subset, string operation)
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

                // Workaround for https://github.com/dotnet/msbuild/pull/3866:
                // If the initial environment had empty keys, then MSBuild will accidentally remove them via
                // Environment.SetEnvironmentVariable.
                if (operation != "removed" || !string.IsNullOrEmpty(subset[key] as string))
                {
                    superset.Contains(key).ShouldBe(true, $"environment variable {operation}: {key}");
                    superset[key].ShouldBe(subset[key]);
                }
            }
        }

        // Skip environment variables injected by .NET profiler-based instrumentation tools (e.g. Clever Test
        // Selection, code coverage). These are set by the host process for the test runner but are not present in
        // the parent process, so they appear as "added" entries that would otherwise fail this invariant.
        static bool IsInstrumentationEnvironmentVariable(string key)
            => key.StartsWith("CORECLR_PROFILER", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("COR_PROFILER", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("CORECLR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("COR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("MicrosoftInstrumentationEngine_", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("MicrosoftCodeCoverage", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("CleverTestsSelection", StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith("CTS_", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
///  Asserts that MSBuild did not write any unexpected error files (<c>MSBuild_*.txt</c>) during a test.
/// </summary>
public class BuildFailureLogInvariant : TestInvariant
{
    private const string MSBuildLogFiles = "MSBuild_*.txt";

    private readonly string[] _originalFiles = GetMSBuildLogFiles();

    private static string[] GetMSBuildLogFiles()
    {
        List<string> files = [];

        string? debugPath = FileUtilities.TempFileDirectory;
        if (debugPath is not null)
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
        if (debugPath is not null)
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
        string[] newFiles = GetMSBuildLogFiles();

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
        newFilesCount.ShouldBe(_originalFiles.Length);
    }
}

/// <summary>
///  Asserts that a condition is <see langword="true"/> when a test completes.
/// </summary>
/// <param name="condition">The condition to assert.</param>
public class CustomConditionInvariant(Func<bool> condition) : TestInvariant
{
    public override void AssertInvariant(ITestOutputHelper output)
        => condition().ShouldBeTrue();
}

/// <summary>
///  Sets the operating system's temp path environment variables and restores them when reverted.
/// </summary>
public class TransientTempPath : TransientTestState
{
    private const string TMP = "TMP";
    private const string TMPDIR = "TMPDIR";
    private const string TEMP = "TEMP";

    private readonly bool _deleteTempDirectory;
    private readonly Dictionary<string, string?> _oldTempPaths;

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientTempPath"/> class and sets the temp path.
    /// </summary>
    /// <param name="tempPath">The new temp path. The folder is created if it does not exist.</param>
    /// <param name="deleteTempDirectory">
    ///  <see langword="true"/> to delete <paramref name="tempPath"/> when reverted; otherwise,
    ///  <see langword="false"/>.
    /// </param>
    public TransientTempPath(string tempPath, bool deleteTempDirectory)
    {
        TempPath = tempPath;
        _deleteTempDirectory = deleteTempDirectory;

        // Ensure the temp directory exists before setting it as TMPDIR.
        // This is required because Directory.CreateTempSubdirectory() expects TMPDIR to exist.
        Directory.CreateDirectory(tempPath);

        _oldTempPaths = GetTempPaths();

        foreach (string key in _oldTempPaths.Keys)
        {
            Environment.SetEnvironmentVariable(key, tempPath);
        }

        // Clear the cached temp directory so FileUtilities picks up the new TMPDIR/TMP/TEMP.
        FileUtilities.ClearTempFileDirectory();
    }

    /// <summary>
    ///  Gets the temp path.
    /// </summary>
    public string TempPath { get; }

    private static Dictionary<string, string?> GetTempPaths()
    {
        Dictionary<string, string?> tempPaths = new()
        {
            [TMP] = Environment.GetEnvironmentVariable(TMP),
            [TEMP] = Environment.GetEnvironmentVariable(TEMP),
        };

        if (NativeMethodsShared.IsUnixLike)
        {
            tempPaths[TMPDIR] = Environment.GetEnvironmentVariable(TMPDIR);
        }

        return tempPaths;
    }

    public override void Revert()
    {
        foreach (KeyValuePair<string, string?> tempPath in _oldTempPaths)
        {
            Environment.SetEnvironmentVariable(tempPath.Key, tempPath.Value);
        }

        // Clear the cached temp directory so FileUtilities picks up the restored TMPDIR/TMP/TEMP.
        FileUtilities.ClearTempFileDirectory();

        if (_deleteTempDirectory)
        {
            FileUtilities.DeleteDirectoryNoThrow(TempPath, recursive: true);
        }
    }
}

/// <summary>
///  A process that is killed, along with its child processes, when reverted.
/// </summary>
/// <param name="processId">The ID of the process, or a negative value to do nothing.</param>
public class TransientTestProcess(int processId) : TransientTestState
{
    public override void Revert()
    {
        if (processId > -1)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                process.KillTree(1000);
            }
            catch
            {
                // Ignore if the process is already dead.
            }
        }
    }
}

/// <summary>
///  Enables or disables MSBuild debug logging for new processes and restores the previous setting when reverted.
/// </summary>
public class TransientDebugEngine : TransientTestState
{
    private readonly string? _previousDebugEngineEnv;
    private readonly string? _previousDebugPath;

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientDebugEngine"/> class and applies the setting.
    /// </summary>
    /// <param name="enabled">
    ///  <see langword="true"/> to enable debug logging; <see langword="false"/> to disable it.
    /// </param>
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

/// <summary>
///  A file that is deleted when reverted.
/// </summary>
public class TransientTestFile : TransientTestState
{
    private readonly bool _expectedAsOutput;

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientTestFile"/> class with a unique name in the temp folder.
    /// </summary>
    /// <param name="extension">The extension of the file.</param>
    /// <param name="createFile"><see langword="true"/> to create an empty file; otherwise, <see langword="false"/>.</param>
    /// <param name="expectedAsOutput">
    ///  <see langword="true"/> to assert that the file exists when reverted; otherwise, <see langword="false"/>.
    /// </param>
    public TransientTestFile(string extension, bool createFile, bool expectedAsOutput)
    {
        _expectedAsOutput = expectedAsOutput;
        Path = FileUtilities.GetTemporaryFile(null, null, extension, createFile);
    }

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientTestFile"/> class with a unique name in a folder.
    /// </summary>
    /// <param name="rootPath">The path of the folder that contains the file.</param>
    /// <param name="extension">The extension of the file.</param>
    /// <param name="createFile"><see langword="true"/> to create an empty file; otherwise, <see langword="false"/>.</param>
    /// <param name="expectedAsOutput">
    ///  <see langword="true"/> to assert that the file exists when reverted; otherwise, <see langword="false"/>.
    /// </param>
    public TransientTestFile(string rootPath, string extension, bool createFile, bool expectedAsOutput)
    {
        _expectedAsOutput = expectedAsOutput;
        Path = FileUtilities.GetTemporaryFile(rootPath, null, extension, createFile);
    }

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientTestFile"/> class and writes the file.
    /// </summary>
    /// <param name="rootPath">The path of the folder that contains the file.</param>
    /// <param name="fileName">The name of the file.</param>
    /// <param name="contents">The contents of the file.</param>
    public TransientTestFile(string rootPath, string fileName, string? contents = null)
    {
        Path = System.IO.Path.Combine(rootPath, fileName);

        File.WriteAllText(Path, contents ?? string.Empty);
    }

    /// <summary>
    ///  Gets the full path of the file.
    /// </summary>
    public string Path { get; }

    public override void Revert()
    {
        try
        {
            if (_expectedAsOutput)
            {
                FileSystems.Default.FileExists(Path).ShouldBeTrue($"A file expected as an output does not exist: {Path}");
            }
        }
        finally
        {
            FileUtilities.DeleteNoThrow(Path);
        }
    }

    /// <summary>
    ///  Deletes the file.
    /// </summary>
    public void Delete()
        => File.Delete(Path);
}

/// <summary>
///  A folder that is deleted, along with its contents, when reverted.
/// </summary>
public class TransientTestFolder : TransientTestState
{
    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientTestFolder"/> class.
    /// </summary>
    /// <param name="folderPath">
    ///  The path of the folder. If <see langword="null"/>, a uniquely named folder in the temp folder is used.
    /// </param>
    /// <param name="createFolder">
    ///  <see langword="true"/> to create the folder; otherwise, <see langword="false"/>.
    /// </param>
    /// <param name="subfolder">
    ///  The name of a subfolder to use within a uniquely named temp folder. Ignored when <paramref name="folderPath"/>
    ///  is not <see langword="null"/>.
    /// </param>
    public TransientTestFolder(string? folderPath = null, bool createFolder = true, string? subfolder = null)
    {
        Path = folderPath ?? FileUtilities.GetTemporaryDirectory(createFolder, subfolder);

        if (createFolder)
        {
            Directory.CreateDirectory(Path);
        }
    }

    /// <summary>
    ///  Gets the full path of the folder.
    /// </summary>
    public string Path { get; }

    /// <summary>
    ///  Creates a subfolder. The subfolder is deleted when this folder is deleted.
    /// </summary>
    /// <param name="directoryName">The name or relative path of the subfolder.</param>
    /// <returns>
    ///  The subfolder.
    /// </returns>
    public TransientTestFolder CreateDirectory(string directoryName)
        => new(System.IO.Path.Combine(Path, directoryName));

    /// <summary>
    ///  Creates a file in this folder. The file is deleted when this folder is deleted.
    /// </summary>
    /// <param name="fileName">The name of the file.</param>
    /// <param name="contents">The contents of the file.</param>
    /// <returns>
    ///  The file.
    /// </returns>
    public TransientTestFile CreateFile(string fileName, string? contents = null)
        => new(Path, fileName, contents);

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

/// <summary>
///  Sets an environment variable and restores its original value when reverted.
/// </summary>
public class TransientTestEnvironmentVariable : TransientTestState
{
    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientTestEnvironmentVariable"/> class and sets the variable.
    /// </summary>
    /// <param name="environmentVariableName">The name of the environment variable.</param>
    /// <param name="newValue">The new value, or <see langword="null"/> to unset the variable.</param>
    public TransientTestEnvironmentVariable(string environmentVariableName, string? newValue)
    {
        EnvironmentVariableName = environmentVariableName;
        OriginalValue = Environment.GetEnvironmentVariable(environmentVariableName);

        Environment.SetEnvironmentVariable(environmentVariableName, newValue);
    }

    /// <summary>
    ///  Gets the name of the environment variable.
    /// </summary>
    public string EnvironmentVariableName { get; }

    /// <summary>
    ///  Gets the value the environment variable had before it was set, or <see langword="null"/> if it was unset.
    /// </summary>
    public string? OriginalValue { get; }

    public override void Revert()
        => Environment.SetEnvironmentVariable(EnvironmentVariableName, OriginalValue);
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

/// <summary>
///  Sets the current directory and restores the original directory when reverted.
/// </summary>
public class TransientWorkingDirectory : TransientTestState
{
    private readonly string _originalValue;

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientWorkingDirectory"/> class and sets the current directory.
    /// </summary>
    /// <param name="newWorkingDirectory">The new current directory.</param>
    public TransientWorkingDirectory(string newWorkingDirectory)
    {
        _originalValue = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(newWorkingDirectory);
    }

    public override void Revert()
        => Directory.SetCurrentDirectory(_originalValue);
}

/// <summary>
///  A zip archive that is deleted when reverted.
/// </summary>
public class TransientZipArchive : TransientTestState
{
    private TransientZipArchive(string path)
        => Path = path;

    /// <summary>
    ///  Gets the full path of the zip archive.
    /// </summary>
    public string Path { get; }

    /// <summary>
    ///  Creates a zip archive from the contents of a folder.
    /// </summary>
    /// <param name="source">The folder to compress.</param>
    /// <param name="destination">The folder to write the zip archive to. It is created if it does not exist.</param>
    /// <param name="filename">The file name of the zip archive.</param>
    /// <returns>
    ///  The zip archive.
    /// </returns>
    public static TransientZipArchive Create(TransientTestFolder source, TransientTestFolder destination, string filename = "test.zip")
    {
        Directory.CreateDirectory(destination.Path);

        string path = System.IO.Path.Combine(destination.Path, filename);

        ZipFile.CreateFromDirectory(source.Path, path);

        return new TransientZipArchive(path);
    }

    public override void Revert()
        => FileUtilities.DeleteNoThrow(Path);
}

/// <summary>
///  Enables print-line debugging and disables it when reverted.
/// </summary>
public class TransientPrintLineDebugger : TransientTestState
{
    private readonly PrintLineDebugger _printLineDebugger;

    /// <summary>
    ///  Initializes a new instance of the <see cref="TransientPrintLineDebugger"/> class and enables print-line
    ///  debugging.
    /// </summary>
    /// <param name="environment">The test environment. This parameter is not used.</param>
    /// <param name="writer">The writer that receives debug output.</param>
    public TransientPrintLineDebugger(TestEnvironment environment, CommonWriterType writer)
        => _printLineDebugger = PrintLineDebugger.Create(writer);

    public override void Revert()
        => _printLineDebugger.Dispose();
}
