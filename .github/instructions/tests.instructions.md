---
applyTo: "src/*.Tests/**/*.cs,src/*.UnitTests/**/*.cs"
---

# Testing Instructions

Use xUnit with Shouldly assertions. Use Shouldly assertions for all assertions in modified code, even if the file is predominantly using xUnit assertions.

## Capturing Output

Inject xUnit's `ITestOutputHelper` via the test class constructor and store it as `_output`. Pass it to `TestEnvironment.Create(_output)` so that test infrastructure output is captured. Use `_output.WriteLine(...)` instead of `Console.WriteLine` for diagnostic output in tests.

## Use `TestEnvironment` for Test Setup and Cleanup

Use `TestEnvironment` (`Microsoft.Build.UnitTests.TestEnvironment`) to manage test state. Create with `using TestEnvironment env = TestEnvironment.Create(output);` — prefer a `using` declaration (no braces/indentation). `TestEnvironment` automatically reverts all registered state on dispose. Don't write manual `try`/`finally` blocks to restore state.

`TestEnvironment` can manage environment variables, AppContext switches, registry keys, temporary files and folders, the working directory, the system temp path, `ProjectCollection` lifetimes, test project scaffolding (`TransientTestProjectWithFiles`), process lifetimes, and test invariants.

Create test files and folders through `TestEnvironment`, not raw `System.IO` calls. Use `env.CreateFolder(createFolder: true)` for folders and `folder.CreateFile("name.txt", "contents")` or `env.CreateFile(folder, "name.txt", "contents")` for files; use the returned `.Path`. Don't write `File.WriteAllText(Path.Combine(folder.Path, ...))`, `Directory.CreateDirectory`, or `Path.GetTempPath()` for new test files. Many existing tests still use those patterns; don't copy them into new tests.

```csharp
using TestEnvironment env = TestEnvironment.Create(_output);
TransientTestFolder folder = env.CreateFolder(createFolder: true);
TransientTestFile file = folder.CreateFile("data.txt", "content");
```

### AppContext Switches

Use `env.SetAppContextSwitch(name, value)` to turn an AppContext switch on or off for a test, and `env.ClearAppContextSwitch(name)` to test behavior when the switch isn't set at all. `TestEnvironment` restores the switch's original state on dispose, including removing it if it wasn't set before. Don't call `AppContext.SetSwitch` directly in tests; it can't be undone, so the value leaks into later tests in the same process.

```csharp
using TestEnvironment env = TestEnvironment.Create(_output);
env.SetAppContextSwitch("Microsoft.Build.EnableAllPropertyFunctions", true);
```

### Registry Keys

Use `env.CreateRegistryKey()` for tests that need to read or write the Windows registry. It creates a key with a unique name under `HKEY_CURRENT_USER` and deletes it, with all subkeys and values, on dispose. Write values through the returned `TransientTestRegistryKey.Key`, and use `Name` (full path starting with `HKEY_CURRENT_USER`) or `SubKeyPath` (path relative to `HKEY_CURRENT_USER`) to point the code under test at it. Don't create keys at fixed paths such as `Software\Microsoft\MSBuild_test`; the .NET and .NET Framework test runs execute at the same time and will create and delete each other's keys. Mark these tests `[WindowsOnlyFact]` and `[SupportedOSPlatform("windows")]`.

```csharp
using TestEnvironment env = TestEnvironment.Create(_output);
TransientTestRegistryKey registryKey = env.CreateRegistryKey();
registryKey.Key.SetValue("Value", "String", RegistryValueKind.String);
string result = expander.ExpandIntoStringLeaveEscaped($"$(Registry:{registryKey.Name}@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
```

Exception: `ResolveAssemblyReference` tests that use `AssemblyFoldersEx` search paths can't use `CreateRegistryKey`, because the RAR test fixture mocks registry lookups only for fixed key paths.

## Writing Project XML in Tests

Prefer multiline raw string literals (`"""`) with natural indentation for inline MSBuild XML. Use the `.Cleanup()` extension method (from `Microsoft.Build.UnitTests.ObjectModelHelpers`) to replace `msbuildnamespace` and `msbuilddefaulttoolsversion` placeholders with real values. In raw strings, use normal double-quotes for XML attributes. Fall back to `@""` with backtick-to-quote replacement via `.Cleanup()` only when raw strings are not workable.
```csharp
string project = """
    <Project>
        <Target Name="Build"><Message Text="Hello" /></Target>
    </Project>
    """.Cleanup();
```

Do not specify `xmlns` in test XML snippets unless it is important to the functionality of the test.

## Build and Task Testing Helpers

Use `MockLogger` (`Microsoft.Build.UnitTests.MockLogger`) to capture and assert build output. It provides `AssertLogContains`, `AssertLogDoesntContain`, `AssertNoErrors`, `AssertNoWarnings`, and typed event collections (`Errors`, `Warnings`, `TargetStartedEvents`, etc.). Do not assume the test locale will be English--assert on invariant substrings or explicit localized resources, not full English strings. Tests that invoke builds via `ProjectCollection` or `BuildManager` must always attach a `MockLogger(_output)` so that build errors and warnings appear in the .trx test output for CI diagnostics.

Use `MockEngine` (`Microsoft.Build.UnitTests.MockEngine`) as an `IBuildEngine` implementation for testing individual tasks in isolation without a full build.

Use `ObjectModelHelpers.BuildProjectExpectSuccess`/`BuildProjectExpectFailure` (`Microsoft.Build.UnitTests.ObjectModelHelpers`) for quick in-memory builds that return a `MockLogger`. Use `ProjectFromString` (`Microsoft.Build.UnitTests.ProjectFromString`) — disposable, use with a `using` declaration — to create `Project` instances from XML for object model inspection.

## Platform-Conditional Tests

Use existing custom attributes for platform-specific tests instead of runtime `if` checks that silently skip assertions. Available attributes include `WindowsOnlyFact`, `WindowsFullFrameworkOnlyFact`, `UnixOnlyFact`, `RequiresSymbolicLinksFactAttribute`, `LongPathSupportDisabledFactAttribute`, and `SkipOnPlatform`. Use `ConditionalFact(nameof(ConditionMethod))` for custom conditions.

In Unix tests that expand a wildcard which enumerates a drive root, call `Helpers.SuppressRootDirectoryEnumeration(env)` first; otherwise the test walks the real `/` and can exhaust memory on Linux CI agents. See `src/Build.OM.UnitTests/Definition/ProjectItem_Tests.cs` and `src/Tasks.UnitTests/CreateItem_Tests.cs`.

## Assembly Fixtures and Collections

Test assemblies use assembly fixtures (for example, `Microsoft.Build.UnitTests.MSBuildTestAssemblyFixture` and `Microsoft.Build.UnitTests.MSBuildTestEnvironmentFixture`). Avoid duplicating global setup in individual tests.

## Data-Driven and Async Tests

Prefer a focused regression that directly proves the requested behavior over a Boolean matrix covering unrelated modes or languages. Do not retest behavior owned by external frameworks, and keep process-test matrices to the minimum needed because each case adds runtime and resource-exhaustion flake risk. For task-routing tests, compare the task's PID with a known in-process assembly task. Avoid duplicating existing end-to-end routing coverage.

Use `[Theory]` with `[InlineData]` for simple inputs. Use `[MemberData]` or `TheoryData<T>` for complex objects (returning `IEnumerable<object[]>`). If the data type is custom, implement `IXunitSerializable`.

```csharp
[Theory]
[InlineData("input1", "expected1")]
public void TestLogic(string input, string expected) { ... }
```

For async tests, always return `async Task` (never `async void`) and `await` asynchronous operations.
```csharp
[Fact]
public async Task AsyncOperation_Works() {
    await service.DoWorkAsync();
}
```

## Test Resources

Resolve test data files via `AppContext.BaseDirectory` (for example, `Path.Combine(AppContext.BaseDirectory, "TestResources", "file.bin")`) so paths work across runners.

## Assertion Helpers

Use `Shouldly` extensions for `BuildResult`: `result.ShouldHaveSucceeded()` or `result.ShouldHaveFailed()`.
Use `ObjectModelHelpers.AssertItemsMatch` (`Microsoft.Build.UnitTests.ObjectModelHelpers`) to validate items and metadata using a compact string format:
```csharp
ObjectModelHelpers.AssertItemsMatch(
    "Item1 : Meta=Val; Item2", 
    project.GetItems("MyItem"));
```

Use `ObjectModelHelpers.AssertSingleItem`, `AssertItems`, and `AssertItemHasMetadata` for item/property assertions, and `NormalizeSlashes` for cross-platform path comparisons. Never hardcode `\` as a path separator in item/metadata values within test XML (it is not a valid separator on Unix); build such paths with `Path.Combine` instead.
