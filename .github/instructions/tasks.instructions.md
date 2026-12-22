---
applyTo: "src/Tasks/**/*.cs"
---

# Built-in Tasks Instructions

Built-in tasks ship with MSBuild and cannot be independently versioned.

## Backwards Compatibility

* Gate behavioral changes behind a [ChangeWave](../../documentation/wiki/ChangeWaves.md).
* Never remove or rename `[Output]` properties — downstream targets depend on them by name.
* Adding new `[Required]` properties is a breaking change for existing `UsingTask` declarations.
* New optional parameters must default to preserving existing behavior.

## Task Authoring Patterns

* Extend `Task` or `ToolTask`. Use `TaskLoggingHelper` for logging, not `Console.WriteLine`.
* Validate inputs early in `Execute()` — fail fast with `Log.LogError` using MSBxxxx codes.
* `[Output]` properties must be set before returning `true`.
* All user-facing strings go in `.resx` files; use `ResourceUtilities.FormatResourceStringStripCodeAndKeyword` for formatting.
* Share repeated XML documentation through `<include file="..." path="..." />` rather than copying text. See `src/Tasks/TaskDocumentation.xml` and its use in `TarDirectory.cs` and `Untar.cs`. Add the shared file as a `CustomAdditionalCompileInputs` item so that `CoreCompile` runs again when the file changes.

## ResolveAssemblyReference (RAR)

* Most complex built-in task — changes require extensive testing across framework targeting scenarios.
* RAR performance is critical — it runs for every project and can dominate build time.
* See [RAR docs](../../documentation/wiki/ResolveAssemblyReference.md) and [core scenarios](../../documentation/specs/rar-core-scenarios.md).

## Path Handling

* Use `FileUtilities` helpers — do not roll custom path manipulation.
* Support UNC paths, long paths (> 260 chars), and cross-platform separators.
* The `Microsoft.IO.Redist` package is referenced and backports .NET Core file APIs to .NET Framework. Check `Microsoft.IO.File`, `Microsoft.IO.Path`, `Microsoft.IO.Directory` for better overloads before writing workarounds (e.g., `Microsoft.IO.File.Move(src, dst, overwrite: true)` eliminates TOCTOU patterns around `File.Move` + `File.Replace`).

## Multithreaded Task Migration

* All built-in tasks implement `IMultiThreadableTask` with a default `TaskEnvironment` backed by `MultiProcessTaskEnvironmentDriver.Instance`.
* Shared static state is a concurrency hazard in multi-process builds.

## Related Documentation

* [Contributing Tasks](../../documentation/wiki/Contributing-Tasks.md)
* [Tasks](../../documentation/wiki/Tasks.md)
* [Task Isolation](../../documentation/specs/task-isolation-and-dependencies.md)
