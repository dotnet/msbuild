# Precompute Basic Graph: Remaining Work

The implemented precompute behavior is documented in [Precompute](../../../precompute.md).
Graph lifecycle and model details are documented in [Precompute Graph Construction](../../../precompute/graph-construction.md).
This proposal adds the remaining work required to execute the basic graph and close known graph-construction boundaries.
The restrictions described here are an initial scope and are not necessarily permanent design choices.

## Graph-construction expression restrictions

Expansion must reject values that depend on deferred compute execution.
In particular, `$(MSBuildLastTaskResult)` cannot be consumed after a compute-phase task because that task has not executed during graph construction.

The existing implementation captures the expanded representation but does not yet enforce this restriction for every execution-dependent value.

## Configuration replacement

Replacing `ProjectInstance` objects for a configuration is unsupported and must fail graph construction.

## Worker and request consistency

Precompute currently requires a single in-process worker node.
A mismatch between a worker's precompute state and a request's precompute state should be reported as a normal build error and shut down the inconsistent worker.

The existing implementation validates the supported `BuildParameters` shape and asserts request-engine consistency, but does not yet provide the complete reported-error behavior described above.

## Compute phase: single-node execution

The ability to execute one compute node will be implemented as an internal API.
There will initially be no CLI entry point.

A node executor will process the node's task invocations in order.
It will not initially provide scheduling or inspect the rest of the graph.
In particular, it will not:

- inspect input or output timestamps;
- clean prior outputs;
- ensure prerequisite nodes are complete; or
- schedule independent nodes concurrently.

Executing a complete graph will require a later scheduler to order nodes according to their captured input and output dependencies.

The executor will create the task host and project context needed by the node's task invocations.
That context includes the captured project configuration, working directory, and caller-provided environment variables.
Concurrent execution is not supported.

The executor will supply a limited `IBuildEngine` compatibility surface.

- **Logging**
  - `LogWarningEvent`, `LogMessageEvent`, `LogCustomEvent`, and `LogTelemetry` are no-ops.
  - `LogErrorEvent` records that the task logged an error, causing the node to fail after subsequent tasks run.
- **No-op or stub**
  - `Yield` and `Reacquire` are no-ops.
  - `RequestCores` returns `1`.
  - `ReleaseCores` is a no-op.
  - `IsRunningMultipleNodes` returns `false`.
  - `ShouldTreatWarningAsError` returns `false`.
  - `EngineServices.LogsMessagesOfImportance` returns `false`.
  - `EngineServices.IsTaskInputLoggingEnabled` returns `false`.
  - `EngineServices.IsOutOfProcRarNodeEnabled` returns `false`.
- **Return correct information**
  - `LineNumberOfTaskNode`.
  - `ColumnNumberOfTaskNode`.
  - `ProjectFileOfTaskNode`.
  - `GetGlobalProperties`.
- **Throw `NotSupportedException`**
  - `ContinueOnError` and `AllowFailureWithoutError`.
  - All `BuildProjectFile` and `BuildProjectFilesInParallel` overloads.
  - `RegisterTaskObject`, `GetRegisteredTaskObject`, and `UnregisterTaskObject`.

Tasks execute in order until a task returns `false`, throws, or calls an unsupported API.
A task returning `false` without having logged an error receives an executor-generated failure diagnostic.

Task loading, parameter binding, and task invocation will reuse the implemented `TaskExecutionHost` composition described in [Precompute](../../../precompute.md).
Production execution still needs to define runtime, architecture, and STA handling, cancellation, failure reporting, and cleanup around those mechanisms.

If a task returns failure or throws an exception, node execution reports a task failure.

## Considerations

- **Non-precompute compatibility:** Enabling this work must not change ordinary build behavior.
- **Precompute compatibility:** Precompute should retain ordinary MSBuild behavior except where the implemented documentation or this proposal explicitly defines a difference.
- **Dependencies:** The basic implementation should not introduce new external dependencies.
- **Code sharing:** Graph execution should continue to reuse ordinary task loading, binding, and execution mechanisms.
- **Testing:** Existing friend test assemblies should validate individual components and integrated capture-to-execution scenarios using controlled or mocked seams.
- **End-to-end testing:** There will be no CLI-level test using a real external build environment while precompute has no CLI entry point.
