# Proposed design: task-host-owned task contracts

## Status

Host-owned preparation is implemented for .NET and CLR4 TaskHosts. CLR4
preparation is gated by Change Wave 18.15. CLR2 and peers without preparation
support use the legacy path.

## Problem

MSBuild loads and inspects a task in the worker process before it decides how to
execute the task. This also happens when the task will run in an external
TaskHost.

For an external task, the worker and TaskHost can use different runtimes,
framework assemblies, binding policies, and dependency graphs. The worker's
reflection result therefore does not necessarily describe the type that the
TaskHost will load. A task parameter can also name a type that the worker cannot
resolve.

In [#15824](https://github.com/dotnet/msbuild/issues/15824), worker-side
`MetadataLoadContext` resolves MSBuild assemblies from the worker installation.
An SDK task can then fail inspection when it uses a type moved between MSBuild
versions. Related reports cover missing task-runtime dependencies
([#12514](https://github.com/dotnet/msbuild/issues/12514)), unresolved
TaskHost-only parameter types
([#14680](https://github.com/dotnet/msbuild/issues/14680),
[#14681](https://github.com/dotnet/msbuild/issues/14681)), assembly conflicts
([#7920](https://github.com/dotnet/msbuild/issues/7920)), worker file locks
([#6461](https://github.com/dotnet/msbuild/issues/6461)), and reflection objects
that outlive their metadata context
([#12645](https://github.com/dotnet/msbuild/issues/12645)). Some reports are
closed or have mitigations. These reports show recurring coupling, not that
each issue remains open.

## Goals

- Make the process that executes a task responsible for loading and reflecting
  over its executable task type.
- External task reflection stays out of the worker.
- The worker owns evaluation, expansion, batching, and project items. The
  selected TaskHost owns task loading, conversion, construction, execution,
  and property access.
- Local, prepared, and legacy execution use distinct internal types.
- Existing task-factory APIs and wire compatibility remain intact where practical.

## Non-goals

- Isolate task dependencies from each other within one process. This proposal
  does not add or change `AssemblyLoadContext` policy.
- Guarantee that task dependencies exist or task code succeeds.
- Change expression expansion, batching, escaping, output, or `TaskEnvironment`
  semantics.
- Change the public `ITaskFactory` or `TaskPropertyInfo` API.
- Remove compatibility with CLR4 or CLR2 TaskHosts. Both remain supported
  indefinitely, including through the legacy protocol when necessary.

## Contract

### Execution ownership

An executable CLR task type belongs to exactly one execution environment. The
worker can hold and use the type only when the task executes in that worker.
When the task executes in a TaskHost, only that TaskHost can hold and use its
executable type.

The worker can receive a portable description of the task. The description
contains no CLR reflection objects, including inside delegates, closures,
caches, or error arguments.

### Plans and ownership

The implementation uses closed unions in
[`AssemblyTaskFactory.cs`](../../../src/Build/Instance/TaskFactories/AssemblyTaskFactory.cs)
and
[`ExternalTaskPlan.cs`](../../../src/Build/Instance/TaskFactories/ExternalTaskPlan.cs):

```text
TaskExecutionPlan = LoadedType | ExternalTaskPlan
ExternalTaskPlan = LegacyExternalTaskPlan | PreparedExternalTaskPlan
PreparedRemoteTask = (Acquired Host, Handle, RemoteTaskDescriptor)
```

`AssemblyTaskFactory` selects the plan before task construction. Only the local
case uses `LoadedType`. A prepared task keeps the host connection that created
its handle. It cannot be executed through a separately selected host.

The executing process owns the task's CLR type. Therefore, the TaskHost reads
execution requirements such as `RunInSTA` from its own loaded type and applies
the behavior supported by its runtime. The remote descriptor contains neither
these requirements nor reflection objects.

The worker owns project state, `ITaskItem` identity, expansion, batching,
escaping, path rooting, logging policy, and output publication. The TaskHost
owns external task loading, parameter conversion, construction, execution,
property access, and output conversion. Cross-runtime values follow the
portable value behavior from
[#14913](https://github.com/dotnet/msbuild/pull/14913).

### Portable parameters

[`RemoteTaskDescriptor.cs`](../../../src/Framework/BackEnd/RemoteTaskDescriptor.cs)
defines a closed parameter-kind union and `Vector`, `Required`, `Output`, and
`ReadOnly` flags. A descriptor contains names, flags, a bounded kind, and a
diagnostic type name as text. It never gives the worker an executable type.
Primitive kinds carry a validated `TypeCode`; output-only kinds represent
values or task items that the worker cannot type-resolve.

The descriptor records task identity, assembly path, module version ID, and
parameters. The TaskHost rejects a changed assembly before it reuses or executes
the descriptor. See
[`PreparedRemoteTaskCache.cs`](../../../src/MSBuild/PreparedRemoteTaskCache.cs).

Packet version 9 defines this schema. The protocol version changes with its
wire shape or conversion semantics; kind tags and flag bits are stable within
a version. Remote parameters use diagnostic type names only, which the worker
does not resolve with `Type.GetType`.

The worker expands values using these categories. The TaskHost converts values
to its live property types:

| Category | Worker behavior | TaskHost behavior |
|---|---|---|
| String, primitive, enum | Expand and preserve scalar/vector shape and escaping. | Convert or parse to the live property type. |
| Path | Expand and root in the worker. | Convert to the live path type. |
| `ITaskItem`, custom item | Send include and metadata, not task-defined CLR objects. | Convert to the live property type. |
| Unsupported or unresolved | Report the task, parameter, and declared type. | The task is not constructed or executed. |

Value outputs cross as strings; typed task-item outputs cross as `ITaskItem`.
Legacy `Int32` enum arrays retain their wire behavior; other enum arrays use
negotiated conversion. Custom, array, and null outputs remain supported. Empty
optional inputs are valid; empty required vectors are invalid. Unsupported
conversion fails before task execution.

## Wire protocol and lifetime

The current configuration packet already contains task inputs. Preparation
therefore needs a request/result exchange before the worker binds parameters.
The exchange identifies the task and assembly, returns a descriptor or a
structured failure, then binds execution to the prepared handle.

| Host | Preparation contract |
|---|---|
| .NET | Packet version 9. |
| CLR4 | Packet version 9 with the AppDomain configuration payload; Change Wave 18.15 gates selection. Older peers use legacy packet version 0. |
| CLR2 | Existing unversioned legacy protocol. |

Packet version 9 defines the complete preparation contract for .NET and CLR4.
Capability negotiation selects `LegacyExternalTaskPlan` for peers without
preparation support. A preparation failure is terminal, not a reason to retry
through legacy execution.

[`TaskAssemblyReference.cs`](../../../src/Framework/BackEnd/TaskAssemblyReference.cs)
is a closed union of file-path and assembly-name references.
[`TaskHostPrepareTaskRequest.cs`](../../../src/Framework/BackEnd/TaskHostPrepareTaskRequest.cs)
and
[`TaskHostPrepareTaskResponse.cs`](../../../src/Framework/BackEnd/TaskHostPrepareTaskResponse.cs)
carry the correlation ID, request, descriptor or diagnostic. Wire readers
validate discriminators before materializing union cases and serialize only
the active case. `TaskHostConfiguration` uses a legacy-or-prepared execution
reference; older packets without that field mean legacy execution.

Wire payloads contain no `Type`, `Assembly`, `PropertyInfo`,
`MetadataLoadContext`, or objects that retain them. Prepared binding uses the
returned descriptor rather than worker-side factory metadata.

The prepared handle is valid only in its creating host session, and execution
uses the same connection. The process-owned host cache separates runtime, SDK,
task, and session identities. It checks the assembly's module version ID before
reuse and execution. A changed file or stale assembly invalidates the handle
and reports an error. A host restart requires fresh preparation.

## Routing

The execution plan is selected before executable task loading, using
registration and invocation settings, host availability, and task-file
metadata. The implementation is in
[`TaskAssemblyMetadata.cs`](../../../src/Framework/Loader/TaskAssemblyMetadata.cs)
and `AssemblyTaskFactory`.

| Input | Worker may read before loading |
|---|---|
| Runtime, architecture, `TaskHostFactory` | Registration and invocation settings. Explicit requests take precedence. |
| Runtime and architecture inference | PE headers and target-framework metadata. `System.Runtime` is the fallback when target-framework metadata is absent. |
| `MSBuildMultiThreadableTaskAttribute` | Direct custom-attribute metadata; it is not inherited. |
| `RunInSTAAttribute`, `LoadInSeparateAppDomainAttribute` | Metadata-only walk of the task type and its base types. |
| External task type and `ITask` implementation | Resolve in the TaskHost, not in the worker. |

The metadata reader returns routing facts only. It does not load the task or
dependencies, invoke attribute constructors, or return reflection objects. A
native PE or unreadable attribute means unknown metadata; the worker cannot
infer a local route. The selected TaskHost enforces requirements in its own
runtime.

External plans resolve assembly-name registrations and aliases in the TaskHost.
Worker-side secondary name probes do not use `ReflectionOnlyLoad`. An
invocation can select a .NET or CLR4 host even when registration permits local
execution; its deferred factory stays separate from the local binding.
Multi-threaded routing uses the direct thread-safety marker and matches any
disk-read marker to the loaded module ID. Unknown .NET tasks route to a
sidecar. `MSBuild` and `CallTarget` remain intrinsic and local.

A multi-threaded sidecar preserves console forwarding; an explicit
`TaskHostFactory` does not enable it. CLR4 preparation applies only when
selected and Wave 18.15 is enabled. CLR2 remains legacy.

## Binding boundaries

[`TaskHostTask.Preparation.cs`](../../../src/Build/Instance/TaskFactories/TaskHostTask.Preparation.cs)
keeps the acquired host connection, handle, and descriptor together.
[`TaskExecutionHost.cs`](../../../src/Build/BackEnd/TaskExecutionHost/TaskExecutionHost.cs)
binds prepared inputs and outputs from the descriptor, not an external
`PropertyInfo` or remote `PropertyType`.

`AssemblyTaskFactory`, `TaskFactoryWrapper`, `TaskExecutionHost`, and
`TaskHostTask` keep local and remote paths distinct. Intrinsic tasks stay local.
Remote telemetry and logging use plan identity and paths, not a remote `Type`
or `Assembly`.

The public `ITaskFactory` and `TaskPropertyInfo` contracts remain unchanged.
Normal and custom factories provide `TaskType` and `GetTaskParameters()`. Only
the legacy assembly-task fallback supplies its loaded task type for parameter
binding. This distinction matters for
`RoslynCodeTaskFactory`: its loaded factory type is not its generated task
type. See [`TaskFactoryWrapper.cs`](../../../src/Build/Instance/TaskFactoryWrapper.cs).

Process and wire boundaries validate packet versions, request IDs,
handle/session identity, descriptor tags and flags, and assembly identity.

## Compatibility

The selected runtime, architecture, and task-host route remain unchanged. Public
task-factory APIs and `TaskEnvironment` behavior are preserved, with diagnostic
compatibility where possible. Preparation failures are errors, not reasons to
retry through worker reflection. Errors include task identity, assembly path,
host runtime, and the original failure. A changed assembly is rejected rather
than run through a stale prepared task. This adds no public APIs or warnings.

CLR4 preparation applies only when selected and Wave 18.15 is enabled.
`MSBUILDDISABLEFEATURESFROMVERSION=18.15` keeps CLR4 on its legacy path.
`MSBUILDDISABLETASKHOSTPREPARATION=1` selects legacy loading during development.
CLR2 and older peers remain on legacy protocols and do not gain preparation
isolation.

Legacy loading uses reflection. Its loader is trim-unsafe and gated by
`FeatureSwitches.EnableReflectiveTaskExecution`. When reflection is disabled,
the host reports `ReflectiveTaskExecutionNotSupported` before task loading.

Explicit `TaskHostFactory` requests disable node reuse. The host exits at build
completion, which releases prepared assemblies.

## Implementation map

| Responsibility | Code |
|---|---|
| Select local, prepared, or legacy plan; read routing metadata | [`AssemblyTaskFactory.cs`](../../../src/Build/Instance/TaskFactories/AssemblyTaskFactory.cs), [`TaskAssemblyMetadata.cs`](../../../src/Framework/Loader/TaskAssemblyMetadata.cs), [`ExternalTaskPlan.cs`](../../../src/Build/Instance/TaskFactories/ExternalTaskPlan.cs) |
| Prepare, bind, and execute in one host session | [`TaskHostTask.Preparation.cs`](../../../src/Build/Instance/TaskFactories/TaskHostTask.Preparation.cs), [`TaskExecutionHost.cs`](../../../src/Build/BackEnd/TaskExecutionHost/TaskExecutionHost.cs) |
| Serialize descriptor and preparation packets | [`RemoteTaskDescriptor.cs`](../../../src/Framework/BackEnd/RemoteTaskDescriptor.cs), [`TaskHostPrepareTaskRequest.cs`](../../../src/Framework/BackEnd/TaskHostPrepareTaskRequest.cs), [`TaskHostPrepareTaskResponse.cs`](../../../src/Framework/BackEnd/TaskHostPrepareTaskResponse.cs), [`NodePacketTypeExtensions.cs`](../../../src/Framework/BackEnd/NodePacketTypeExtensions.cs) |
| Cache prepared tasks and detect changed assemblies | [`PreparedRemoteTaskCache.cs`](../../../src/MSBuild/PreparedRemoteTaskCache.cs) |
| Factory metadata in local and legacy cases | [`TaskFactoryWrapper.cs`](../../../src/Build/Instance/TaskFactoryWrapper.cs) |

## Validation requirements

Acceptance coverage:

- #15824 deferred lookup: `NetTarTaskLookupDoesNotLoadOrLockSdkAssembly`.
  Prepared .NET execution: `NetTaskHost_InboxTarTasks_ResolveFromSdkAndRoundTrip`.
- CLR4 architecture and environment preservation:
  `CrossBitnessTaskHostPreservesArchitectureEnvironment`.
- Protocol negotiation: unsupported peers receive no preparation packets
  (`UnsupportedTaskPreparationDoesNotAttachOrSend`); CLR2 remains unversioned.
- Isolation: external lookup does not load or lock task assemblies; descriptors
  contain no reflection objects; handles are session-scoped and invalidated
  after host restart or module version ID changes.
- Binding: task-host-only types, primitive/enum/path/item/custom-item values,
  output and null handling, required/empty inputs, and unsupported conversion.
  Cross-runtime conversion matches #14913; legacy `Int32` enum-array transport
  remains unchanged.
- Routing and lifecycle: assembly-name registrations, aliases, explicit
  `TaskHostFactory`, runtime/architecture requests, multi-threaded routing,
  attributes, logging, cancellation, callbacks, and `TaskEnvironment`.
- Factory compatibility: `RoslynCodeTaskFactory_UsingAPI`; custom factories
  use `ITaskFactory.TaskType` and `GetTaskParameters()`, while legacy assembly
  fallback uses its loaded task type.
- Trimming: disabled reflection reports `ReflectiveTaskExecutionNotSupported`
  before the legacy loader runs.
- Local execution: in-process tasks do not load or contact a TaskHost.

## References

- [#15824: MetadataLoadContext resolves the worker's
  `Microsoft.Build.Framework`](https://github.com/dotnet/msbuild/issues/15824)
- [#15740: Make node handshakes and task-host communication
  type-safe](https://github.com/dotnet/msbuild/pull/15740)
- [#14913: Handle cross-runtime task parameter
  binding](https://github.com/dotnet/msbuild/pull/14913)
- [Task isolation and dependency resolution](../task-isolation-and-dependencies.md)
