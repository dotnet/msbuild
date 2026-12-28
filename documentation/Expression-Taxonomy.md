# MSBuild Expansions

MSBuild expands strings according to a defined sequence of stages throughout various parts of the build process.

The core expansion pipeline is:

```text
Input -> Metadata? -> Properties? -> Items? -> Unescape?
```

Each expansion stage is optional and is enabled based on the situation.
The order of stages however is always retained: metadata, then property, then item order.

The following sections describe these mechanisms in detail:

1. **Strings**
   - [Literals](#literals)
   - [Escapes](#escapes)
2. **Metadata Expansion**
   - [Metadata](#metadata)
3. **Property Expansion**
   - [Properties](#properties)
   - [Property Functions](#property-functions)
   - [Registry Values](#registry-values)
4. **Item Expansion**
   - [Item Vectors](#item-vectors)
   - [Transforms](#transforms)
   - [Item Functions](#item-functions)
   - [Separators](#separators)

Conditions use these mechanisms as operands but have their own tokenizer and
grammar, described in [Conditions](#conditions).

The `Expander` class provides the core methods for performing these expansions.

## Expansion Contexts

A **metadata context** is the metadata table used to resolve a bare metadata
reference such as `%(M)`. No metadata context means bare metadata is not
permitted.

`M`, `P`, and `I` mean that metadata, property, and item expansion respectively
can occur in the scenario. `✓` marks an enabled stage.

| Scenario | M | P | I | Metadata Context |
|---|:-:|:-:|:-:|---|
| `<Project> -> <PropertyGroup> -> <PropertyName>` |  | ✓ |  | None |
| `<Import>: Project and Condition` |  | ✓ |  | None |
| `<ItemDefinitionGroup>: Condition` |  | ✓ |  | None |
| `<ItemDefinitionGroup> -> <ItemType>: Condition and Metadata` | ✓ | ✓ |  | Item Definition |
| `<Project> -> <ItemGroup> -> <ItemType>: Specifications and Conditions` |  | ✓ | ✓ | None |
| `<Project> -> <ItemGroup> -> <ItemType>: Metadata` | ✓ | ✓ | ✓ | Item Definition + Item Instance |
| `<UsingTask>: Attributes and Condition` |  | ✓ | ✓ | None |
| `<Target>: Condition and Dependencies` |  | ✓ | ✓ | None |
| `<Target>: Inputs, Outputs, and Returns` | ✓ | ✓ | ✓ | Item Batch |
| `<Target> -> <PropertyGroup> -> <PropertyName>` | ✓ | ✓ | ✓ | Item Batch |
| `<Target> -> <ItemGroup> -> <ItemType>: Specifications and Condition` | ✓ | ✓ | ✓ | Item Batch |
| `<Target> -> <ItemGroup> -> <ItemType>: Metadata` | ✓ | ✓ | ✓ | Item Definition + Item Batch |
| `<Target> -> <TaskName>` | ✓ | ✓ | ✓ | Item Batch |

### Metadata Contexts

Metadata contexts are composed from these sources:

- **Item Definition**: Custom metadata defined for an item type. Built-in metadata requiring a concrete item is unavailable.
- **Item Instance**: A concrete item's identity-derived built-in metadata and direct or copied metadata.
- **Item Batch**: Metadata values represented by the items participating in the current batch.
- **None**: Bare metadata is not permitted.

Metadata assigned earlier on the same item element is accumulated as an
additional overlay and is not named as a separate context source.

### XML Locations

In each example, `...` marks an expression-bearing location covered by that
scenario.

#### `<Project> -> <PropertyGroup> -> <PropertyName>`

The expression locations are the group condition, property condition, and
property value.

```xml
<Project>
  <PropertyGroup Condition="...">
    <PropertyName Condition="...">...</PropertyName>
  </PropertyGroup>
</Project>
```

#### `<Import>: Project and Condition`

The import path and condition are expressions.

```xml
<Project>
  <Import Project="..." Condition="..." />
</Project>
```

#### `<ItemDefinitionGroup>: Condition`

The group condition is an expression.

```xml
<Project>
  <ItemDefinitionGroup Condition="...">
    <ItemType />
  </ItemDefinitionGroup>
</Project>
```

#### `<ItemDefinitionGroup> -> <ItemType>: Condition and Metadata`

The item-definition condition, metadata conditions, and metadata values are
expressions.

```xml
<Project>
  <ItemDefinitionGroup>
    <ItemType Condition="...">
      <MetadataName Condition="...">...</MetadataName>
    </ItemType>
  </ItemDefinitionGroup>
</Project>
```

#### `<Project> -> <ItemGroup> -> <ItemType>: Specifications and Conditions`

The item-group and item conditions and the include, exclude, update, and remove
specifications are expressions.

```xml
<Project>
  <ItemGroup Condition="...">
    <ItemType Include="..." Exclude="..." Condition="..." />
    <ItemType Update="..." Condition="..." />
    <ItemType Remove="..." Condition="..." />
  </ItemGroup>
</Project>
```

#### `<Project> -> <ItemGroup> -> <ItemType>: Metadata`

Metadata conditions and values are expressions.

```xml
<Project>
  <ItemGroup>
    <ItemType Include="...">
      <MetadataName Condition="...">...</MetadataName>
      <LaterMetadata>%(MetadataName)</LaterMetadata>
    </ItemType>
  </ItemGroup>
</Project>
```

#### `<UsingTask>: Attributes and Condition`

The task name, assembly, task factory, runtime, architecture, and condition
attributes are expressions.

```xml
<Project>
  <UsingTask
    TaskName="..."
    AssemblyFile="..."
    TaskFactory="..."
    Runtime="..."
    Architecture="..."
    Condition="..." />
  <UsingTask
    TaskName="..."
    AssemblyName="..."
    Condition="..." />
</Project>
```

#### `<Target>: Condition and Dependencies`

The target condition and dependency attributes are expressions.

```xml
<Project>
  <Target
    Name="TargetName"
    Condition="..."
    DependsOnTargets="..."
    BeforeTargets="..."
    AfterTargets="..." />
</Project>
```

#### `<Target>: Inputs, Outputs, and Returns`

The target inputs, outputs, and returns attributes are expressions.

```xml
<Project>
  <Target
    Name="TargetName"
    Inputs="..."
    Outputs="..."
    Returns="..." />
</Project>
```

#### `<Target> -> <PropertyGroup> -> <PropertyName>`

The group condition, property condition, and property value are expressions.

```xml
<Target Name="TargetName">
  <PropertyGroup Condition="...">
    <PropertyName Condition="...">...</PropertyName>
  </PropertyGroup>
</Target>
```

#### `<Target> -> <ItemGroup> -> <ItemType>: Specifications and Condition`

The item-group and item conditions and the include, exclude, and remove
specifications are expressions.

```xml
<Target Name="TargetName">
  <ItemGroup Condition="...">
    <ItemType Include="..." Exclude="..." Condition="..." />
    <ItemType Remove="..." Condition="..." />
    <ItemType Condition="..." />
  </ItemGroup>
</Target>
```

#### `<Target> -> <ItemGroup> -> <ItemType>: Metadata`

Metadata conditions and values are expressions.

```xml
<Target Name="TargetName">
  <ItemGroup Condition="...">
    <ItemType Include="...">
      <MetadataName Condition="...">...</MetadataName>
      <LaterMetadata>%(MetadataName)</LaterMetadata>
    </ItemType>
  </ItemGroup>
</Target>
```

#### `<Target> -> <TaskName>`

Task parameter attributes, `Condition`, `ContinueOnError`, and the nested
`Output` attributes and conditions are expressions.

```xml
<Target Name="TargetName">
  <TaskName
    ParameterName="..."
    Condition="..."
    ContinueOnError="...">
    <Output
      TaskParameter="..."
      ItemName="..."
      Condition="..." />
    <Output
      TaskParameter="..."
      PropertyName="..."
      Condition="..." />
  </TaskName>
</Target>
```

Key source:

- Evaluation caller choices in `Evaluator`
- Target condition, dependencies, and batching in `TargetEntry`
- Task batching and conditions in `TaskBuilder`
- Target property mutations in `PropertyGroupIntrinsicTask`
- Target item mutations in `ItemGroupIntrinsicTask`

## Syntax Mechanisms

### Strings

Literals and escapes are present throughout the pipeline. They are not separate
expansion stages: literal text survives enabled stages unchanged, while escaping
protects syntax and delimiters until the appropriate caller boundary.

#### Literals

Literal text is any content not consumed as a well-formed expansion construct by
the active parser.

```text
hello
bin\Debug\net10.0
prefix-$(Configuration)-suffix
```

Literal text can contain characters that are special in another layer:

- XML entities are decoded by the XML parser before MSBuild expansion.
- `%HH` sequences are decoded only when the caller unescapes.
- semicolons are ordinary characters until a caller tokenizes a list.
- quote characters are ordinary except in property-function arguments, item
  transforms and separators, and conditions.

Malformed marker-like text is context-dependent. A scanner can leave it literal,
or a stricter caller such as the condition parser can report an invalid project.

Literal processing is deterministic string processing. Any external behavior
comes from the caller that later interprets the expanded text, not from the
literal mechanism itself.

#### Escapes

MSBuild escaping uses `%HH`, where `HH` is a two-digit hexadecimal character
value. The engine's escaping routine escapes:

```text
% * ? @ $ ( ) ; '
```

Examples:

```text
%3B -> ;
%24 -> $
%40 -> @
%25 -> %
%253B -> %3B
```

Every valid `%HH` sequence is decoded by `UnescapeAll`; invalid or incomplete
sequences remain text. Escaping protects syntax and delimiters until the correct
consumer boundary. In particular, `%3B` must remain one data character until
after semicolon list tokenization.

Source and tests:

- `EscapingUtilities`
- `EscapingUtilities_Tests`

### Metadata Expansion

The metadata stage is the first optional expansion stage. It expands metadata
outside item vectors and metadata in item-vector separators. Metadata inside a
quoted item transform remains untouched until the item stage, where it is
expanded once per source item.

#### Metadata

Unqualified syntax:

```text
%(MetadataName)
```

Qualified syntax:

```text
%(ItemType.MetadataName)
```

Resolution uses the caller's metadata table. Missing metadata contributes an
empty string.

Metadata references have two roles:

1. value expansion against a current item, definition, or batch metadata table;
2. batch declaration when metadata appears outside an item transform in a
   target, task, or intrinsic-task parameter set.

Qualified and unqualified batching semantics differ:

- `%(A.M)` identifies item type `A`, implicitly consumes it, and permits missing
  values as blank;
- `%(M)` applies to consumed item lists and requires every consumed item to have
  `M`;
- unqualified metadata with no identifiable consumed item type is invalid.

Metadata inside a quoted transform is per-source-item transform data and does
not declare outer batching. Metadata inside an item-vector separator is outside
the transform and can declare batching.

Metadata names and values are open data, but their sources and lookup behavior
are bounded.

##### Metadata Sources

| Source | Contents | Resolution Behavior |
|---|---|---|
| Item Definition | Custom metadata defaults defined for an item type in `ItemDefinitionGroup`. | Used when an item instance does not provide a direct or built-in value. |
| Item Instance | Direct or copied custom metadata plus built-in metadata derived from the concrete item. Direct metadata can originate in project XML, SDK resolver or host APIs, target item mutations, or task outputs and task-written items. | Direct metadata is checked first, followed by built-in metadata. |
| Item Batch | Metadata values represented by the items participating in the current batch. | Supplies the qualified or unqualified metadata values used while expanding a batched expression. |
| Element Overlay | Metadata assigned earlier on the same item element. | Makes earlier metadata values available to later metadata conditions and values on that element. |
| Missing metadata | No direct, built-in, or definition value. | Expands to empty. |

Definition-object lookup order is direct metadata, built-in metadata, then item
definition metadata. Item-definition values containing built-in metadata can be
expanded against the concrete item when read.

Source:

- `Expander.MetadataExpander`
- `ExpressionShredder.GetReferencedItemNamesAndMetadata`
- `BatchingEngine`
- `ProjectItem.GetMetadataValueEscaped`
- `Evaluator.EvaluateItemDefinitionElement`
- Cross-task-host tests in `TaskParameter_Tests`

##### Built-In Metadata

The exact built-in item metadata list is:

- `FullPath`
- `RootDir`
- `Filename`
- `Extension`
- `RelativeDir`
- `Directory`
- `RecursiveDir`
- `Identity`
- `ModifiedTime`
- `CreatedTime`
- `AccessedTime`
- `DefiningProjectFullPath`
- `DefiningProjectDirectory`
- `DefiningProjectName`
- `DefiningProjectExtension`

Dependency distinctions:

- `Identity`, `Filename`, `Extension`, and `RelativeDir` derive from item data;
- `FullPath`, `RootDir`, and `Directory` also depend on a base directory;
- `RecursiveDir` depends on the original wildcard and matched identity;
- `ModifiedTime`, `CreatedTime`, and `AccessedTime` query the filesystem on each
  read and are deliberately not cached;
- `DefiningProject*` depends on the item's originating project path.

Source:

- `ItemSpecModifiers.All`
- `ItemSpecModifiers.GetItemSpecModifier`
- `BuiltInMetadata`

### Property Expansion

The property stage expands plain property references, property functions, and
registry values. It runs after enabled metadata expansion and before enabled
item expansion.

#### Properties

Basic syntax:

```text
$(PropertyName)
```

Resolution is case-insensitive through the caller's property provider. A defined
property contributes its escaped value. An ordinary undefined property
contributes an empty string and is tracked as an uninitialized read.

```text
$(Configuration)
$(PATH)
$(MSBuildProjectFullPath)
$(GeneratedByPriorTask)
```

The syntax does not encode the property's provenance. Property names and values
are open data, but the ways a property can enter or change the active property
state are bounded.

##### Property Sources

| Source | Description | Representative Examples |
|---|---|---|
| Engine built-in or reserved | Added by MSBuild from project, tool, process, and configuration context. | `MSBuildProjectFullPath`, `MSBuildToolsPath`, `MSBuildNodeCount`. |
| Location-synthesized reserved | Computed during lookup from the current project or import element location rather than stored. | `MSBuildThisFileFullPath`, `MSBuildThisFileDirectory`. |
| Environment-derived | Valid environment variable names imported during evaluation pass 0, plus environment-derived defaults synthesized by MSBuild. | `PATH`, `TEMP`, `LocalAppData`, `MSBuildExtensionsPath`. |
| Toolset or subtoolset | Loaded from the selected toolset and subtoolset. | Toolset properties, `VisualStudioVersion`. |
| Host or API global | Supplied through `ProjectCollection`, `BuildRequestData`, project construction, or another host API as global properties. | `Configuration=Release`. |
| Command-line global | `/p:` or an equivalent command-line property; semantically global but source-tracked separately. | `/p:Configuration=Release`. |
| Project or import XML | Authored in the root project, explicit imports, implicit SDK imports, generated projects, or imported targets. | `<OutputPath>bin</OutputPath>`. |
| SDK-resolver generated | Returned in `SdkResult.PropertiesToAdd`, then represented as an ephemeral generated project evaluated before SDK path imports. | Resolver-selected SDK facts. |
| Engine-generated nonreserved | Created by evaluator logic but not protected by the reserved-name set. | `MSBuildAllProjects`, file and semantic version properties. |
| Host or API local mutation | Set or changed on a `Project` or `ProjectInstance` outside initial global-property state. | A local property changed between requests. |
| Target property mutation | Produced by an in-target `<PropertyGroup>` and propagated through the target lookup. | `<P>@(CurrentItems)</P>`. |
| Task output property | Produced by `<Output PropertyName=...>` after task execution. | Generated output path or count. |
| Task-status reserved property | Updated by the engine after each task attempt. | `MSBuildLastTaskResult`. |
| Undefined | No source currently defines the name. | `$(NeverDefined)`. |

Initial evaluation precedence is:

1. built-ins;
2. environment;
3. toolset;
4. globals.

Project and import properties are then evaluated, but a global property cannot
normally be overridden unless it is explicitly treated as local.

Source:

- `Expander.PropertyExpander.LookupProperty`
- `Evaluator.AddBuiltInProperties`
- `Utilities.GetEnvironmentProperties`
- `Evaluator.AddToolsetProperties` and `Evaluator.AddGlobalProperties`
- Property source tracking in `PropertyTrackingEvaluatorDataWrapper`
- SDK resolver injection in `Evaluator`
- Target mutation in `PropertyGroupIntrinsicTask`
- Task outputs in `TaskExecutionHost`

##### Reserved Properties

The exact reserved property set is implemented by
`ReservedPropertyNames`.

Project context:

- `MSBuildProjectDirectory`
- `MSBuildProjectDirectoryNoRoot`
- `MSBuildProjectFile`
- `MSBuildProjectExtension`
- `MSBuildProjectFullPath`
- `MSBuildProjectName`
- `MSBuildProjectDefaultTargets`

Current project or import file context:

- `MSBuildThisFile`
- `MSBuildThisFileName`
- `MSBuildThisFileFullPath`
- `MSBuildThisFileExtension`
- `MSBuildThisFileDirectory`
- `MSBuildThisFileDirectoryNoRoot`

These are synthesized from the current element's source file during lookup and
can differ for identical text in different imports.

Tool, process, and configuration context:

- `MSBuildBinPath`
- `MSBuildToolsPath`
- `MSBuildToolsVersion`
- `MSBuildRuntimeType`
- `MSBuildStartupDirectory`
- `MSBuildNodeCount`
- `MSBuildProgramFiles32`
- `MSBuildAssemblyVersion`
- `MSBuildVersion`
- `MSBuildInteractive`
- `MSBuildDisableFeaturesFromVersion`

Execution result:

- `MSBuildLastTaskResult`

`MSBuildLastTaskResult` is initially absent and is updated after task execution,
so its value can depend on prior target execution.

##### Engine-Populated Properties

Important engine-populated but intentionally nonreserved properties include:

- `MSBuildExtensionsPath`
- `MSBuildExtensionsPath32`
- `MSBuildExtensionsPath64`
- `MSBuildUserExtensionsPath`
- `LocalAppData`
- `MSBuildFileVersion`
- `MSBuildSemanticVersion`
- `OS`
- `MSBuildFrameworkToolsRoot`
- `MSBuildAllProjects`
- `VisualStudioVersion`

These names are handled by engine or toolset logic but remain within the property
source categories above.

##### Runtime Behavior

A plain property lookup is effect-free, but the value can reflect:

- environment or tool installation state;
- project and import selection;
- host-supplied configuration;
- SDK resolver output;
- earlier target mutations;
- earlier task outputs or task status.

The property mechanism is therefore bounded even when the value's source or
runtime dependency is external.

#### Property Functions

Property functions are one bounded syntax mechanism with several forms.

##### Instance Functions

```text
$(PropertyName.Member(args))
$(PropertyName.Member(args).NextMember(args))
```

The initial receiver is normally the property's string value. Chained calls can
carry a typed return value as the receiver for the next member.

```text
$(Configuration.ToUpperInvariant())
$(PathValue.Substring(3).ToLowerInvariant())
```

##### Static Functions

```text
$([TypeName]::Member(args))
$([TypeName]::new(args))
```

```text
$([System.Math]::Max(1, 2))
$([System.Version]::new('1.2.3'))
```

##### MSBuild Functions

```text
$([MSBuild]::Function(args))
```

`MSBuild` maps to the internal `IntrinsicFunctions` type.

The intrinsic functions are:

Arithmetic and bitwise:

- `Add`
- `Subtract`
- `Multiply`
- `Divide`
- `Modulo`
- `BitwiseOr`
- `BitwiseAnd`
- `BitwiseXor`
- `BitwiseNot`
- `LeftShift`
- `RightShift`
- `RightShiftUnsigned`

Escaping, conversion, hashing, and value selection:

- `Escape`
- `Unescape`
- `ValueOrDefault`
- `ConvertToBase64`
- `ConvertFromBase64`
- `StableStringHash`
- `SubstringByAsciiChars`

Registry:

- `GetRegistryValue`
- `GetRegistryValueFromView`

Path and filesystem:

- `MakeRelative`
- `GetDirectoryNameOfFileAbove`
- `GetPathOfFileAbove`
- `EnsureTrailingSlash`
- `NormalizeDirectory`
- `NormalizePath`
- `FileExists`
- `DirectoryExists`

Host, runtime, operating system, and tool discovery:

- `DoesTaskHostExist`
- `IsOSPlatform`
- `IsOsUnixLike`
- `GetCurrentToolsDirectory`
- `GetToolsDirectory32`
- `GetToolsDirectory64`
- `GetMSBuildSDKsPath`
- `GetVsInstallRoot`
- `GetProgramFiles32`
- `GetMSBuildExtensionsPath`
- `IsRunningFromVisualStudio`

Version, framework, platform, and feature logic:

- `VersionEquals`
- `VersionNotEquals`
- `VersionGreaterThan`
- `VersionGreaterThanOrEquals`
- `VersionLessThan`
- `VersionLessThanOrEquals`
- `GetTargetFrameworkIdentifier`
- `GetTargetFrameworkVersion`
- `IsTargetFrameworkCompatible`
- `GetTargetPlatformIdentifier`
- `GetTargetPlatformVersion`
- `FilterTargetFrameworks`
- `AreFeaturesEnabled`
- `CheckFeatureAvailability`

Build-check registration:

- `RegisterBuildCheck`

Internal test hook:

- `__GetListTest`

Source:

- `IntrinsicFunctions`

##### Nested Functions

Property-function arguments can contain nested property expressions. If one
whole argument is a property function returning a non-string value, the typed
value can be preserved for overload binding.

```text
$([System.Version]::new($(VersionText)).Equals(
    $([System.Version]::new($(VersionText)))))
```

##### Indexers and Chains

The property body parser supports indexers and further member access after a
property or function result:

```text
$(Property[index])
$([Type]::Function(...).Property.Member(...))
```

Each next member binds against the runtime type of the preceding result.

##### Arguments and Conversion

Function arguments recognize single quote, double quote, and backtick quoting.
Nested `$()` expressions are scanned atomically. Binding is case-insensitive and
public-only. The implementation uses:

1. optimized well-known-function execution;
2. reflection binding;
3. fallback overload selection and invariant-culture conversion;
4. enum parsing and selected special conversions.

Collection results are converted to escaped semicolon-delimited strings.
Dictionaries become escaped `key=value` elements.

Source and tests:

- `Expander.PropertyExpander.ExpandPropertyBody`
- `Expander.Function.ExtractPropertyFunction`
- `Expander.Function.Execute`
- `PropertyValueConverter`
- Nested and chained tests in `Expander_Tests`

##### Allowed .NET Functions

Invocation of an allowed public C#/.NET member is one bounded mechanism.

The following are distinct:

- the invocation mechanism;
- the selected type and member;
- the behavior and effects of the invoked code;
- the returned value.

The mechanism and allowlisting policy are enumerable. Invoked behavior can be
open-ended: code can read external state, be nondeterministic, allocate objects,
throw, or, under permissive configurations, perform side effects.

The curated static-call surface has two forms.

Whole-type entries permit public static members on:

- `[MSBuild]` or `IntrinsicFunctions`;
- `System.Byte`, `Char`, `Convert`, `DateTime`, `DateTimeOffset`, `Decimal`,
  `Double`, `Enum`, `Guid`, `Int16`, `Int32`, `Int64`, `UInt16`, `UInt32`,
  `UInt64`, `SByte`, `Single`, `Math`, and `TimeSpan`;
- `System.String` and `StringComparer`;
- `System.IO.Path`;
- `System.Text.RegularExpressions.Regex`;
- `System.Uri`, `UriBuilder`, and `Version`;
- `System.Runtime.InteropServices.RuntimeInformation` and `OSPlatform`;
- `System.OperatingSystem`;
- `Microsoft.Build.Utilities.ToolLocationHelper`.

Member-specific entries permit selected members on:

- `System.Environment`;
- `System.IO.Directory`;
- `System.IO.File`;
- `System.Globalization.CultureInfo`;
- the `new` constructors for `DirectoryInfo`, `FileInfo`, and `CultureInfo`.

Restricted instance chains permit primitive, enum, array, value/text, date/time,
URI, version, globalization, regex-result, and selected read-only
`FileSystemInfo` receiver surfaces.

In untrimmed builds,
`MSBUILDENABLEALLPROPERTYFUNCTIONS=1` or the matching AppContext switch permits
runtime type probing beyond the curated static allowlist. Instance member chains
are separately controlled by `PropertyFunctionReceiver`, change waves, and
feature switches. Binding remains public-only.

Source:

- `AvailableStaticMethods.InitializeAvailableMethods`
- `Expander.Function.IsStaticMethodAvailable` and `Expander.Function.IsInstanceMethodAvailable`
- `PropertyFunctionReceiver`
- `FeatureSwitches`

##### Runtime Behavior

The property-function mechanism includes both pure and externally stateful
operations.

Examples of nondeterministic or external behavior include:

```text
$([System.DateTime]::Now)
$([System.Guid]::NewGuid())
$([System.Environment]::GetEnvironmentVariable('X'))
$([System.IO.File]::ReadAllText('input.txt'))
$([MSBuild]::FileExists('input.txt'))
$([MSBuild]::GetRegistryValue(...))
```

The intrinsic function list is also not a purity guarantee. It includes
filesystem, registry, host-installation, operating-system, feature-state, and
logging or registration behavior.

#### Registry Values

Registry lookup is a special property-body form:

```text
$(Registry:HKEY_LOCAL_MACHINE\Software\Vendor\Key@ValueName)
$(Registry:HKEY_LOCAL_MACHINE\Software\Vendor\Key)
```

The `@ValueName` portion is optional; omission requests the default value.
Escaping is required for ambiguous literal `@` characters. Behavior is
platform-dependent; .NET MSBuild returns empty or default behavior where the
registry is unavailable.

The intrinsic functions `GetRegistryValue` and `GetRegistryValueFromView` are the
property-function form of registry access.

Registry syntax is bounded, but the keys, values, and machine registry state are
open data and external runtime dependencies.

Source:

- `Expander.PropertyExpander.TryExpandRegistryValue`
- `IntrinsicFunctions.GetRegistryValue` and `IntrinsicFunctions.GetRegistryValueFromView`

### Item Expansion

The item stage expands item vectors after enabled metadata and property
expansion. Transforms, item functions, separators, and transform-local metadata
are all part of item-vector expansion.

#### Item Vectors

Base syntax:

```text
@(ItemType)
```

Full syntax:

```text
@(ItemType -> Transform1 -> Transform2, 'separator')
```

Whitespace is accepted around the item name, arrows, transforms, comma, and
separator. A vector can expand:

- to a scalar string joined by the default `;` or explicit separator;
- to structured items when the caller requests itemization;
- to an empty string or list when no items exist.

When itemizing, the expression must be exactly one item-vector expression. An
item vector embedded in surrounding literal text cannot be converted directly
to an item list.

Item type names and identities are open data, but the ways items enter or change
the active item state are bounded.

##### Item Sources

| Source | Description | Representative Examples |
|---|---|---|
| Evaluation XML literal include | A literal or filespec fragment in an item `Include`. | `<Compile Include="Program.cs" />`. |
| Evaluation XML glob include | A wildcard include enumerated against the filesystem, with excludes. | `<Compile Include="**\*.cs" Exclude="obj\**" />`. |
| Evaluation item-reference include | Copies or derives from an already evaluated item list, optionally through transforms or functions. | `<All Include="@(Compile)" />`. |
| Evaluation update | Selects existing items and replaces or adds metadata on cloned items. | `<Compile Update="Generated.cs">...`. |
| Evaluation remove | Removes existing items by item spec, glob, referenced items, or metadata matching. | `<Compile Remove="obj\**" />`. |
| SDK-resolver generated | Returned through `SdkResult.ItemsToAdd`, including resolver-supplied metadata. | A resolver-generated workload item. |
| Engine-synthesized | Created by evaluator features. | `MSBuildImportedProject`, `MSBuildItemGlob`. |
| Generated project or metaproject XML | Created by solution generation or another engine component, then evaluated using ordinary item semantics. | Generated `ProjectReference`. |
| Host or API-created | Added through project or project-instance APIs. | `ProjectInstance.AddItem`. |
| Target item add | Produced by an in-target `<ItemGroup Include=...>`. | A target-generated source list. |
| Target item modify | Existing current-lookup items modified during target execution. | Metadata update, keep, or remove. |
| Target item remove | Existing current-lookup items removed during target execution. | `Remove`, optionally `MatchOnMetadata`. |
| Task output item | Produced by `<Output ItemName=...>` after task execution; task identity and metadata are copied. | A compiler-generated file item. |
| Transform result | Transient derived identities or items produced while expanding a vector. | `@(Compile->'%(FullPath)')`. |
| Batch-filtered view | Batch-specific view of existing item lists, grouped by consumed metadata values. | Current `@(Compile)` inside one `%(Culture)` batch. |
| Undefined or empty item type | No current items of that type. | `@(NeverDefined)`. |

Evaluation include processing is:

1. expand properties;
2. split the semicolon list;
3. copy an exact item-vector expression or treat the fragment as a filespec;
4. expand filesystem globs;
5. apply excludes;
6. decorate items with metadata.

Source:

- `ExpressionShredder.TryParseItemVectorExpression`
- `Expander.ItemExpander.ExpandSingleItemVectorExpressionIntoItems`
- `Evaluator.CreateItemsFromInclude`
- `LazyItemEvaluator.IncludeOperation`
- `LazyItemEvaluator.UpdateOperation`
- `LazyItemEvaluator.RemoveOperation`
- Target mutation in `ItemGroupIntrinsicTask`

##### Engine-Synthesized Items

`MSBuildImportedProject`, enabled by
`MSBuildProvideImportedProjects=true`, has:

- the imported project full path as identity;
- `ImportingProjectPath` metadata for the file containing the import;
- `Sdk` metadata for SDK-resolved imports.

`MSBuildItemGlob`, enabled by
`MSBuildProvideItemGlobs=<item types>`, has:

- the source item type as identity;
- `Include` metadata for preserved include glob patterns;
- `Exclude` metadata for applicable excludes;
- `Remove` metadata for applicable removes.

Source:

- `Microsoft.Build.Framework.Constants`
- `Evaluator.SynthesizeImportedProjectItems`
- `Evaluator.SynthesizeItemGlobItems`

Other well-known item types such as `ProjectReference` are ordinary item-vector
data to the expression engine, even when graph, solution, SDK, or target logic
assigns them special meaning.

##### Reserved XML Names

The following names cannot be used as property or item names because they
conflict with the project XML grammar:

- `VisualStudioProject`
- `Target`
- `PropertyGroup`
- `Output`
- `ItemGroup`
- `UsingTask`
- `ProjectExtensions`
- `OnError`
- `ImportGroup`
- `Choose`
- `When`
- `Otherwise`

Source:

- `XMakeElements.ReservedItemNames`

##### Runtime Behavior

Plain item-vector lookup reads current item state. Additional behavior depends on
the item source and caller:

- globs and excludes read filesystem state;
- target item groups observe prior target mutations;
- task output items depend on executed task code;
- batch-filtered views depend on consumed metadata values;
- scalarization and itemization preserve different structures.

#### Transforms

Quoted transform syntax:

```text
@(Compile->'%(Filename).obj')
@(Items->'literal')
```

A quoted transform runs once per input item. It can contain:

- literal text;
- unqualified metadata references;
- built-in metadata references.

Qualified metadata such as `%(Other.Identity)` is not allowed inside a quoted
transform. Empty transform output has caller-specific handling: string
expansion can preserve delimiter positions, while itemization can omit null
entries unless correlation is requested.

Transforms read the current source item's identity and metadata. They are
deterministic over that source state except where the referenced built-in
metadata itself depends on directory or filesystem state.

Source:

- `Expander.ItemExpander.Transforms.ExpandQuotedExpressionFunction`

#### Item Functions

Function-transform syntax:

```text
@(Items->Count())
@(Items->WithMetadataValue('Culture', 'en-US'))
@(Items->Filename())
@(Items->ToUpperInvariant())
```

The exact dispatch categories are:

1. Built-in item functions:
   - `Count`
   - `Exists`
   - `Combine`
   - `GetPathsOfAllDirectoriesAbove`
   - `DirectoryName`
   - `Metadata`
   - `DistinctWithCase`
   - `Distinct`
   - `Reverse`
   - `ExpandQuotedExpressionFunction`
   - `ExecuteStringFunction`
   - `ClearMetadata`
   - `HasMetadata`
   - `WithMetadataValue`
   - `WithoutMetadataValue`
   - `AnyHaveMetadataValue`
2. Derivable built-in item metadata used as a function, such as `Filename()`.
3. Fallback invocation of a public `System.String` instance function against the
   current transformed identity.

Functions can:

- aggregate with `Count` or `AnyHaveMetadataValue`;
- filter with `Exists` or metadata predicates;
- reorder or deduplicate;
- project identity or metadata;
- manipulate paths;
- clear metadata;
- execute string methods.

Most functions are deterministic over the current item state. `Exists` reads the
filesystem. Path functions and built-in metadata functions can depend on project,
working-directory, operating-system, or filesystem context. Metadata predicates
depend on current direct, built-in, definition, task-produced, or target-mutated
metadata.

Source:

- Dispatch table in `Expander.ItemExpander`
- Implementations in `Expander.ItemExpander.Transforms`
- `Expander.ItemExpander.Transforms.ExecuteStringFunction`
- `Expander.ItemExpander.Transforms.HasMetadata`
- `Expander.ItemExpander.Transforms.WithMetadataValue`
- `Expander.ItemExpander.Transforms.WithoutMetadataValue`
- `Expander.ItemExpander.Transforms.AnyHaveMetadataValue`

#### Separators

An item-vector separator is part of the vector:

```text
@(Items, ', ')
@(Items->'%(Identity)', '')
```

The separator:

- must be single-quoted in item-vector syntax;
- can contain multiple characters;
- can be empty;
- can contain metadata references expanded outside transform semantics;
- replaces the default semicolon when producing a scalar.

Separately, many callers interpret an expanded expression as a semicolon list.
`ExpressionShredder.SplitSemiColonSeparatedList` excludes semicolons inside
well-formed item vectors, transforms, and separators, and discards empty
fragments after trimming. Escaped `%3B` remains data because tokenization occurs
before final unescaping.

Separator and tokenization behavior is deterministic string processing. The
values being joined can still have external or execution-dependent provenance.

Source and tests:

- `ExpressionShredder.SplitSemiColonSeparatedList`
- `ExpressionShredder_Tests`

## Conditions

Conditions use a separate parser whose operands can contain the expansion
mechanisms described above. The condition grammar is parsed first; when an
operand is expanded, its enabled stages still run in metadata, property, then
item order.

### Tokenization and Grammar

The condition scanner tokenizes the original condition before expanding its
property, item, or metadata operands. The parser then builds an expression tree
that retains expandable operand text. Expansion occurs later, as the evaluator
needs each operand.

The bounded condition grammar includes:

- quoted strings;
- simple strings;
- decimal numbers;
- hexadecimal numbers;
- property, item, and metadata operands where permitted;
- unary `!`;
- `==`, `!=`, `<`, `>`, `<=`, `>=`;
- `And` and `Or`;
- parentheses;
- comma-separated function arguments;
- condition functions `Exists(...)` and `HasTrailingSlash(...)`.

A simplified grammar is:

```text
Condition  := OrExpression
OrExpression
           := AndExpression ('Or' AndExpression)*
AndExpression
           := RelationalExpression ('And' RelationalExpression)*
RelationalExpression
           := Factor [('==' | '!=' | '<' | '>' | '<=' | '>=') Factor]
Factor     := String
           | Number
           | Property
           | ItemVector
           | Metadata
           | Function
           | '(' Condition ')'
           | '!' Factor
```

The parser preserves historical behavior in which whitespace is not required
around `And` or `Or`. It warns when `And` and `Or` are mixed without explicit
grouping.

### Operand Expansion

Each condition context determines which operand mechanisms are permitted.
Properties are always available to current callers; item vectors and custom or
built-in metadata are enabled only in contexts that support them. When an
operand is expanded, the enabled mechanisms retain metadata, then property, then
item order.

Important context differences include:

- import and property conditions allow properties only;
- item conditions can use properties and current item state;
- target conditions allow properties and item vectors but reject metadata
  outside transforms;
- task conditions allow properties, items, and metadata per task batch.

Condition quoting is distinct from property-function quoting. The condition
scanner's quoted string form is single-quoted. Expandable content inside that
string remains one token and is expanded by the condition evaluation state.

### Functions

`Exists(argument)`:

- expands the argument to a task-item/file list;
- resolves relative paths against the condition evaluation directory;
- returns true only when every expanded path exists in the loaded-project cache
  or filesystem;
- returns false for an empty list or relevant invalid-path failures.

`HasTrailingSlash(argument)`:

- expands the argument as a scalar;
- returns true when its final character is a directory separator or backslash;
- does not access the filesystem.

Other function names are rejected by the condition parser/evaluator. Property
functions inside a condition operand remain property functions and are governed
by the property-function rules above.

### Evaluation

A final condition must evaluate to boolean. Comparison behavior includes:

- equality and inequality attempting numeric, boolean, then string comparison;
- ordering comparisons supporting numeric and version forms;
- short-circuit evaluation for `And` and `Or`;
- an empty-condition value meaning true;
- optimized empty-string comparisons that can avoid fully expanding large item
  lists;
- a compatibility rule that treats `$(MSBuildToolsVersion)` value `Current` as
  the current Visual Studio version for numeric and version comparison.

Condition evaluation caches parsed trees by condition text and parser options.
Expandable string-node values are cached for one evaluation so repeated
comparisons do not repeatedly expand the same operand.

Source:

- `ParserOptions` and `Parser`
- `Scanner`
- `ConditionEvaluator`
- `FunctionCallExpressionNode.BoolEvaluate` for `Exists` and `HasTrailingSlash`
- `MultipleComparisonNode`
- `NumericComparisonExpressionNode`
- `StringExpressionNode`
