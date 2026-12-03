# Multithreaded MSBuild

This is a description of changes that will enable MSBuild to run multiple projects concurrently within the same process, rather than spawning separate processes for each node. This will allow better resource utilization and potentially faster builds, as fewer processes will need to be created, reducing .NET runtime overhead and inter-process communication--but it's nontrivial to implement without breaking existing builds, which we must not do.

## Known incompatibilities

### Custom task factories

Custom `ITaskFactory` (including `ITaskFactory2` and `ITaskFactory3`) implementations are not supported in multithreaded (`-mt`) mode. When a build invokes a task registered with a custom `TaskFactory`, MSBuild fails with error `MSB4291` before instantiating or initializing the factory. This applies even if the task type produced by the factory is annotated with `[MSBuildMultiThreadableTask]`, because the factory itself runs in-process without a thread-safety or `TaskEnvironment` contract and without out-of-process TaskHost isolation.

Built-in task factories supported in multithreaded mode:

* **`AssemblyTaskFactory`** (default when `<UsingTask>` omits `TaskFactory`) and **`TaskHostFactory`** — supported; tasks run in-process if marked multithreadable, or out-of-process in TaskHost otherwise.
* **`RoslynCodeTaskFactory`** — supported; inline tasks run out-of-process in TaskHost unless a `<Code Type="Class">` task opts into in-process execution with `[MSBuildMultiThreadableTask]`.
* **`CodeTaskFactory`** and **`XamlTaskFactory`** (.NET Framework MSBuild only) — supported; tasks run out-of-process in TaskHost.

#### Options to resolve `MSB4291`

1. **Disable multithreaded mode for the repository or project directory (recommended workaround):** Add `-mt:false` to a `Directory.Build.rsp` file in the repository root or project directory. This keeps the opt-out alongside your source so every local and CI build uses it, and you can remove it once the custom task factory is no longer used. Note that an explicit `-mt` command-line switch, `-noAutoResponse`, or `MSBUILDFORCEMULTITHREADED=1` takes precedence over `Directory.Build.rsp`.
2. **Disable multithreaded mode for a single build:** Pass `-mt:false` (or `-multithreaded:false`) on the command line (for example, `dotnet build -mt:false` or `msbuild -mt:false`).
3. **Replace the custom task factory (long-term fix):** Rewrite the custom `ITaskFactory` as a regular compiled task using the default `AssemblyTaskFactory`, or as an inline task using `RoslynCodeTaskFactory`. Regular compiled tasks work in `-mt` mode automatically (out-of-process in TaskHost by default, or in-process once migrated to [multithreadable tasks](thread-safe-tasks.md)).

### File-access reporting

Because `/reportfileaccesses` requires detoured out-of-proc worker processes and attributes accesses to the single project executing on each node, it cannot be combined with multithreaded mode.

## Current state

Currently, MSBuild supports parallel builds (a critical feature for a build system) by spawning worker processes. This made adoption easier because it didn't impose any requirements on tasks: they continue to own the whole process while they are executing, just like they did when the build was single-threaded and running one task at a time. But it's a pretty strange design decision in the modern age, where we assume things are multithreaded and async.

There are several components of MSBuild that are relevant to parallel builds. In the following sections we'll describe how they interact in the current implementation, and how we will change them to support multithreading.

* The **scheduler** decides what projects to build (and where, if there are options). It deduplicates requests for the same project, ensuring that
* **Projects** maintain mutable state, especially Properties and Items. Distinct projects can be built concurrently, and the scheduler ensures that requests for the same project are deduplicated, so that only one instance of a project is built. In MSBuild terminology, and the rest of this document, a Project is the combination of the project file contents + a particular bundle of global properties - this means that the same 'physical' Project may actually be part of many different Projects from the perspective of the scheduler.
* Projects are assigned to **nodes** (worker processes) that execute the build. Once a project is assigned to a node, it is not moved to another node.
* **Targets** are the unit of execution within a project. A target is an ordered list of tasks. Within a project, targets run sequentially, but different targets in different projects can run concurrently.
* **Tasks** are executed in targets in projects.

### Single-proc builds

In the oldest MSBuild mode of operation, there is a single process that executes the build. When a project is started, the engine `cd`s into the project directory and begins executing. If the process environment or current working directory is mutated during the project, it is saved when the project yields (either because it's waiting on results from another project or because it has finished executing). When the project is resumed, the environment is restored to the saved state. Tasks are instantiated and executed in the same process, so they can access the environment and current working directory.

> [!NOTE]
> In the following diagrams, assume that Project1 and Project2 are eligible to run concurrently, and that Project1 has a project reference to Project2, but each diagram may highlight only a portion of the full process.

```mermaid
sequenceDiagram

box The Process
    participant Scheduler
    participant Project1
    participant Project2
    participant Tasks
end

Scheduler ->> Project1: start
activate Project1
Project1 ->> Tasks: Run Task X
activate Tasks
Tasks ->> Project1: Task X state mutations
deactivate Tasks
Project1 ->> Scheduler: Build Project2
deactivate Project1
Scheduler ->> Project2: start
activate Project2
Project2 ->> Tasks: Run Task Y
activate Tasks
Tasks ->> Project2: Task Y state mutations
deactivate Tasks
Project2 ->> Scheduler: results
deactivate Project2
Scheduler ->> Project1: Project2 outputs
activate Project1
Project1 ->> Tasks: Run Task Z
activate Tasks
Tasks ->> Project1: Task Z state mutations
deactivate Tasks
Project1 ->> Scheduler: results
deactivate Project1
```

### Out-of-proc task execution

Even in single-proc mode, MSBuild supports out-of-proc task execution. This is done by spawning a new TaskHost process to execute the task, which allows the task to run in isolation from the main build process. MSBuild handles passing the necessary information to the TaskHost process, such as the current environment, working directory, and explicit inputs. The TaskHost process can then execute and return results back to the main build process.

```mermaid
sequenceDiagram

box Entry Process
    participant Scheduler
    participant Project1
end

Scheduler ->> Project1: start
activate Project1
create participant TaskHost
Project1 -->> TaskHost: Run Task X
destroy TaskHost
TaskHost -->> Project1: Task X state mutations
Project1 ->> Scheduler: results
deactivate Project1
```

### Multi-proc builds

In multi-proc builds, the scheduler assigns projects to multiple worker processes (nodes). There is one in-process node running in the entry process, and multiple out-of-process nodes running in separate worker processes, with one node per worker process. Each node is responsible for executing the projects assigned to it. The scheduler manages the creation of the nodes, distribution of projects, and ensures that dependencies are respected. When a project is assigned to a node, it is not moved to another node, which means that the state of the project is maintained within that node.

(This diagram is simplified: the scheduler will not create a new node for every project, so in a two-project build, the scheduler will assign both projects to the same node.)

```mermaid
sequenceDiagram

box Entry Process
    participant Scheduler
    participant Project1
    participant Tasks
end

box Worker Process (Node 2)
    participant Project2
    participant Tasks2 as Tasks
end

Scheduler ->> Project1: start
activate Project1
Project1 ->> Tasks: Run Task X
activate Tasks
Tasks ->> Project1: Task X state mutations
deactivate Tasks
Project1 ->> Scheduler: Build Project2
deactivate Project1
Scheduler -->> Project2: start
activate Project2
Project2 ->> Tasks2: Run Task Y
activate Tasks2
Tasks2 ->> Project2: Task Y state mutations
deactivate Tasks2
Project2 -->> Scheduler: results
deactivate Project2
Scheduler ->> Project1: Project2 outputs
activate Project1
Project1 ->> Tasks: Run Task Z
activate Tasks
Tasks ->> Project1: Task Z state mutations
deactivate Tasks
Project1 ->> Scheduler: results
deactivate Project1
```

A task that needs to run out of process can spawn a new TaskHost process, as in a single-proc build, with potentially many TaskHost processes running concurrently.


## Adding Multithreading to MSBuild

The goal of multithreading MSBuild is to allow execution of multiple projects concurrently and in parallel within the same process, rather than spawning separate processes for each node. This would enable better resource utilization and potentially faster builds, as fewer processes would need to be created, reducing .NET runtime overhead and inter-process communication as well as increasing the efficacy of task-level caching.

But tasks are not currently designed to operate in a multithreaded environment. They assume that they own the whole process while they are executing, and they mutate the process state (environment, working directory, etc.). To make MSBuild multithreaded while maintaining task compatibility, we need to consider what parts of the build process (both MSBuild engine state like "what projects are currently executing" and "what is the state of properties and items" and task execution) can be moved to a multithreaded model without breaking existing tasks, as well as allowing new tasks to opt into multithreading.

The scheduler is already capable of juggling multiple projects, and there's already an abstraction layer for "where a project runs" (`INodeProvider`). To support multithreading, we will introduce a new type of node, called a "**thread node**", which represents a thread within either an in-process or out-of-process node. This will allow us to run multiple projects in parallel within the same process.

The scheduler should  be responsible for creating the appropriate combination of nodes (in-proc, out-of-proc, and thread nodes) based on the execution mode (multi-proc or multithreaded, CLI or Visual Studio scenarios). It will then coordinate projects execution through the node abstraction. Below is the diagram for cli multi-threaded mode creating all the thread nodes in the entry process for simplicity--in final production these will be in an [MSBuild Server process](#msbuild-server-integration).

In the current implementation, enabling multithreaded mode implies that all worker nodes are in-proc. Out-of-proc worker-node topologies for multithreaded execution remain future work.

```mermaid
sequenceDiagram

box Entry Process
    participant Scheduler
    participant Thread1_Project1 as Project1 (Thread Node 1)
    participant Thread1_Tasks as Tasks (Thread Node 1)
    participant Thread2_Project2 as Project2 (Thread Node 2)
    participant Thread2_Tasks as Tasks (Thread Node 2)
end

Scheduler ->> Thread1_Project1: start
activate Thread1_Project1
Thread1_Project1 ->> Thread1_Tasks: Run Task X
activate Thread1_Tasks
Thread1_Tasks ->> Thread1_Project1: Task X state mutations
deactivate Thread1_Tasks
Thread1_Project1 ->> Scheduler: Build Project2
deactivate Thread1_Project1
Scheduler -->> Thread2_Project2: start
activate Thread2_Project2
Thread2_Project2 ->> Thread2_Tasks: Run Task Y
activate Thread2_Tasks
Thread2_Tasks ->> Thread2_Project2: Task Y state mutations
deactivate Thread2_Tasks
Thread2_Project2 -->> Scheduler: results
deactivate Thread2_Project2
Scheduler ->> Thread1_Project1: Project2 outputs
activate Thread1_Project1
Thread1_Project1 ->> Thread1_Tasks: Run Task Z
activate Thread1_Tasks
Thread1_Tasks ->> Thread1_Project1: Task Z state mutations
deactivate Thread1_Tasks
Thread1_Project1 ->> Scheduler: results
deactivate Thread1_Project1
```

Within a thread node, we can track the state of the projects assigned to the node. Since projects are independent from each other that should generally already be thread-safe.

This leaves us with tasks. Tasks will need to be modified to support multithreading (see [Thread-safe tasks](#thread-safe-tasks)), but we need a way to maintain compatibility with existing tasks that do not implement the new interface, so they can still run in a process they "own" while allowing new tasks to take advantage of multithreading. This will be important while migrating first-party tasks to the new interface (especially while honing the interface definition) and for third-party custom and inline tasks that may not be actively maintained.

For most tasks, an engine-level decision to push the tasks to a TaskHost process will maintain compatibility: the process will only run one task at a time, so the task will still "own" the process. When a task is pushed out of process this way, we will need to be careful to capture and preserve any global-process-state mutations that the task makes, so that they can be communicated back to the main MSBuild process and available to subsequent tasks in the same project.

Some tasks or sets of tasks will break if they are run in short-lived processes, because they expect to be able to mutate process state including things like static fields in shared classes.

## Sidecar TaskHosts

One feature addition that will support multithreading MSBuild is the ability to run tasks in sidecar TaskHost processes. With this feature tasks may be executed in separate sidecar TaskHost processes, which are long-lived and dedicated to a specific project-execution node, as opposed to the current implementation of short-lived TaskHost processes that are spawned for each task execution.

Sidecar TaskHosts will reduce the overhead of pushing task execution out of process, as the process will already be running, ready to execute tasks, and have an established IPC connection to the main MSBuild process.

```mermaid
sequenceDiagram

box Entry Process
    participant Scheduler
    participant Project1
end

Scheduler ->> Project1: start
activate Project1
create participant SidecarTaskHost
Project1 -->> SidecarTaskHost: Run Task X
activate SidecarTaskHost
SidecarTaskHost -->> Project1: Task X state mutations
deactivate SidecarTaskHost
Project1 -->> SidecarTaskHost: Run Task Y
activate SidecarTaskHost
SidecarTaskHost -->> Project1: Task Y state mutations
deactivate SidecarTaskHost

Project1 ->> Scheduler: results
deactivate Project1
```

With a sidecar TaskHost per node, tasks will get the same constraints and freedoms they have today: while running, they will get a consistent view of process state including environment and current working directory, they are free to mutate that state, and they will not be disturbed by concurrent task execution in the same process unless they `Yield()`. The fact that much of the MSBuild-level state is maintained and manipulated in a different process than the tasks themselves are running in should not be observable by a task, since they are generally unable to observe that MSBuild-level state except through task inputs and `IBuildEngine` APIs that we will continue to support.

## Thread-safe tasks

To mark that a task is multithreaded-MSBuild-aware, we use the `MSBuildMultiThreadableTaskAttribute` attribute. Tasks may also implement the `IMultiThreadableTask` interface to gain access to the `TaskEnvironment` object with information about the task invocation, including the current environment and working directory.

### Task Routing Strategy

In multithreaded mode, MSBuild determines where each task should execute based on:

* **Thread-safe tasks** (marked with `MSBuildMultiThreadableTaskAttribute`) run **in-process** within thread nodes
* **All other tasks** (without the attribute) run in **sidecar TaskHost processes** to maintain isolation and compatibility

#### Attribute Semantics

The `MSBuildMultiThreadableTaskAttribute` is **non-inheritable** (`Inherited = false`): each task class must explicitly declare its thread-safety capability. This ensures that:

* Task authors must consciously opt into multithreaded execution for each task class
* Derived classes cannot accidentally inherit thread-safety assumptions from base classes
* The routing decision is always explicit and visible in the task's source code

Tasks may optionally implement `IMultiThreadableTask` to access `TaskEnvironment` APIs, but only the attribute determines routing behavior. If task implements `IMultiThreadableTask`, `TaskEnvironment` should be backed by `MultiProcessTaskEnvironmentDriver.Instance`, which acts as a fallback for explicit instantiation and task host scenarios.

### Registered task objects

In multithreaded builds, in-process thread nodes share the `IBuildEngine4` registered-task-object cache. The cache operations are thread-safe, but the registered objects are not made thread-safe. Tasks in worker or TaskHost processes use separate caches.

See [Thread-Safe Tasks](thread-safe-tasks.md#registered-task-objects) for migration guidance.

## Tasks transition

In the initial phase of development of multithreaded execution mode, all tasks will run in sidecar taskhosts. Over time, we will update tasks that are maintained by us and our partners (such as MSBuild, SDK, and NuGet) to add the `MSBuildMultiThreadableTaskAttribute` and ensure thread-safety. As these tasks are marked with the attribute, their execution would be moved into the entry process. Customers' tasks would be executed in the sidecar taskhosts unless they add the attribute to their task classes.

To ease task authoring, we will provide a Roslyn analyzer that will check for known-bad API usage, like `System.Environment.GetEnvironmentVariable` or `System.IO.Directory.SetCurrentDirectory`, and suggest alternatives that use the `TaskEnvironment` object (for tasks that also implement `IMultiThreadableTask`).

## Strict mode

Multi-threaded builds use strict checks by default when [change wave 18.12](../../wiki/ChangeWaves.md#1812)
is enabled. Strict mode changes the process current directory
to a fresh, empty temporary directory (the sentinel) for the build. A task that uses an unresolved relative path
then looks there instead of accidentally finding another project's files. Paths resolved through
the injected `TaskEnvironment` still point to the project.

Set **`MSBUILDDISABLEFEATURESFROMVERSION=18.12`** before starting MSBuild to temporarily disable
these checks and the other features in that wave. Change-wave selection is cached per process;
API hosts must restart the process to change it. There is no separate strict-mode opt-out.
Use absolute entry-project paths in API builds, or construct relative-path `BuildRequestData`
before `BeginBuild`, while the host's working directory is still active.

After task execution, output retrieval and task-factory cleanup return, MSBuild checks and repairs
process CWD. The more expensive sentinel-directory scan runs after a project's requested targets
finish, before its result is reported, and once more at build completion. Cancellation skips these checks.

| Diagnostic | Check boundary | Meaning |
|---|---|---|
| `MSB4286` | Task completion | The process current directory changed. MSBuild resets it to the sentinel. |
| `MSB4287` | Project or build completion | Warning: files or directories remain in the sentinel. MSBuild attempts to remove them. |
| `MSB4288` | Verification | Warning: MSBuild recovered an unavailable sentinel/CWD and restored the process current directory. |
| `MSB4289` | Build initialization | Error: another strict build is already active in this process. |
| `MSB4290` | Recovery | Error: MSBuild could not recreate or re-enter the sentinel. |

The `Microsoft-Build` EventSource emits paired `StrictModeDirectoryScanStart` and
`StrictModeDirectoryScanStop` events around scans, including lock wait and filesystem work.
Their build ID and project-file payloads identify the caller; build-end scans have an empty project file.

`MSB4286` fails the task and follows `ContinueOnError`. For a CI gate, use
`"-warnAsError:MSB4286"` to prevent `ContinueOnError` from turning it into a passing warning.
Do not also suppress that code through `-nowarn` or `MSBuildWarningsAsMessages`;
normal warning-to-message suppression takes precedence over warning-to-error promotion.
`MSB4287` is a project/build warning, not a failure of the task that happened to write the file.
It follows normal warning suppression and promotion; use `"-warnAsError:MSB4287"` to fail a migration gate.
The writing task's `ContinueOnError` does not control the later warning.
If the sentinel disappears, MSBuild recreates it and re-enters it before reporting `MSB4288`.
This warning follows normal suppression and promotion. Recovery restores future checking, not files
or effects already lost; failure to recreate or re-enter the sentinel remains an error (`MSB4290`).
Existing task diagnostics keep their normal timing: `MSB4181` can appear alongside a strict
diagnostic. Cancellation does not retract earlier diagnostics.
For otherwise-successful builds, the final directory scan runs after node and project-cache
cleanup and logging callbacks, before output caches are serialized. A normal or suppressed warning
allows cache serialization; a late warning promoted to an error fails `EndBuild` and prevents serialization.
The host directory captured before logger initialization is restored when the build ends.
`BuildManager` resolves relative output-cache paths for CLI and API builds before entering the sentinel;
the CLI resolves its entry-project path before constructing requests inside that scope. Loggers must
not change the process current directory. Failures to enable strict mode, recover its directory,
or restore the host directory fail the build; they do not silently disable checks.
After successful restoration, MSBuild attempts to remove the scope's own temporary directory.
Locked leftovers are not reused by later builds. Cleanup is best-effort and does not replace
the reported build result.
The cleanup path is derived from the scope's unique temporary root, never from mutable process CWD.
When wave 18.12 is disabled, nodes retain their pre-strict-mode CWD restoration behavior.

Each independently observed CWD change is reported, even if an earlier task changed to the
same directory. An undeletable sentinel entry is reported once while it remains present;
later checks retry removal and retire its remembered name when it is no longer observed.

For migration sign-off, also [capture a binlog and search for sentinel-path leaks](thread-safe-tasks.md#validate-a-task-migration).
A successful build alone does not establish that the migration is correct.

Strict mode is not complete file-access tracking. A missing-file probe or a swallowed exception
can still leave the build green. CWD changes undone within a task can escape detection.
Files created and removed before the next project/build scan also escape detection, and a later
task can consume a stray file before that scan removes it. This delayed observation avoids
serialized directory enumeration after every task.
Directory scans serialize enumeration and cleanup, and finish enumerating before removing entries.
The normal per-task CWD read is lock-free; only a detected change takes the scope lock for repair.
Concurrent projects, tasks, loggers and host code share the process; the task or project observing
a violation is not necessarily its originator. This observation-based attribution is an accepted
limitation. Use a dedicated process: overlapping independent API builds in that process, including
non-MT builds, are unsupported while strict mode is active.

Unannotated tasks retain their TaskHost working directory, but can still receive an incorrect
absolute path from project or engine code. When constructing a nested task, pass the parent's
`TaskEnvironment` to it. Child MSBuild processes also use strict checks when they run
multi-threaded and change wave 18.12 is enabled. A change-wave setting does not itself enable MT.

## Evaluation working directory

Under `-mt`, relative paths that evaluation resolves against the current directory, for example in
property functions, resolve as in a non-MT build. For project files they resolve against the startup
directory. For solution wrappers and static graphs they resolve against the directory the build
started in. This applies with or without strict mode. MSBuild uses an async-local directory for this,
not the process CWD, and restores it before targets and tasks run, which still use the project directory.

## Interaction with `DisableInProcNode`

We need to ensure the support for multithreaded mode in Visual Studio builds. Currently, the entry node for MSBuild runs entirely within the devenv process, but the majority of the build operation are run in the MSBuild worker processes, because project systems set `BuildParameters.DisableInProcNode=true`. In multithreaded mode, all of the task execution must continue to be out of process. To address this, unlike the CLI scenario, we will move all thread nodes to the out-of-process MSBuild process, keeping only the scheduler in devenv.

`MultiThreaded=true` with `DisableInProcNode=true` is not yet supported: the scheduler cannot
allocate a worker and fails before task execution. This restriction is independent of strict
checks; the topology below describes the intended implementation.

```mermaid
sequenceDiagram

box devenv Process
    participant Scheduler
end

box msbuild Worker Process
    participant Thread1_Project1 as Project1 (Thread Node 1)
    participant Thread1_Tasks as Tasks (Thread Node 1)
    participant Thread2_Project2 as Project2 (Thread Node 2)
    participant Thread2_Tasks as Tasks (Thread Node 2)
end

Scheduler ->> Thread1_Project1: start
activate Thread1_Project1
Thread1_Project1 ->> Thread1_Tasks: Run Task X
activate Thread1_Tasks
Thread1_Tasks ->> Thread1_Project1: Task X state mutations
deactivate Thread1_Tasks
Thread1_Project1 ->> Scheduler: Build Project2
deactivate Thread1_Project1
Scheduler -->> Thread2_Project2: start
activate Thread2_Project2
Thread2_Project2 ->> Thread2_Tasks: Run Task Y
activate Thread2_Tasks
Thread2_Tasks ->> Thread2_Project2: Task Y state mutations
deactivate Thread2_Tasks
Thread2_Project2 -->> Scheduler: results
deactivate Thread2_Project2
Scheduler ->> Thread1_Project1: Project2 outputs
activate Thread1_Project1
Thread1_Project1 ->> Thread1_Tasks: Run Task Z
activate Thread1_Tasks
Thread1_Tasks ->> Thread1_Project1: Task Z state mutations
deactivate Thread1_Tasks
Thread1_Project1 ->> Scheduler: results
deactivate Thread1_Project1
```

## MSBuild Server integration

To avoid regressing CLI incremental build performance, it is essential to fully support the MSBuild server feature in multithreaded mode. Out-of-process nodes offer significant benefits by preserving caches across build command executions when node reuse is enabled. However, caches in the entry process are lost at the end of each build unless the MSBuild server feature is used. In multiprocess execution, that is a fraction of the caches and processes, but with multithreading, it is the entire process. As a result, opting into multithreading on the command line should automatically enable MSBuild server.

### `-mt` implies MSBuild Server

When this is a `-mt` (`-multithreaded`) build and `MSBUILDUSESERVER` is unset, MSBuild Server is engaged automatically. Setting `MSBUILDUSESERVER` to any explicit value opts out of the implicit path: `1` keeps the server on, and any other value (e.g. `0`, `false`) keeps it off, matching the pre-existing behavior. `-mt` is itself experimental and opt-in, so the implicit server engagement is not separately gated.

| `MSBUILDUSESERVER` | `-mt` build | Server engaged? | Telemetry `ServerEnableReason` |
|---|---|---|---|
| `1` | (any) | Yes | `EnvVar` |
| any other non-empty value (`0`, `false`, …) | (any) | No (explicit opt-out) | — |
| unset | yes | **Yes** | `ImpliedByMt` |
| unset | no | No | — |

`-mt` is detected from the full, response-file-aware command-line parse, so it counts wherever it is supplied — command line, auto-response file, a project `Directory.Build.rsp`, or an `@response` file. `MSBUILDENABLEMULTITHREADED=1` enables the mode by default, while an explicit `-mt:false` disables it. `MSBUILDFORCEMULTITHREADED=1` is authoritative and enables the mode regardless of the command-line value. The resulting value decides whether an engaged server is launched with [Server GC](../../MSBuild-Server.md#garbage-collection).

The proposed resident/transient routing and TaskHost lifetime model are
specified in [MT Request Routing and TaskHost Ownership](server-taskhost-ownership.md).
