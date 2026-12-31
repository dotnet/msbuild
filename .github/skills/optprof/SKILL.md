---
name: optprof
description: 'Explains how MSBuild gets and trains OptProf (IBC) profile data. Consult when changing eng/config/OptProf.json or investigating missing, stale or differing profiles.'
argument-hint: 'Describe the OptProf change or profile problem.'
---

# MSBuild OptProf

OptProf runs instrumented MSBuild binaries through training tests and feeds the resulting profiles back into official builds.

## Which profile data a build uses

| Build | Profile data |
|---|---|
| Official `main` build | The newest central OptProf drop from VS `main`, looked up during the build by the `Resolve central OptProf input` step in `azure-pipelines/.vsts-dotnet-build-jobs.yml` |
| `vs*` branch build | The pinned `OptProfBaselineDrop` in `.vsts-dotnet.yml` |
| Any build with the `OptProfDropName` parameter set | That drop; it overrides both rows above |

Two `main` builds of the same source can use different profile data, because the newest drop can change between them. Before you compare their binaries or performance, compare the `OptimizationData` value in `Metadata.json` in each build's `VSSetup` artifact.

## How training inputs reach VS

Official builds with `enableOptProf` on (the default) publish a `ProfilingInputs` drop. VS central OptProf does not use the newest one. It uses the version pinned in the VS repo in `src/Tests/config/runsettings/Official/OptProf/External/DotNet-msbuild-Trusted.props`.

After you change `eng/config/OptProf.json` or the OptProf runsettings here, open a VS PR that updates that pin. Until it merges, the change has no effect on central OptProf.

## What VS central OptProf trains

VS central OptProf skips `OpenAndCloseProjectTestSolution` and `ManagedLangs.dll`. MSBuild is trained only by:

- the `VSPE` scenarios
- the `MSBuild.dll` command-line tests, in the x64 run only

This is set in the VS repo and was last checked in December 2026. Before you rely on it, recheck `OptProf64.InProc.runsettingsproj` and `OptProf.InProc.runsettingsproj` under `src/Tests/config/runsettings/Official/OptProf` in the VS repo.

## Which executable a profile is collected for

Each instrumentation entry prepares a DLL for exactly one executable (`ExeConfig`). Arcade chooses it in [IbcEntry.cs](https://github.com/dotnet/arcade/blob/main/src/Microsoft.DotNet.Build.Tasks.VisualStudio/OptProf/IbcEntry.cs), depending on where the DLL is listed in `eng/config/OptProf.json`:

| Listed under | Executable |
|---|---|
| `products[]` | `Common7\IDE\vsn.exe`. Arcade reads only a singular `ngenApplication` from the VSIX manifest, and `src/Package/MSBuild.VSSetup/files.swr` sets the plural `ngenApplications`, so those values are ignored. |
| `assemblies[]` | The `instrumentationExecutable` named in the entry |

`MSBuild.exe` can reject an image prepared for `vsn.exe`, because their configs bind some dependencies to different versions. For example, `vsn.exe.config` redirects `System.Xaml` to 10.0.0.0, while `MSBuild.exe` uses 4.0.0.0 from the GAC. When the image is rejected, out-of-process MSBuild collects no profile for that DLL.

To profile a DLL in out-of-process MSBuild, list it under `assemblies[]` with the `MSBuild.exe` of the matching architecture (`MSBuild/Current/Bin/MSBuild.exe` for x86, `MSBuild/Current/Bin/amd64/MSBuild.exe` for x64). Check `eng/config/OptProf.json` for the current entries.
