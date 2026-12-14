# Contributing Tasks

MSBuild tasks are units of executable code used to perform atomic build operations.  There are many tasks already in MSBuild but there is always a need for more.  We encourage you to contribute useful tasks directory to MSBuild.

## Getting Started
Please [open an issue](https://github.com/dotnet/msbuild/issues/new) to propose a new task.  This gives the community a chance to provide feedback and make suggestions.  Once there is consensus that the task is needed and the below requirements are met, fork the repository and begin development.

## Requirements
The following requirements are in place for contributed tasks:

1. The task must not introduce the need to ship any third-party assemblies.
2. The task should work on .NET Framework and .NET Core if possible.  It can be confusing to users if a task only works on certain platforms.
3. The task must have unit tests in place to prevent regressions.
4. New tasks must implement `IMultiThreadableTask`, declare `[MSBuildMultiThreadableTask]`,
   and follow the [thread-safe task guidelines](../specs/multithreading/thread-safe-tasks.md).

## Developing a new Task
Review the existing documentation on [Task Writing](https://learn.microsoft.com/visualstudio/msbuild/task-writing) to learn about the fundamentals.  You can also looking at existing tasks in the [Microsoft.Build.Tasks.Core assembly](https://github.com/dotnet/msbuild/tree/main/src/Tasks) for a great starting point.

Tasks are generally simple and should not require much effort to develop.  If you find a task becoming very complicated, consider breaking it up into smaller tasks which can be run together in a target.

### Multithreaded task analysis

Analyzers help identify potential violations of the thread-safety requirements above.
The Tasks project enables the in-repository `Microsoft.Build.TaskAuthoring.Analyzer` by default.
Review its diagnostics when migrating tasks, including warnings about transitive helper calls.
The analyzer cannot prove that every helper is safe: audit shared state and path consumers against
the [thread-safe task guidance](../specs/multithreading/thread-safe-tasks.md) and
[API analysis reference](../specs/multithreading/thread-safe-tasks-api-analysis.md).
Add task-specific tests with a project directory different from the process working directory,
and verify generated files and output parameters rather than only the task's return value.

## Developing unit tests
Contributed tasks must have unit tests in place to prove they work and to prevent regressions caused by other code changes.  There are a lot of examples in the [Microsoft.Build.Tasks.UnitTests](https://github.com/dotnet/msbuild/tree/main/src/Tasks.UnitTests) project.  Please provide a reasonable amount of test coverage so ensure the quality of the product.

## Documentation
You can document the new task in the [visualstudio-docs](https://github.com/MicrosoftDocs/visualstudio-docs/tree/main/docs/msbuild) repository.  This helps users discover the new functionality.  The easiest way is to copy the documentation page for an existing task as a template.

For repeated XML documentation, put the shared content in a separate `.xml` file and reference it with `<include file="..." path="..." />`.
The `file` path is relative to the C# source file. The `path` attribute is an XPath that selects the documentation element.
For example, `TarDirectory` and `Untar` share remarks with `<include file="TaskDocumentation.xml" path="doc/TarTaskRuntime/remarks" />`.
Add the shared file to the project as a `CustomAdditionalCompileInputs` item. The compiler reads the file directly, so without this item, a change to only the shared file does not update the generated documentation in an incremental build.

## Ship schedule
MSBuild ships regularly with Visual Studio.  It also is updated in Preview releases.  Once your contribution is merged, expect it to be available in the next release.


