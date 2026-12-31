# Precompute Directory Dependencies

## Status

Draft.

This specification describes how targets and tasks declare a directory, optionally minus some paths under it, as an input or output of a compute node.
It builds on the compute-phase inputs and outputs design ([#15796](https://github.com/dotnet/msbuild/issues/15796)), which defines `ComputeInputs` and `ComputeOutputs` ([#15659](https://github.com/dotnet/msbuild/issues/15659)).

## Feature Design

### Background

Every input and output of a compute node must be declared during precompute, and each output path may have only one producing node (see the [overview](precompute.md)).
An executor that enforces declarations, such as BuildXL, fails a node that reads or writes an undeclared path.

Some work can't name its exact files during precompute:

- outputs that depend on compute-phase values, such as copies of compute-phase items, `robocopy`, code generators, unzipping, and tools that write an unknown set of files;
- inputs that are whole folders, such as tool packages, `.git`, framework reference directories, and assembly resolution probing next to a `HintPath`.

These need one declaration that means "this directory and everything under it", sometimes minus paths that another node owns.

### Existing Behavior

MSBuild has no directory concept in target inputs and outputs.

- The up-to-date check compares file timestamps.
  `NativeMethods.GetLastWriteFileUtcTime` returns `DateTime.MinValue` for a directory, so a directory in `Inputs` or `Outputs` looks missing and the target always runs.
- A directory is written as a wildcard, such as `$(OutDir)**` with `Exclude`, and expanded from the disk when it is evaluated.

Wildcards don't work for compute-phase declarations:

- outputs don't exist yet during precompute;
- an input wildcard misses files that other nodes will produce;
- precompute should not observe output locations ([#15810](https://github.com/dotnet/msbuild/issues/15810));
- once expanded, a directory minus exclusions and an explicit list of files are the same item list.
  The executor needs the difference: a node that owns a directory may write any path in it, and a node that lists files may write only those files.

### Prototype

The precompute prototype declares a directory by appending the string `#dir` to a path, such as `$(OutDir)#dir`, in `PrecomputeInputs` and `PrecomputeOutputs` on targets and tasks.
It also accepts `IsFile` metadata and a trailing slash, and writes output exclusions as `path#!child/#!file.txt#dir`.
Without any of these, it inspects the disk under configured source roots, and otherwise treats the path as a file.

The prototype graph finalizer:

- maps a file input under another node's directory output to that node (coalescing);
- carves other nodes' outputs out of a directory output automatically, and adds them as inputs of the directory's consumers for ordering;
- adds dependencies from a source directory input to the nodes that produce paths under it.

The prototype SDK changes declare directories for:

- `CopyFilesToOutputDirectory` and `_CopyFilesMarkedCopyLocal`, which both declare `$(OutDir)` and are merged into one node because a directory has one owner;
- referencing projects, which depend on a referenced project's whole `$(TargetDir)` for assembly resolution;
- `ResolveAssemblyReference`, which declares `HintPath` directories and framework directories as inputs;
- `Compile` and `EmbeddedFiles` folders, which are declared both as directory inputs and as compute-phase `**\*.cs` wildcards.

With BuildXL as the executor, the prototype maps declarations as follows:

| Declaration | BuildXL |
| --- | --- |
| Directory input with no producer | Sealed source directory including all subdirectories; every file under it is part of the cache key |
| Directory input produced by another node | That node's output directory |
| Directory output | Exclusive opaque directory |
| Exclusions on a directory output | Output directory and file exclusions |
| File input or output | File |

BuildXL deletes the contents of an opaque directory before the node runs, caches its contents afterward, and fails undeclared accesses.

Lessons from the prototype:

- Every consumer of a declaration must strip and unescape the `#dir` suffix.
- A directory has one owner, so every target that writes `$(OutDir)` must be merged into one node, which causes duplicate-producer errors and merge cycles.
- Directory inputs create coarse dependencies.
- Coalescing depends on whether another producer exists, so adding or removing an unrelated node changes dependencies and which stale outputs are deleted.
- Disk inspection makes the kind of a path depend on the state of the machine.
- Declaring a folder as both a directory input and a compute-phase wildcard states the same thing twice.

The one-owner rule comes from how BuildXL is used today, and shared opaque directories could lift it.
Unmerged prototype branches explored `#all`, which makes a consumer depend on every producer inside a directory, and `#dir:name`, which lets several nodes write one directory as a shared opaque directory.

### Goals

- Directories are declared with items and metadata, so paths carry no markers.
- A declaration keeps its directory intent after expansion, so the graph can distinguish a directory from a list of files.
- The kind of a path is decided from the declaration alone, without inspecting the disk.
- Normal builds are unchanged.

### Directory Items

A directory is an item whose `PathKind` metadata is `Directory`.
`PathKind` accepts `File` and `Directory`, case-insensitively.
A directory includes all of its subdirectories.

When `PathKind` is not set, an item spec ending in `\` or `/` is a directory and any other item spec is a file.
An explicit `PathKind` takes precedence, and `PathKind="File"` on an item spec ending in a separator is an error.
Paths are resolved relative to the project directory.

`PathKind` has meaning only on items passed to `ComputeInputs` or `ComputeOutputs`.
Elsewhere, `PathKind` is ordinary metadata.

A string in `ComputeInputs` or `ComputeOutputs` is shorthand for items without metadata, so the trailing slash decides each path's kind:

```xml
<Target Name="Unpack" ComputeInputs="@(Archive)" ComputeOutputs="$(IntermediateOutputPath)unpacked\">
  <Unzip MSBuildPhase="Compute" SourceFiles="@(Archive)" DestinationFolder="$(IntermediateOutputPath)unpacked\" />
</Target>
```

Output paths, such as `OutDir`, `IntermediateOutputPath`, and `PublishDir`, end with a slash.
`MSBuild*` properties and NuGet package paths don't, so they need `PathKind` or `$([MSBuild]::EnsureTrailingSlash())`:

```xml
<ItemGroup>
  <ProtocToolsDir Include="$(PkgGrpc_Tools)" PathKind="Directory" />
</ItemGroup>

<Target Name="GenerateProto"
        ComputeInputs="@(Protobuf);@(ProtocToolsDir)"
        ComputeOutputs="$(IntermediateOutputPath)proto\">
  ...
</Target>
```

### Exclusions

`PathExclusions` metadata on a directory lists paths under it that the declaration doesn't cover.
It is a semicolon-separated list, so it can be built from items:

```xml
<ItemGroup>
  <OutDirExclusion Include="$(OutDir)publish\" />
  <OutDirExclusion Include="$(OutDir)$(TargetName).xml" />
  <CopyOutput Include="$(OutDir)" PathKind="Directory" PathExclusions="@(OutDirExclusion);$(OutDir)logs\" />
</ItemGroup>
```

Item references in metadata expand both during evaluation and in targets.
Exclusions are resolved relative to the project directory, like other paths; see [Open Questions](#open-questions).

Each exclusion's kind comes from its trailing slash, because metadata is a string.
An exclusion must be under its directory, and `PathExclusions` on a file is an error.

On an output, the node doesn't own an excluded path, and another node may produce it.
On an input, the node may not read an excluded path.

The name avoids confusion with the `Exclude` attribute, which removes whole items and can't remove a path from a directory item.

### Graph Semantics

Each declaration becomes an artifact of the node with its full path, its kind, and its exclusions with their kinds.

Outputs:

- A directory output gives the node every path under the directory except its exclusions.
- No other node may produce a path the node owns.
  Two nodes declaring the same directory output is a duplicate-producer error.
- A file or directory output under another node's directory output must be excluded by that directory.
- An output under a directory output of the same node is covered by the directory and is dropped.
- The executor may delete every path the node owns before running it.

Inputs:

- A file input depends on the node that produces the file or a directory containing it.
- A directory input depends on the node that produces the directory or a directory containing it, and on every node that produces a path under it that isn't excluded.
- A directory input with no producer and no produced paths under it is a source directory.
  The node may read any path under it, and all of them are part of the cache key.

With BuildXL, these map to the declarations in the [prototype table](#prototype); see [Open Questions](#open-questions) for exclusions on source directory inputs.

### Accepted Locations

Directory items are accepted in `ComputeInputs` and `ComputeOutputs` on targets and tasks.
Task-level attributes use the `Compute` prefix because names like `Outputs` collide with existing task parameters, such as `Exec.Outputs`.

Normal builds need `Inputs` and `Outputs` for incremental builds, so an SDK declares both.
This design proposes that precompute uses `Inputs` and `Outputs` when `ComputeInputs` and `ComputeOutputs` aren't specified, and that specifying them replaces `Inputs` and `Outputs`.
A union would add declarations that only normal builds need; for example, `GenerateBindingRedirects` lists `$(MSBuildAllProjects)` in `Inputs`.
The final rules belong to the compute-phase inputs and outputs design ([#15796](https://github.com/dotnet/msbuild/issues/15796)).

### Considerations

- **Non-Precompute Compatibility**: Normal builds are unchanged.
  `PathKind` and `PathExclusions` are ordinary metadata there, and no `.props` or `.targets` file in the .NET SDK uses either name.
- **Precompute Compatibility**: The kind of a path comes only from its declaration.
  A directory declared without a trailing slash or `PathKind` is a file, and reading under it is an undeclared access.
- **Escaping**: Declarations are unescaped once, like other paths, with no marker to strip.
- **Performance**: Declarations are read as items with metadata only during precompute.

## Alternatives Considered

- **`#dir` path suffix (prototype)**: Adds semantics inside strings, so every consumer must strip and unescape it, and the path can't be passed to tasks unchanged.
- **Boolean metadata such as `IsFile` or `IsFolder`, with optional `Pattern` metadata**: `PathKind` is this option as an enum, which leaves room for kinds such as non-recursive directories.
  A pattern such as `*.cs` was useful for C# `Compile` and `robocopy` in the prototype and can be added later.
- **Wildcards with `Exclude`**: Expanded from the disk, and the directory intent is lost after expansion.
- **Trailing slash only**: Kept as shorthand, but properties without a trailing slash need a way to declare a directory without rewriting the path.
- **Disk inspection**: The kind depends on the machine state, and precompute shouldn't observe output locations.

## Out of Scope

- Inferring exclusions from other nodes' outputs.
- Directories shared by several producers, such as BuildXL shared opaque directories.
- Non-recursive directories and directories filtered by a pattern, which could be added as new `PathKind` values or metadata.
- Detecting the kind of a source path from the disk ([#15810](https://github.com/dotnet/msbuild/issues/15810)).

## Open Questions

- **Base of exclusion paths**: Exclusions are project-relative, such as `PathExclusions="$(OutDir)publish\"`; is that acceptable?
  It matches other MSBuild paths and item references, and a mistaken short form like `publish\` resolves outside the directory and errors.
  Directory-relative (`PathExclusions="publish\"`) is shorter, but silently misresolves project-relative entries such as `$(OutDir)publish\`.
- **Opt-in boundary**: Whether directory semantics need an explicit opt-in to avoid applying them by accident, such as `<ItemGroup PathKind="Directory">` or a `PathKind` default in an `ItemDefinitionGroup`.
- **Exclusions on source directory inputs**: BuildXL seals a directory input that no node produces with `sealSourceDirectory`, which can filter files by name, such as `*.cs`, but can't exclude a subpath.
  The node could still read excluded paths, and they would count toward its cache key.
  `sealPartialDirectory` takes an exact file list, but building it means enumerating the directory during precompute.
  Exclusions on directories produced by other nodes only remove dependencies, which the graph handles.

## Differences from the Prototype

- `#dir`, `#!`, and `IsFile` are replaced by `PathKind`, a trailing slash, and `PathExclusions`.
- `PrecomputeInputs` and `PrecomputeOutputs` are replaced by `ComputeInputs` and `ComputeOutputs`.
- The kind of a path is never read from the disk.
