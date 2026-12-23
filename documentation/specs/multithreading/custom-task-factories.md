# Custom task factories in multithreaded MSBuild

Custom `ITaskFactory` (including `ITaskFactory2` and `ITaskFactory3`) implementations are not supported in multithreaded (`-mt`) mode. When a build invokes a task registered with a custom `TaskFactory`, MSBuild fails with error `MSB4291` before instantiating or initializing the factory. This applies even if the task type produced by the factory is annotated with `[MSBuildMultiThreadableTask]`, because the factory itself runs in-process without a thread-safety or `TaskEnvironment` contract and without out-of-process TaskHost isolation.

If a later `<UsingTask>` registers the same task name with a supported factory, MSBuild still reports `MSB4291` for the custom factory. It does not try the later registration, because that would require initializing the custom factory. A custom factory that is registered under a short name is skipped when the build invokes a fully qualified task name.

## Supported built-in task factories

* **`AssemblyTaskFactory`** (default when `<UsingTask>` omits `TaskFactory`) and **`TaskHostFactory`** — supported; tasks run in-process if marked multithreadable, or out-of-process in TaskHost otherwise.
* **`RoslynCodeTaskFactory`** — supported; inline tasks run out-of-process in TaskHost unless a `<Code Type="Class">` task opts into in-process execution with `[MSBuildMultiThreadableTask]`.
* **`CodeTaskFactory`** and **`XamlTaskFactory`** (.NET Framework MSBuild only) — supported; tasks run out-of-process in TaskHost.

## Options to resolve `MSB4291`

1. **Disable multithreaded mode for the repository or project directory (recommended workaround):** Add `-mt:false` to a `Directory.Build.rsp` file in the repository root or project directory. This keeps the opt-out alongside your source so every local and CI build uses it, and you can remove it once the custom task factory is no longer used. Note that an explicit `-mt` command-line switch, `-noAutoResponse`, or `MSBUILDFORCEMULTITHREADED=1` takes precedence over `Directory.Build.rsp`.
2. **Disable multithreaded mode for a single build:** Pass `-mt:false` (or `-multithreaded:false`) on the command line (for example, `dotnet build -mt:false` or `msbuild -mt:false`).
3. **Replace the custom task factory (long-term fix):** Rewrite the custom `ITaskFactory` as a regular compiled task using the default `AssemblyTaskFactory`, or as an inline task using `RoslynCodeTaskFactory`. Regular compiled tasks work in `-mt` mode automatically (out-of-process in TaskHost by default, or in-process once migrated to [multithreadable tasks](thread-safe-tasks.md)).
