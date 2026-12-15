# Precompute Graph Construction

This page describes the implemented precompute graph lifecycle and model.
For a breadth-first overview, see [Precompute](../precompute.md).

## Session lifecycle

Precompute is enabled through the experimental `BuildParameters.Precompute` property.
The current implementation requires one in-process worker node.

`BuildManager.BeginBuild` creates one `GraphBuilder` for the session.
Each participating build request receives a configuration-specific `GraphRequestBuilder`.
Nested requests use the same build-wide graph.

The completed graph remains available from `BuildManager` after `EndBuild`.
Targets satisfied by previously supplied results are not visited, so a graph can omit work satisfied outside the current session.

## Graph model

The serializable model under `Microsoft.Build.Precompute` contains:

- `Graph`, which owns configurations and compute nodes.
- `Configuration`, which identifies the evaluated project configuration and captured item definitions.
- `Node`, which represents one target batch, its dependencies, and ordered task invocations.
- `TaskInvocation`, which records the selected task registration and captured parameters.
- `TaskParameter`, which serializes an `IntermediateExpansion`.
- `Item` and `ItemDefinition`, which preserve the item data needed to materialize captured values.

Graph-local integer identifiers keep references compact.
Configuration hashes provide deterministic identities outside those graph-local indexes.

## Node construction

`TargetEntry` derives dependencies for each target batch and starts a `NodeBuilder`.
A target batch contributes a node only when it captures at least one compute-phase task.

Item and property groups, conditions, and precompute-phase tasks continue through ordinary target processing.
Task batching creates a distinct captured invocation for each task batch.

Before `MSBuild` or `CallTarget` starts nested work, the request-local builder pauses the current node.
The nested work contributes to the shared graph, after which the parent node resumes in stack order.

For each compute-phase task, `TaskBuilder` captures the selected registration, source location, assembly information, and serialized parameters.
Unsupported execution-time control or value-propagation constructs fail graph construction rather than being represented incompletely.
If target processing fails, its active node is discarded and the ordinary build failure continues.

## Finalization

`BuildManager.EndBuild` asks `GraphBuilder` to validate the completed graph.
Every normalized output path must have exactly one producer.
Duplicate producers fail finalization with an `MSBPC` diagnostic.

The graph and its captured invocations round-trip through MSBuild's binary translation infrastructure.
There is not yet a production graph executor or scheduler.
