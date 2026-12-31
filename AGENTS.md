# Agent Instructions

MSBuild is the build engine behind .NET and Visual Studio. Small behavior changes can break a huge number of builds, and the engine is performance-critical. When goals conflict, prefer: correct and compatible, then fast, then tidy.

## Rules that are expensive to miss

1. **Think very carefully before MSBuild reports a new warning or error to its users.** Many of them build with `/WarnAsError`, so a new warning on a project that builds cleanly today breaks that build, however helpful the message is. By default, do not add one to existing behavior. New opt-in features are the exception: diagnose liberally there. For this or any other visible behavior change, read the `assessing-breaking-changes` and `changewaves` skills first.
2. **Do not change `global.json`, `NuGet.config`, or anything under `eng/common/` unless the user asked for it.** `eng/common/` is overwritten by dependency updates. Never add an external package feed.
3. **Do not edit `artifacts/` or `.dotnet/`.** They are generated.
4. **Do not edit `src/MSBuildTaskHost/` unless the task requires it.** It targets .NET Framework 3.5 and has its own `AGENTS.md`.
5. **Keep the diff scoped to the task.** Use modern C# in code you write; do not restyle code you are not otherwise changing.

## Setup: use the repo's SDK

`global.json` pins an SDK that is usually not installed machine-wide, so plain `dotnet` often fails with "The .NET SDK could not be found". In a new clone or worktree, install it into `.dotnet/` once (about 30 seconds):

```powershell
.\eng\common\dotnet.cmd --version   # macOS/Linux: ./eng/common/dotnet.sh --version
```

You can then run tests right away; they do not need a full build first.

| | Windows | macOS/Linux |
|---|---|---|
| Full build (about 3 minutes; allow 10, do not cancel) | `.\build.cmd -v quiet` | `./build.sh -v quiet` |
| Repo SDK, for building and testing this repo | `.\.dotnet\dotnet.exe` | `./.dotnet/dotnet` |
| Bootstrap, for running the MSBuild you just built | `.\artifacts\bin\bootstrap\core\dotnet.exe` | `./artifacts/bin/bootstrap/core/dotnet` |

If the install succeeds but there is no `.dotnet/`, the pinned SDK is installed machine-wide; use `dotnet`.

Commands below use the Windows form. On macOS/Linux, substitute the paths from the table.

## What to run before you finish

Do every row that matches your change. One full build covers all rows that ask for it.

| You changed | Run |
|---|---|
| Only Markdown or comments | Nothing. Check links and commands you edited. |
| C# code | The affected tests (below), without `-f`, so every target framework runs. |
| `.targets`, `.props`, or anything a user's build would notice | The affected tests, then a full build, then build a small project with the bootstrap. |
| Public API | The affected tests, then a full build, which validates API compatibility. |
| `.resx` strings | A full build, which updates the `.xlf` files. Commit those; do not edit them by hand. |
| Code shared across projects (`src/Shared/`, `src/Framework/`) or a broad engine change | A full build and the tests of each affected project. Consider the full suite: `.\build.cmd -test` (`./build.sh --test`). |

Report what you ran and the result. If you could not run something, say so.

### Tests

While iterating, run one framework and only the tests you need:

```powershell
.\.dotnet\dotnet.exe test src\Framework.UnitTests\Microsoft.Build.Framework.UnitTests.csproj -f net11.0 -- --filter-method "*ExerciseBuildEventContext*"
```

* Filter by method with `-- --filter-method "*Name*"` or by class with `-- --filter-class "*Copy_Tests"`. Keep the separate `--`. Filters are names with `*` wildcards, not expressions such as `FullyQualifiedName~X`.
* VSTest options such as `--filter` and `--logger` fail with "Unknown option".
* Exit code 8 means no test matched: fix the filter, do not treat it as a pass.
* Without `-f`, Windows runs both `net11.0` and `net472`.

| Source | Test project |
|---|---|
| `src/Build/` | `src/Build.UnitTests/Microsoft.Build.Engine.UnitTests.csproj`; for the public object model also `src/Build.OM.UnitTests/Microsoft.Build.Engine.OM.UnitTests.csproj` |
| `src/Build/BuildCheck/` | `src/BuildCheck.UnitTests/Microsoft.Build.BuildCheck.UnitTests.csproj` |
| `src/Framework/` | `src/Framework.UnitTests/Microsoft.Build.Framework.UnitTests.csproj` |
| `src/MSBuild/` | `src/MSBuild.UnitTests/Microsoft.Build.CommandLine.UnitTests.csproj` |
| `src/Tasks/` | `src/Tasks.UnitTests/Microsoft.Build.Tasks.UnitTests.csproj` |
| `src/Utilities/` | `src/Utilities.UnitTests/Microsoft.Build.Utilities.UnitTests.csproj` |
| `src/Shared/` | Every project above that compiles the file |

Tests use xUnit and Shouldly. A bug fix needs a test that fails without the fix.

### Trying your change on a real project

After a full build:

```powershell
.\artifacts\bin\bootstrap\core\dotnet.exe build src\Samples\Dependency\Dependency.csproj
.\artifacts\bin\bootstrap\core\dotnet.exe build-server shutdown
```

Always run the second command. Otherwise leftover server processes lock the bootstrap and the next build or test fails with `MSB3021`/`MSB3027`. Do not kill `dotnet` or `MSBuild` processes by name; that stops other people's and other agents' builds.

### Reading build failures

Do not redirect build output to a file. To get an error list, build the failing project with `.\.dotnet\dotnet.exe build <project> '-flp:v=q;LogFile=ErrorsAndWarnings.log'` (`build.cmd` cannot pass an argument containing `;`). Fix the first error first; later ones are often consequences.

## C# conventions

`.editorconfig` covers formatting. These are the rules it does not make obvious:

* New files use nullable reference types and file-scoped namespaces. In a file with `#nullable disable`, do not add `?` annotations.
* Use `is null` / `is not null`, collection expressions (`[]`), and `ArgumentNullException.ThrowIfNull`-style helpers. The helpers also work on .NET Framework, through polyfills in `src/Framework/Polyfills/`.
* Compare property, item, target and other MSBuild names with `MSBuildNameIgnoreCaseComparer`; compare other case-insensitive strings with `StringComparer.OrdinalIgnoreCase`.
* In hot paths (evaluation, expansion, globbing, scheduling, logging), avoid LINQ and needless allocations.
* For a short-lived buffer use `BufferScope<T>`, which starts on the stack and grows into the pool. To rent an array use `BufferPool<T>`. Never use `ArrayPool<T>`: it is banned because it is slow on .NET Framework.

## Read before you change

If your tool does not load these automatically, open the file yourself. Skills are at `.github/skills/<name>/SKILL.md`.

| When you | Read |
|---|---|
| Edit files under `src/` | The matching file in `.github/instructions/`; each lists its paths in `applyTo` |
| Change visible behavior or defaults | `assessing-breaking-changes`, `changewaves` |
| Add or edit an error, warning or resource string | `authoring-errors-and-warnings` |
| Touch a hot path or pooled buffers | `optimizing-msbuild-performance` |
| Change logging or event args | `maintaining-binary-log-compatibility` |
| Need more test options | `running-unit-tests` |
| Reproduce a bug with the bootstrap | `use-bootstrap-msbuild` |
| Call Windows APIs or COM | `cswin32-interop`, `cswin32-com` |
| Review a PR | `reviewing-msbuild-code`, and apply the [finding acceptance gate](.github/agents/expert-reviewer.agent.md#finding-acceptance-gate) before posting: show the PR causes the problem and who it affects |

## Documentation

If you change documented behavior, update the matching page in `documentation/` in the same change.

Keep this file short: it is loaded for every task. Add a rule here only if it applies across the repo and agents get it wrong without it. Put area rules in `.github/instructions/` and procedures in `.github/skills/`, and prefer correcting an existing line to adding one.
