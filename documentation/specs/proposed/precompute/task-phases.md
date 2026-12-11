# Phase declarations

Tasks can declare their default phase on a `UsingTask` and override it on an invocation:

```xml
<UsingTask TaskName="MyTask" AssemblyFile="MyTasks.dll" DefaultPhase="Compute" />
<Target Name="Build">
  <MyTask MSBuildPhase="Precompute" />
</Target>
```

## Phase selection

`DefaultPhase` and `MSBuildPhase` are MSBuild expressions expanded during precompute.
An empty or missing invocation value falls back to the registration's default.
In precompute, the effective task phase must be `Precompute` or `Compute`, ignoring case; an empty or invalid value is an error.

Property and item operations inside targets also accept `MSBuildPhase`.
Their phase defaults to `Precompute` when the attribute is absent; a specified expression must resolve to `Precompute` or `Compute`, ignoring case.
Work assigned to `Precompute` executes during precompute; work assigned to `Compute` is deferred until compute.

## Representation and compatibility

The construction and evaluated project models retain the unevaluated phase expressions.
Attribute locations are available in the construction model and for task, property, and item instances.
Phase expressions and instance locations are preserved when translated between MSBuild processes.
Ordinary builds ignore the phase expressions and execute tasks, properties, and items as before.

`MSBuildPhase` is a reserved invocation attribute, including in ordinary builds, and is excluded from task parameters.
As with other reserved task attributes, its name must use the specified casing.
Change wave 18.15 provides a compatibility opt-out: setting `MSBUILDDISABLEFEATURESFROMVERSION=18.15` makes `MSBuildPhase` an ordinary task parameter again, including its case-insensitive parameter-name variants.
`DefaultPhase` remains accepted on `UsingTask` regardless of this opt-out.

Change wave 18.15 reserves the `MSBuildPhase` attribute on all items, but only items inside targets use it for phase selection. On project-level items the attribute is retained in the project XML but is not metadata; item definitions reject the attribute. Opting out restores ordinary attribute metadata on items and item definitions. Metadata written as child elements is unaffected. Property attributes inside targets are accepted independently of the wave.
