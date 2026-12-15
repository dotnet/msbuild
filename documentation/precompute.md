# Precompute

> **Note:** Precompute mode is experimental and currently has no CLI entry point.

Precompute separates graph construction from graph execution.
During graph construction, MSBuild evaluates projects, immediately executes precompute-phase work, and captures compute-phase work in a serializable graph.

This page provides a high-level overview of the implemented behavior and links to deeper precompute-specific documentation.
Longer-term goals remain in the [precompute vision](specs/proposed/precompute/precompute.md) and [basic graph proposal](specs/proposed/precompute/basic-graph.md).

## Task phases

A `UsingTask` registration can set `DefaultPhase`, and a task invocation can override it with the reserved `MSBuildPhase` attribute.
Both are ordinary MSBuild expressions whose final value must select `Precompute` or `Compute`.

Precompute-phase tasks execute immediately through the ordinary task path.
Compute-phase tasks are captured in the graph.

## Task registration

Graph construction selects the task registration needed for a compute-phase invocation without loading the task implementation.
`TaskRegistry.ResolveTaskRegistration` is the authority for that load-free selection behavior.
The selected registration provides the default task phase.
Precompute-phase tasks continue through ordinary immediate loading and execution, while compute-phase tasks capture the selected registration for later loading and validation by `TaskExecutionHost`.

## Task parameter capture

Graph construction expands compute-phase task parameters before the task implementation is loaded and before the destination parameter type is known.
Precompute captures those values as `IntermediateExpansion` instances so the scalar-versus-item decision can be deferred until task binding.

`IntermediateExpansion` itself is documented by its implementation in `Expander.IntermediateExpansion`.
The precompute graph serializes that representation through `TaskParameter` and later materializes it for the ordinary task-binding path.
Once the task type is known, `TaskExecutionHost` applies the normal parameter validation, conversion, item handling, and assignment behavior.

## Target dependencies

Precompute derives target dependencies from expanded `Inputs` and `Outputs` without using file timestamps.
`TargetUpToDateChecker.CalculateDependencies` preserves the existing empty-input and empty-output skip results and otherwise captures the normalized paths for graph construction.

## Graph construction

One graph-building session collects configurations and compute nodes from all participating build requests.
Each target batch that captures compute-phase work contributes a node containing its dependencies and ordered task invocations.
Nested requests contribute to the same graph.

`BuildManager.EndBuild` finalizes the graph and validates graph-wide output ownership.
See [Graph construction](precompute/graph-construction.md) for the graph lifecycle and model.

## Current support

The graph model, task registration, captured parameters, and task binding are covered by component and graph round-trip tests.
A production graph executor and scheduler are not yet implemented.
The remaining design is tracked in the [basic graph proposal](specs/proposed/precompute/basic-graph.md).
