# MSBuild environment variables list

This document describes the environment variables that are respected in MSBuild, its purpose and usage.

Some of the env variables listed here are unsupported, meaning there is no guarantee that variable or a specific combination of multiple variables will be respected in upcoming release, so please use at your own risk.

- `MSBuildDebugEngine=1` & `MSBUILDDEBUGPATH=<DIRECTORY>`
  - Set this to cause any MSBuild invocation launched within this environment to emit binary logs and additional debugging information to `<DIRECTORY>`. Useful when debugging build or evaluation issues when you can't directly influence the MSBuild invocation, such as in Visual Studio. More details on [capturing binary logs](./Providing-Binary-Logs.md)
- `MSBUILDTARGETOUTPUTLOGGING=1`
  - Set this to enable [printing all target outputs to the log](https://learn.microsoft.com/archive/blogs/msbuild/displaying-target-output-items-using-the-console-logger).
- `MSBUILDLOGTASKINPUTS=1`
  - Log task inputs (not needed if there are any diagnostic loggers already).
- `MSBUILDENABLEBINARYLOGPAYLOADSHARING=1`
  - Opt in to [binary log payload sharing](./Binary-Log.md#opt-in-payload-sharing-compiler-response-strings-and-item-sequences-version-29), writing format 29 with minimum reader 29 instead of the default 28/18 for new logs and structured rewrites. Only `1` enables it; readers support v29 independently. This trait is read when traits are initialized or refreshed. Set it before startup in hosts such as Visual Studio that do not refresh traits; MSBuild Server refreshes it from the client environment for each build request. Each `BinaryLogger` captures the value during initialization. Raw replay normally preserves the source format: accepted `30/18` input can stay raw, while v29 and accepted `30/29` input rewrite to `28/18` when opted out.
- `MSBUILDEMITSOLUTION=1`
  - Save the generated .proj file for the .sln that is used to build the solution. The generated files are emitted into a binary log by default and their presence on disk can break subsequent builds.
- `MSBUILDENABLEALLPROPERTYFUNCTIONS=1`
  - Enable [additional property functions](https://devblogs.microsoft.com/visualstudio/msbuild-property-functions/). If you need this level of detail you are generally served better with a binary log than the text log.
- `MSBUILDLOGVERBOSERARSEARCHRESULTS=1`
  - In ResolveAssemblyReference task, log verbose search results.
- `MSBUILDLOGCODETASKFACTORYOUTPUT=1`
  - Dump generated code for task to a `<GUID>.txt` file in the TEMP directory
- `MSBUILDDISABLENODEREUSE=1`
  - Set this to not leave MSBuild processes behind (see `/nr:false`, but the environment variable is useful to also set this for Visual Studio for example).
- `MSBUILDNODECREATIONTIMEOUT=<milliseconds>`
  - How long MSBuild waits for a newly launched worker node or TaskHost to connect before it launches another one. After 10 attempts, it fails with MSB4218 (worker node) or MSB4216 (TaskHost). The default is `30000`. Raise it when nodes start slowly, for example when the build runs at a lower process priority on a busy machine. Values that aren't positive are ignored.
- `MSBUILDLOGASYNC=1`
  - Enable asynchronous logging.
- `MSBUILDDEBUGONSTART=1`
  - Launches debugger on build start. Works on Windows operating systems only.
  - Setting the value of 2 allows for manually attaching a debugger to a process ID. This works on Windows and non-Windows operating systems.
  - `4` launches a debugger only in MSBuild Server; `5` waits for manual attachment there. Both stop after the client connects and before evaluation, so attaching does not consume the connection timeout. They work with new or reused servers and leave the forwarding client, workers, and TaskHosts alone.
  - For `5`, attach to the server PID printed in the client terminal; no Enter key is needed. These settings do not enable Server. Existing cancellation and fallback behavior are unchanged; resume or stop the server manually to abandon an attachment wait.
- `MSBUILDDEBUGSCHEDULER=1` & `MSBUILDDEBUGPATH=<DIRECTORY>`
  - Dumps scheduler state at specified directory.
- `MsBuildSkipEagerWildCardEvaluationRegexes`
  - If specified, overrides the default behavior of glob expansion. During glob expansion, if the path with wildcards that is being processed matches one of the regular expressions provided in the [environment variable](#msbuildskipeagerwildcardevaluationregexes), the path is not processed (expanded).
  - The value of the environment variable is a list of regular expressions, separated by semicolon (;).
- `MSBUILDFORCEALLTASKSOUTOFPROC`
  - Set this to force all tasks to run out of process (except inline tasks).
- `MSBUILDFORCEINLINETASKFACTORIESOUTOFPROC`
  - Set this to force all inline tasks to run out of process. It is not compatible with custom TaskFactories.
- `MSBUILDFORCEMULTITHREADED=1`
  - Force MSBuild to run in multi-threaded mode (using in-proc nodes for parallel build). This overrides and ignores any `-multiThreaded` / `-mt` command-line switch.
- `MSBUILDENABLEMULTITHREADED=1`
  - Enable multi-threaded mode by default while allowing an explicit `-multiThreaded:false` / `-mt:false` command-line switch to disable it.
- `MSBUILD_CONSOLE_USE_DEFAULT_ENCODING`
  - It opts out automatic console encoding UTF-8. Make Console use default encoding in the system. On .NET Framework, this does not disable stripping the BOM from a pre-existing UTF-8 console input encoding (set `MSBUILDDISABLEFEATURESFROMVERSION=18.15` to opt out).
- `MSBUILD_TELEMETRY_OPTOUT=1`
  - Turns off telemetry for MSBuild on .NET Framework, both in `MSBuild.exe` and inside Visual Studio. `DOTNET_CLI_TELEMETRY_OPTOUT` also turns it off there, and is the only one of the two that applies to MSBuild running on .NET. See [Consent](../VS-Telemetry-Data.md#consent).
- `MSBUILD_HOST_NAME`
  - Overrides the host name reported in build telemetry, for example `Azure DevOps` or `GitHub Action`, which are otherwise detected from `TF_BUILD` and `GITHUB_ACTIONS`.
- `MSBUILD_TELEMETRY_SHUTDOWN_TIMEOUT_MS`
  - Total time in milliseconds that `MSBuild.exe` on .NET Framework waits on exit to save or upload telemetry. The default is `10000`, and `0` means don't wait. In CI the upload gets up to 80% of it, and the rest is kept for saving the events locally if the upload doesn't complete. See [Delivery](../VS-Telemetry-Data.md#delivery).
- `MSBUILD_TELEMETRY_DIAGNOSTICS=1`
  - Writes telemetry status messages, without event data, to standard error.