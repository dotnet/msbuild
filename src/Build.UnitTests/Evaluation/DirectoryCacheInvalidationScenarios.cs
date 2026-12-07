// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
#if FEATURE_WINDOWSINTEROP
using Microsoft.Build.Shared;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;
#endif

namespace Microsoft.Build.UnitTests.Evaluation;

public sealed partial class DirectoryCacheInvalidation_Tests
{
    private const string NeedsRoot = "Needs root, and changes mounts or the system clock";
    private const string NeedsWsl = "Needs WSL, and changes the folders through the other operating system";
    private const string ChurnsJournal = "Churns the change journal with tens of thousands of files for a minute or more";

    /// <summary>
    /// The project every scenario evaluates. Global properties choose what it reads: up to two globs (<c>G</c>, <c>G2</c>),
    /// existence checks on probe paths, an upward search and a wildcard import. The results are the items of the globs and the
    /// properties named <c>S_*</c>.
    /// </summary>
    private const string ProjectXml = """
        <Project>
          <PropertyGroup>
            <S_UpDir Condition="'$(UpName)' != ''">$([MSBuild]::GetDirectoryNameOfFileAbove('$(MSBuildProjectDirectory)', '$(UpName)'))</S_UpDir>
          </PropertyGroup>
          <Import Project="$(S_UpDir)/$(UpName)" Condition="'$(S_UpDir)' != ''" />
          <Import Project="$(WildImport)" Condition="'$(WildImport)' != ''" />
          <PropertyGroup Condition="'$(ProbePath)' != ''">
            <S_Exists Condition="Exists('$(ProbePath)')">true</S_Exists>
            <S_FileExists>$([System.IO.File]::Exists('$(ProbePath)'))</S_FileExists>
            <S_DirectoryExists>$([System.IO.Directory]::Exists('$(ProbePath)'))</S_DirectoryExists>
            <S_MSBuildFileExists>$([MSBuild]::FileExists('$(ProbePath)'))</S_MSBuildFileExists>
            <S_MSBuildDirectoryExists>$([MSBuild]::DirectoryExists('$(ProbePath)'))</S_MSBuildDirectoryExists>
          </PropertyGroup>
          <PropertyGroup Condition="'$(ProbePath2)' != ''">
            <S_Exists2 Condition="Exists('$(ProbePath2)')">true</S_Exists2>
          </PropertyGroup>
          <ItemGroup>
            <G Include="$(GlobSpec)" Exclude="$(GlobExclude)" Condition="'$(GlobSpec)' != ''" />
            <G2 Include="$(GlobSpec2)" Condition="'$(GlobSpec2)' != ''" />
          </ItemGroup>
          <Target Name="Noop" />
        </Project>
        """;

    private static readonly string[] s_tree =
        ["p/src/a.cs", "p/src/b.txt", "p/src/one/c.cs", "p/src/one/two/d.cs", "p/src/one/two/three/four/five/e.cs", "p/src/alt/z.cs"];

    [Flags]
    private enum Platforms
    {
        Windows = 1,
        Linux = 2,
        MacOS = 4,
        Unix = Linux | MacOS,
        All = Windows | Unix,
    }

    /// <summary>
    /// What the baseline's second build must reuse, proving that the changes that follow meet a cached answer.
    /// </summary>
    private enum Reuse
    {
        /// <summary>A stored glob result.</summary>
        Glob,

        /// <summary>The probed path, recorded as missing.</summary>
        MissingPath,

        /// <summary>Nothing: the scenario's paths must not be shared.</summary>
        None,
    }

    private sealed record ScenarioStep(string Name, Action<ScenarioRun> Mutate);

    /// <summary>
    /// A folder tree, the global properties that make the project read it, and the changes made to it, one step at a time.
    /// Paths are relative to the scenario's folder; the project is in its <c>p</c> folder.
    /// </summary>
    private sealed record Scenario(string Id, string Title, params ScenarioStep[] Steps)
    {
        internal Platforms Platforms { get; init; } = Platforms.All;

        internal Action<ScenarioRun> Setup { get; init; } = s => Tree(s);

        internal Func<ScenarioRun, Dictionary<string, string>> GlobalProperties { get; init; } = _ => Glob();

        internal Reuse Expect { get; init; } = Reuse.Glob;

        /// <summary>
        /// The file specs of the globs whose stored results the baseline must reuse, when not all the globs that the global
        /// properties choose; see <see cref="ProjectGlobs"/>.
        /// </summary>
        internal Func<ScenarioRun, IEnumerable<string>>? ReusedGlobs { get; init; }

        /// <summary>
        /// The path whose missing record shows that the cache was used, when it isn't the <c>ProbePath</c> property.
        /// </summary>
        internal string? Probe { get; init; }

        /// <summary>
        /// Checks the scenario's preconditions, returning why it can't run here, or <see langword="null"/>.
        /// </summary>
        internal Func<ScenarioRun, string?>? Requires { get; init; }

        /// <summary>
        /// Why the scenario runs only when selected, or <see langword="null"/> when it runs by default.
        /// </summary>
        internal string? OptIn { get; init; }

        internal Action<ScenarioRun>? Cleanup { get; init; }

        /// <summary>
        /// Builds the scenario with the shared cache and gets the results to compare, when that isn't one build of the project.
        /// </summary>
        internal Func<ScenarioRun, string[]>? EvaluateWithSharedCache { get; init; }

        /// <summary>
        /// Gets the results to compare from evaluations without the shared cache, when that isn't one evaluation of the project.
        /// </summary>
        internal Func<ScenarioRun, string[]>? EvaluateWithoutCache { get; init; }
    }

    private static IEnumerable<Scenario> Catalog() =>
    [
        // Common: Windows, Linux and macOS.
        new("C01", "Add a matching file at the glob root", Step("add src/new.cs", s => s.Write("p/src/new.cs"))),
        new("C02", "Delete a matching file", Step("delete src/a.cs", s => s.Delete("p/src/a.cs"))),
        new("C03", "Rename between matching and non-matching names",
            Step("a.cs -> a.txt", s => s.Move("p/src/a.cs", "p/src/a.txt")),
            Step("b.txt -> b.cs", s => s.Move("p/src/b.txt", "p/src/b.cs"))),
        new("C04", "Add a file five levels deep, ancestors unchanged", Step("add a deep file", s => s.Write("p/src/one/two/three/four/five/deep.cs"))),
        new("C05", "Create a new deep folder chain with a file", Step("create n1/n2/n3/n.cs", s => s.Write("p/src/n1/n2/n3/n.cs"))),
        new("C06", "Move in a populated folder whose name doesn't match the pattern",
            Step("move outside/data to src/one/data", s => s.Move("outside/data", "p/src/one/data")))
        {
            Setup = s => Tree(s, "outside/data/x.cs", "outside/data/inner/y.cs"),
        },
        new("C07", "Move a populated folder out", Step("move src/one/two out", s => s.Move("p/src/one/two", "two-out"))),
        new("C08", "Rename an intermediate folder", Step("src/one -> src/uno", s => s.Move("p/src/one", "p/src/uno"))),
        new("C09", "Swap two sibling folders", Step("swap src/one and src/alt", s =>
        {
            s.Move("p/src/one", "p/src/swap");
            s.Move("p/src/alt", "p/src/one");
            s.Move("p/src/swap", "p/src/alt");
        })),
        new("C10", "Delete and recreate the glob root with different content", Step("recreate src", s =>
        {
            s.Delete("p/src");
            s.Write("p/src/a.cs");
            s.Write("p/src/fresh.cs");
        })),
        new("C11", "Replace a file with a folder of the same name and back",
            Step("file -> folder", s =>
            {
                s.Delete("p/src/thing.cs");
                s.Write("p/src/thing.cs/inner.cs");
            }),
            Step("folder -> file", s =>
            {
                s.Delete("p/src/thing.cs");
                s.Write("p/src/thing.cs");
            }))
        {
            Setup = s => Tree(s, "p/src/thing.cs"),
            GlobalProperties = _ => Glob("src/**/*.cs", "src/*"),
        },
        new("C12", "Add an excluded file, then rename it to an included name",
            Step("add skip1.cs", s => s.Write("p/src/one/skip1.cs")),
            Step("skip1.cs -> keep1.cs", s => s.Move("p/src/one/skip1.cs", "p/src/one/keep1.cs")))
        {
            GlobalProperties = _ => Glob(exclude: "src/**/skip*.cs"),
        },
        new("C13", "Create and delete a glob's missing fixed folder",
            Step("create later/sub/l.cs", s => s.Write("p/later/sub/l.cs")),
            Step("delete later", s => s.Delete("p/later")))
        {
            GlobalProperties = _ => Glob("src/**/*.cs", "later/**/*.cs"),
        },
        new("C14", "Delete a glob's fixed folder, then recreate it differently",
            Step("delete src/one/two", s => s.Delete("p/src/one/two")),
            Step("create src/one/two/q.cs", s => s.Write("p/src/one/two/q.cs")))
        {
            GlobalProperties = _ => Glob("src/**/*.cs", "src/one/two/**/*.cs"),
        },
        new("C15", "Change only file contents",
            Step("append to a.cs", s => File.AppendAllText(s.P("p/src/a.cs"), "more")),
            Step("truncate d.cs", s => s.Write("p/src/one/two/d.cs", ""))),
        new("C16", "Add and delete the files an upward search finds",
            Step("add an outer Scenario.Up.props", s => s.Write("Scenario.Up.props", Props("S_Up", "outer"))),
            Step("add a closer Scenario.Up.props", s => s.Write("p/Scenario.Up.props", Props("S_Up", "inner"))),
            Step("delete the closer one", s => s.Delete("p/Scenario.Up.props")),
            Step("delete the outer one", s => s.Delete("Scenario.Up.props")))
        {
            Setup = NoTree,
            GlobalProperties = _ => new() { ["UpName"] = "Scenario.Up.props" },
            Expect = Reuse.MissingPath,
            Probe = "p/Scenario.Up.props",
        },
        new("C17", "Probe a path under a missing folder chain",
            Step("create m1", s => s.CreateDirectory("p/m1")),
            Step("create m1/m2/m3", s => s.CreateDirectory("p/m1/m2/m3")),
            Step("create the probed file", s => s.Write("p/m1/m2/m3/probe.txt")),
            Step("delete the probed file", s => s.Delete("p/m1/m2/m3/probe.txt")),
            Step("delete m1", s => s.Delete("p/m1")))
        {
            Setup = NoTree,
            GlobalProperties = s => new() { ["ProbePath"] = s.P("p/m1/m2/m3/probe.txt") },
            Expect = Reuse.MissingPath,
        },
        new("C18", "Probe a path that changes between missing, folder and file",
            Step("create it as a folder", s => s.CreateDirectory("p/pd/node")),
            Step("replace it with a file", s =>
            {
                s.Delete("p/pd/node");
                s.Write("p/pd/node");
            }),
            Step("delete it", s => s.Delete("p/pd/node")))
        {
            Setup = s => s.CreateDirectory("p/pd"),
            GlobalProperties = s => new() { ["ProbePath"] = s.P("p/pd/node") },
            Expect = Reuse.MissingPath,
        },
        new("C19", "Add, delete and rename wildcard-imported files",
            Step("add b.props", s => s.Write("p/imports/b.props", Props("S_ImportB", "b"))),
            Step("delete a.props", s => s.Delete("p/imports/a.props")),
            Step("b.props -> b.txt", s => s.Move("p/imports/b.props", "p/imports/b.txt")))
        {
            Setup = s => s.Write("p/imports/a.props", Props("S_ImportA", "a")),
            GlobalProperties = _ => new() { ["WildImport"] = "imports/*.props" },
        },
        new("C20", "Add and remove hard links to one file",
            Step("link src/link1.cs to outside/f.txt", s => s.HardLink("p/src/link1.cs", "outside/f.txt")),
            Step("link src/one/link2.cs to the same file", s => s.HardLink("p/src/one/link2.cs", "p/src/link1.cs")),
            Step("delete src/link1.cs", s => s.Delete("p/src/link1.cs")),
            Step("delete outside/f.txt", s => s.Delete("outside/f.txt")),
            Step("delete the last link", s => s.Delete("p/src/one/link2.cs")))
        {
            Setup = s => Tree(s, "outside/f.txt"),
        },
        new("C21", "Add, remove and retarget symbolic links to a file and a folder",
            Step("link src/s.cs to a file", s => s.SymbolicLink("p/src/s.cs", "outside/f.txt")),
            Step("remove the file link", s => s.Delete("p/src/s.cs")),
            Step("link src/sdir to a folder", s => s.SymbolicLink("p/src/sdir", "outside/sd", directory: true)),
            Step("add a file to the link's target", s => s.Write("outside/sd/q2.cs")),
            Step("retarget src/sdir", s =>
            {
                s.Delete("p/src/sdir");
                s.SymbolicLink("p/src/sdir", "outside/sd2", directory: true);
            }))
        {
            Setup = s => Tree(s, "outside/f.txt", "outside/sd/q.cs", "outside/sd2/r.cs"),
            Requires = RequireSymbolicLinks,
        },
        new("C22", "Deny listing a folder, add a file while denied, then allow and deny again",
            Step("deny listing src/one/two", s => Deny(s, "p/src/one/two")),
            Step("add a file while denied", s => s.Write("p/src/one/two/hidden-add.cs")),
            Step("allow listing again", s => Allow(s, "p/src/one/two")),
            Step("deny listing again", s => Deny(s, "p/src/one/two")))
        {
            Requires = _ => IsRootOnUnix ? "Root reads folders whatever their permissions." : null,
            Cleanup = s => Allow(s, "p/src/one/two"),
        },
        new("C23", "Change a cached folder through a junction or symbolic link to it",
            Step("add a file through the link", s => s.Write("alias/via-alias.cs")),
            Step("rename it through the link", s => s.Move("alias/via-alias.cs", "alias/via-alias2.cs")),
            Step("delete a file through the link", s => s.Delete("alias/c.cs")))
        {
            Setup = s =>
            {
                Tree(s);
                s.DirectoryAlias("alias", "p/src/one");
            },
            Cleanup = s => s.Delete("alias"),
        },
        new("C24", "Change a folder's entries, then restore its times",
            Step("add a file", s => s.ChangeAndRestoreTimes("p/src/one", () => s.Write("p/src/one/r.cs"))),
            Step("delete a file", s => s.ChangeAndRestoreTimes("p/src/one", () => s.Delete("p/src/one/c.cs")))),
        new("C25", "Build right after each of many quick changes", Step("12 creates and 4 deletes, each checked right away", s =>
        {
            for (int i = 0; i < 12; i++)
            {
                s.Write($"p/src/one/rapid{i}.cs");
                s.Check($"create rapid{i}.cs", "immediately");
                if (i % 3 == 2)
                {
                    s.Delete($"p/src/one/rapid{i - 1}.cs");
                    s.Check($"delete rapid{i - 1}.cs", "immediately");
                }
            }
        })),
        new("C26", "Rename a folder away and back",
            Step("src/one -> away", s => s.Move("p/src/one", "away")),
            Step("add a file while it's away", s => s.Write("away/while-away.cs")),
            Step("away -> src/one", s => s.Move("away", "p/src/one"))),
        new("C27", "Delete and recreate a folder with other files, restoring its times", Step("recreate src/one/two", s =>
        {
            DateTime written = Directory.GetLastWriteTimeUtc(s.P("p/src/one/two"));
            s.ChangeAndRestoreTimes("p/src/one", () =>
            {
                s.Delete("p/src/one/two");
                s.Write("p/src/one/two/new.cs");
            });
            Directory.SetLastWriteTimeUtc(s.P("p/src/one/two"), written);
        })),
        new("C28", "Probe a path whose nearest existing folder is far up",
            Step("create the far folder", s => s.CreateDirectory(s.Values["far"])),
            Step("create the probed file in it", s => s.Write(Path.Combine(s.Values["far"], "x", "probe.txt"))),
            Step("delete the far folder", s => s.Delete(s.Values["far"])))
        {
            Setup = NoTree,
            GlobalProperties = s => new() { ["ProbePath"] = Path.Combine(s.Values["far"], "x", "probe.txt") },
            Expect = Reuse.MissingPath,
            Requires = s =>
            {
                // The volume's root on Windows; on Unix the folder of all scenarios, which no other process changes.
                string ancestor = NativeMethodsShared.IsWindows ? Path.GetPathRoot(s.Root)! : Path.GetDirectoryName(s.Root)!;
                string far = Path.Combine(ancestor, "msbuild-far-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(far);
                    Directory.Delete(far);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return $"Can't create a folder in {ancestor}: {ex.Message}";
                }

                s.Values["far"] = far;
                return null;
            },
            Cleanup = s => s.Delete(s.Values["far"]),
        },
        new("C29", "Change folders while building, then stop",
            Step("change 4 folders while building for 3 s", ChangeWhileBuilding),
            Step("add files, checking each right away", s =>
            {
                for (int i = 0; i < 3; i++)
                {
                    s.Write($"p/src/one/two/post{i}.cs");
                    s.Check($"create post{i}.cs", "immediately");
                }
            })),
        new("C30", "Change only attributes or modes, and rename to a dot name",
            Step("change a file's attributes or mode", s =>
            {
                if (NativeMethodsShared.IsWindows)
                {
                    File.SetAttributes(s.P("p/src/a.cs"), FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
                }
                else
                {
                    s.SetUnixMode("p/src/a.cs", "000");
                }
            }),
            Step("change a folder's attributes or mode", s =>
            {
                if (NativeMethodsShared.IsWindows)
                {
                    File.SetAttributes(s.P("p/src/one"), FileAttributes.Directory | FileAttributes.Hidden);
                }
                else
                {
                    s.SetUnixMode("p/src/one", "700");
                }
            }),
            Step("b.txt -> .hidden.cs", s => s.Move("p/src/b.txt", "p/src/.hidden.cs")))
        {
            GlobalProperties = _ => Glob("src/**/*"),
            Cleanup = s =>
            {
                if (NativeMethodsShared.IsWindows)
                {
                    File.SetAttributes(s.P("p/src/a.cs"), FileAttributes.Normal);
                }
            },
        },
        new("C31", "Replace a folder above the project with a twin", Step("swap the scenario folder with its twin", s =>
        {
            s.Move(".", "../C31-old");
            s.Move("../C31-alt", ".");
        }))
        {
            Setup = s => Tree(s, "../C31-alt/p/src/a.cs", "../C31-alt/p/src/one/other.cs", "../C31-alt/p/src/one/two/three/four/five/e.cs")
                .Write("../C31-alt/p/scenario.proj", ProjectXml),
        },
        new("C32", "Probe a path under a file that becomes a folder",
            Step("a.cs file -> folder with child.txt", s =>
            {
                s.Delete("p/src/a.cs");
                s.Write("p/src/a.cs/child.txt");
            }),
            Step("delete child.txt", s => s.Delete("p/src/a.cs/child.txt")),
            Step("a.cs folder -> file", s =>
            {
                s.Delete("p/src/a.cs");
                s.Write("p/src/a.cs");
            }))
        {
            GlobalProperties = s => new() { ["ProbePath"] = s.P("p/src/a.cs/child.txt") },
            Expect = Reuse.None,
        },
        new("C33", "Probe paths that aren't normalized",
            Step("create m1/probe.txt", s => s.Write("p/m1/probe.txt")),
            Step("create dprobe", s => s.CreateDirectory("p/dprobe")),
            Step("delete both", s =>
            {
                s.Delete("p/m1/probe.txt");
                s.Delete("p/dprobe");
            }))
        {
            Setup = s => s.CreateDirectory("p/m1"),
            GlobalProperties = s => new()
            {
                ["ProbePath"] = $"{s.P("p/m1")}{Path.DirectorySeparatorChar}..{Path.AltDirectorySeparatorChar}m1{Path.DirectorySeparatorChar}.{Path.DirectorySeparatorChar}probe.txt",
                ["ProbePath2"] = s.P("p/dprobe") + Path.DirectorySeparatorChar,
            },
            Expect = Reuse.MissingPath,
        },
        new("C34", "Glob an absolute path outside the project",
            Step("add outside2/deep/q.cs", s => s.Write("outside2/deep/q.cs")),
            Step("delete outside2/o.cs", s => s.Delete("outside2/o.cs")),
            Step("outside2/deep -> deeper", s => s.Move("outside2/deep", "outside2/deeper")))
        {
            Setup = s => Tree(s, "outside2/o.cs", "outside2/deep/p.cs"),
            GlobalProperties = s => Glob("src/**/*.cs", Path.Combine(s.P("outside2"), "**", "*.cs")),
        },
        new("C35", "Glob with wildcards in folder names",
            Step("add src/alt/two/x.cs", s => s.Write("p/src/alt/two/x.cs")),
            Step("add src/one/tao/y.cs", s => s.Write("p/src/one/tao/y.cs")),
            Step("src/one/two -> twox", s => s.Move("p/src/one/two", "p/src/one/twox")))
        {
            GlobalProperties = _ => Glob("src/*/t?o/**/*.cs"),
        },
        new("C36", "Evaluate 16 projects in parallel while the folders they read change",
            Step("change 4 folders while building the graph for 3 s", ChangeWhileBuilding),
            Step("add, delete and rename files the projects glob and probe", s =>
            {
                s.Write("p/src/one/two/m0.cs");
                s.Delete("p/src/a.cs");
                s.Move("p/src/alt/z.cs", "p/src/one/z2.cs");
            }))
        {
            Setup = SetUpGraph,
            GlobalProperties = _ => new(),
            EvaluateWithSharedCache = s => s.BuildGraphWithSharedCache(),
            EvaluateWithoutCache = s => s.EvaluateGraphWithoutCache(),
            ReusedGlobs = _ => ["../../src/**/*.cs"],
        },
        new("C37", "A later evaluation in the same build sees the files a target wrote",
            Step("a target creates src/gen/one.cs and obj/scenario.g.props", s => s.Values["writer"] = "create"),
            Step("a target deletes them", s => s.Values["writer"] = "delete"),
            Step("a target creates src/n1/n2/two.cs in new folders", s => s.Values["writer"] = "chain"))
        {
            Setup = s =>
            {
                Tree(s).Write("templates/generated.txt", "class Generated { }");
                s.Write("templates/scenario.g.props", Props("S_Generated", "true"));
                s.Write("p/writer.proj", WriterXml);
                s.CreateDirectory("p/obj");
            },
            GlobalProperties = s => new(Glob()) { ["WildImport"] = "obj/*.g.props", ["ProbePath"] = s.P("p/obj/scenario.g.props") },
            EvaluateWithSharedCache = s => ScenarioRun.Capture(s.BuildAfterTarget("p/writer.proj", "Generate", WriterProperties(s))),
        },
        new("C38", "Probe files in a folder the user can't access, then allow access",
            Step("deny access to src/one/two and d.cs", s => DenyAccess(s, "p/src/one/two", "d.cs")),
            Step("allow d.cs, not the folder (Windows)", s => AllowFiles(s, "p/src/one/two", "d.cs")),
            Step("allow the folder", s => AllowAccess(s, "p/src/one/two")),
            Step("create the probed new.cs", s => s.Write("p/src/one/two/new.cs")),
            Step("deny access again, to new.cs too", s => DenyAccess(s, "p/src/one/two", "d.cs", "new.cs")),
            Step("allow the files, not the folder (Windows)", s => AllowFiles(s, "p/src/one/two", "d.cs", "new.cs")),
            Step("allow the folder", s => AllowAccess(s, "p/src/one/two")))
        {
            GlobalProperties = s => new() { ["ProbePath"] = s.P("p/src/one/two/new.cs"), ["ProbePath2"] = s.P("p/src/one/two/d.cs") },
            Expect = Reuse.MissingPath,
            Requires = _ => IsRootOnUnix ? "Root reads folders whatever their permissions." : null,
            Cleanup = s =>
            {
                AllowAccess(s, "p/src/one/two");
                AllowFiles(s, "p/src/one/two", "d.cs", "new.cs");
            },
        },

        // Windows: the change journal.
        new("W01", "Rename a file repeatedly while a handle to it is open",
            Step("open h.cs", s => s.Hold(OpenShared(s.P("p/src/h.cs")))),
            Step("h.cs -> h2.cs", s => s.Move("p/src/h.cs", "p/src/h2.cs")),
            Step("h2.cs -> h3.cs", s => s.Move("p/src/h2.cs", "p/src/h3.cs")),
            Step("move h3.cs to src/one/h4.cs", s => s.Move("p/src/h3.cs", "p/src/one/h4.cs")),
            Step("close it", s => s.Release()))
        {
            Platforms = Platforms.Windows,
            Setup = s => Tree(s, "p/src/h.cs"),
        },
        new("W02", "Add hard links to a file while a handle to it is open",
            Step("open outside/f.txt", s => s.Hold(OpenShared(s.P("outside/f.txt")))),
            Step("link src/l1.cs", s => s.HardLink("p/src/l1.cs", "outside/f.txt")),
            Step("link src/l2.cs", s => s.HardLink("p/src/l2.cs", "outside/f.txt")),
            Step("link src/one/l3.cs", s => s.HardLink("p/src/one/l3.cs", "outside/f.txt")),
            Step("delete src/l1.cs", s => s.Delete("p/src/l1.cs")),
            Step("close it", s => s.Release()))
        {
            Platforms = Platforms.Windows,
            Setup = s => Tree(s, "outside/f.txt"),
        },
#if FEATURE_WINDOWSINTEROP
        new("W03", "Rename a folder twice while a handle to it is open",
            Step("open src/one/two", s => s.Hold(OpenFolder(s.P("p/src/one/two")))),
            Step("two -> two2", s => s.Move("p/src/one/two", "p/src/one/two2")),
            Step("two2 -> two3", s => s.Move("p/src/one/two2", "p/src/one/two3")),
            Step("close it", s => s.Release()))
        {
            Platforms = Platforms.Windows,
        },
#endif
        new("W04", "Delete files while other handles to them are open",
            Step("open del.cs and del2.cs", s =>
            {
                s.Hold(OpenShared(s.P("p/src/del.cs")));
                s.Hold(OpenShared(s.P("p/src/one/del2.cs")));
            }),
            Step("delete del.cs", s => s.Delete("p/src/del.cs")),
            Step("delete del2.cs", s => s.Delete("p/src/one/del2.cs")),
            Step("close them", s => s.Release()))
        {
            Platforms = Platforms.Windows,
            Setup = s => Tree(s, "p/src/del.cs", "p/src/one/del2.cs"),
        },
        new("W05", "Create a file that is deleted when it is closed",
            Step("create src/doc.cs, deleted on close", s => s.Hold(new FileStream(s.P("p/src/doc.cs"), FileMode.CreateNew, System.IO.FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose))),
            Step("close it", s => s.Release()))
        {
            Platforms = Platforms.Windows,
        },
        new("W06", "Create entries whose permissions deny the current user",
            Step("create a denied src/secret.cs", s => CreateDenied(s, "p/src/secret.cs", folder: false)),
            Step("create a denied src/one/secretdir", s => CreateDenied(s, "p/src/one/secretdir", folder: true)),
            Step("create a denied file deep down", s => CreateDenied(s, "p/src/one/two/three/deep-secret.cs", folder: false)))
        {
            Platforms = Platforms.Windows,
            GlobalProperties = _ => Glob("src/**/*.cs", "src/*"),
            Cleanup = s =>
            {
                foreach (string path in new[] { "p/src/secret.cs", "p/src/one/secretdir", "p/src/one/two/three/deep-secret.cs" })
                {
                    s.Run("icacls.exe", $"\"{s.P(path)}\" /reset", check: false);
                }
            },
        },
        new("W07", "Change a case-sensitive folder that holds 'sub' and 'SUB'",
            Step("add SUB/c.cs", s => s.Write("p/cs/SUB/c.cs")),
            Step("add sub/d.cs", s => s.Write("p/cs/sub/d.cs")),
            Step("delete SUB/b.cs", s => s.Delete("p/cs/SUB/b.cs")))
        {
            Platforms = Platforms.Windows,
            Requires = s => RequireCaseSensitiveFolder(s, "p/cs"),
            Setup = s => Tree(s, "p/cs/sub/a.cs", "p/cs/SUB/b.cs"),
            GlobalProperties = _ => Glob("cs/sub/*.cs", "cs/SUB/*.cs"),
            Expect = Reuse.None,
        },
        new("W08", "Rename a file and a folder, changing only case",
            Step("a.cs -> A.cs", s => s.Move("p/src/a.cs", "p/src/A.cs")),
            Step("src/one -> src/ONE", s =>
            {
                s.Move("p/src/one", "p/src/one-renaming");
                s.Move("p/src/one-renaming", "p/src/ONE");
            }))
        {
            Platforms = Platforms.Windows,
        },
        new("W09", "Build through a subst drive, change the folders through the real path",
            Step("add src/real.cs", s => s.Write("p/src/real.cs")),
            Step("delete src/one/c.cs", s => s.Delete("p/src/one/c.cs")))
        {
            Platforms = Platforms.Windows,
            Expect = Reuse.None,
            Requires = s =>
            {
                var used = new HashSet<char>();
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    used.Add(char.ToUpperInvariant(drive.Name[0]));
                }

                foreach (char letter in "ZYXWVUTSRPONMLKJIHG")
                {
                    try
                    {
                        if (!used.Contains(letter))
                        {
                            s.Run("subst.exe", $"{letter}: \"{s.Root}\"");
                            s.Values["subst"] = letter.ToString();
                            s.ProjectFile = $@"{letter}:\p\scenario.proj";
                            return null;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                return "No drive letter could be substituted.";
            },
            Cleanup = s => s.Run("subst.exe", $"{s.Values["subst"]}: /D", check: false),
        },
        new("W10", @"Build through \\wsl.localhost, change the folders from Linux",
            Step("add a file from Linux", s => s.Run("wsl.exe", $"--exec touch {s.Values["linux"]}/p/src/one/from-linux.cs")),
            Step("delete a file from Linux", s => s.Run("wsl.exe", $"--exec rm {s.Values["linux"]}/p/src/a.cs")))
        {
            Platforms = Platforms.Windows,
            OptIn = NeedsWsl,
            Expect = Reuse.None,
            Requires = s =>
            {
                string distribution;
                try
                {
                    distribution = s.Run("wsl.exe", "--exec printenv WSL_DISTRO_NAME").Trim();
                }
                catch (InvalidOperationException ex)
                {
                    return $"Needs a WSL distribution: {ex.Message}";
                }

                s.Values["linux"] = "/tmp/msbuild-scenario-" + Guid.NewGuid().ToString("N");
                s.Root = $@"\\wsl.localhost\{distribution}{s.Values["linux"].Replace('/', '\\')}";
                s.ProjectFile = Path.Combine(s.Root, "p", "scenario.proj");
                return null;
            },
            Cleanup = s => s.Delete("."),
        },
        new("W11", "Replace an intermediate folder with a junction, then restore it",
            Step("replace src/one/two with a junction to jt", s =>
            {
                s.Move("p/src/one/two", "two-real");
                s.DirectoryAlias("p/src/one/two", "jt");
            }),
            Step("add a file to the junction's target", s => s.Write("jt/later.cs")),
            Step("restore src/one/two", s =>
            {
                s.Delete("p/src/one/two");
                s.Move("two-real", "p/src/one/two");
            }))
        {
            Platforms = Platforms.Windows,
            Setup = s => Tree(s, "jt/via-junction.cs"),
        },
        new("W12", "Add alternate data streams to a folder and a file",
            Step("add a stream to src/one", s => s.Run("cmd.exe", $"/d /c echo x> \"{s.P("p/src/one")}:ads\"")),
            Step("add a stream to src/a.cs", s => s.Run("cmd.exe", $"/d /c echo x> \"{s.P("p/src/a.cs")}:ads\"")),
            Step("add src/one/after-ads.cs", s => s.Write("p/src/one/after-ads.cs")))
        {
            Platforms = Platforms.Windows,
        },
        new("W13", "Glob through a short 8.3 name",
            Step("add a file through the long name", s => s.Write("p/src/LongDirectoryNameForShortNames/t.cs")),
            Step("delete a file through the long name", s => s.Delete("p/src/LongDirectoryNameForShortNames/s.cs")))
        {
            Platforms = Platforms.Windows,
            Requires = s =>
            {
                s.CreateDirectory("p/src/LongDirectoryNameForShortNames");
                string shortPath = NativeMethodsShared.GetShortFilePath(s.P("p/src/LongDirectoryNameForShortNames"));
                s.Values["short"] = shortPath;
                return Path.GetFileName(shortPath).IndexOf('~') >= 0 ? null : "The volume doesn't create short 8.3 names.";
            },
            Setup = s => Tree(s, "p/src/LongDirectoryNameForShortNames/s.cs"),
            GlobalProperties = s => Glob("src/**/*.cs", Path.Combine(s.Values["short"], "*.cs")),
            // The short name isn't cached; the glob over the long name is.
            ReusedGlobs = _ => ["src/**/*.cs"],
        },
        new("W15", "Change NTFS or ReFS folders from WSL",
            Step("create a file from WSL", s => s.Run("wsl.exe", $"--exec touch {WslPath(s.P("p/src/one/from-wsl.cs"))}")),
            Step("move it from WSL", s => s.Run("wsl.exe", $"--exec mv {WslPath(s.P("p/src/one/from-wsl.cs"))} {WslPath(s.P("p/src/from-wsl2.cs"))}")),
            Step("delete a file from WSL", s => s.Run("wsl.exe", $"--exec rm {WslPath(s.P("p/src/a.cs"))}")))
        {
            Platforms = Platforms.Windows,
            OptIn = NeedsWsl,
        },
#if FEATURE_WINDOWSINTEROP
        new("W14", "Change folders whose paths are longer than MAX_PATH",
            Step("add a file", s => s.Write(LongPath("l2.cs"))),
            Step("delete a file", s => s.Delete(LongPath("l.cs"))))
        {
            Platforms = Platforms.Windows,
            Requires = s =>
            {
                if (NativeMethodsShared.IsMaxPathLegacyWindows())
                {
                    return "Long paths are disabled.";
                }

                // The journal opens folders by their plain paths, which only a process that is long path aware, like
                // MSBuild.exe and dotnet.exe but not a test's apphost, can do; otherwise the cache must not store them.
                try
                {
                    s.CreateDirectory(LongPath(""));
                }
                catch (PathTooLongException)
                {
                    return "This runtime doesn't support long paths.";
                }

                if (!CanOpen(s.P(LongPath(""))))
                {
                    s.Expect = Reuse.None;
                    s.Log.Add("This process isn't long path aware, so long paths must not be cached.");
                }

                return null;
            },
            Setup = s => Tree(s, LongPath("l.cs")),
        },
        new("H01", "Write more than 16 MiB of unrelated journal records between builds",
            Step("churn 60,000 files, then add a file", s =>
            {
                long start = QueryJournal(s.Root).NextUsn;
                Churn(s, 60_000);
                s.Log.Add($"The churn wrote {(QueryJournal(s.Root).NextUsn - start) / (1024 * 1024)} MiB of journal records.");
                s.Write("p/src/one/after-churn.cs");
            }),
            Step("delete src/a.cs", s => s.Delete("p/src/a.cs")))
        {
            Platforms = Platforms.Windows,
            OptIn = ChurnsJournal,
        },
        new("H02", "Trim the journal past the builds' position between builds",
            Step("churn until the journal is trimmed, then add a file", s =>
            {
                long position = QueryJournal(s.Root).NextUsn;
                int files = 0;
                while (QueryJournal(s.Root).FirstUsn <= position)
                {
                    if (files >= 2_000_000)
                    {
                        s.SkipReason = $"The journal wasn't trimmed after {files} files.";
                        return;
                    }

                    Churn(s, 5_000);
                    files += 5_000;
                }

                s.Log.Add($"The journal was trimmed after {files} files.");
                s.Write("p/src/one/after-wrap.cs");
            }),
            Step("delete src/a.cs", s => s.Delete("p/src/a.cs")),
            Step("start a new build manager", s => s.ResetBuildManager()))
        {
            Platforms = Platforms.Windows,
            OptIn = ChurnsJournal,
        },
#endif

        // Linux and macOS: directory metadata.
        new("L01", "A symbolic link's target changes from file to folder outside the tree",
            Step("target file -> folder with y.cs", s =>
            {
                s.Delete("outside/t");
                s.Write("outside/t/y.cs");
            }),
            Step("target folder -> file", s =>
            {
                s.Delete("outside/t");
                s.Write("outside/t");
            }))
        {
            Platforms = Platforms.Unix,
            Setup = s => Tree(s, "outside/t").SymbolicLink("p/src/x.cs", "outside/t"),
            GlobalProperties = _ => Glob("src/*.cs", "src/**/*.cs"),
            Expect = Reuse.None,
        },
        new("L02", "A dangling symbolic link's target appears as a folder",
            Step("create the target folder", s => s.Write("outside/missing/z.cs")),
            Step("delete it", s => s.Delete("outside/missing")))
        {
            Platforms = Platforms.Unix,
            Setup = s => Tree(s).SymbolicLink("p/src/d.cs", "outside/missing"),
            GlobalProperties = _ => Glob("src/*.cs", "src/**/*.cs"),
            Expect = Reuse.None,
        },
        new("L03", @"Change ext4 folders from Windows through \\wsl.localhost",
            Step("create a file from Windows", s => s.Run(WindowsShell, $"/d /c type nul > \"{UncPath(s.P("p/src/one/from-windows.cs"))}\"")),
            Step("delete a file from Windows", s => s.Run(WindowsShell, $"/d /c del \"{UncPath(s.P("p/src/a.cs"))}\"")))
        {
            Platforms = Platforms.Linux,
            OptIn = NeedsWsl,
            Requires = _ => File.Exists(WindowsShell) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WSL_DISTRO_NAME"))
                ? null : "Needs WSL with Windows interop.",
        },
        new("L04", "Change only a folder's mode, then add a file and restore its times",
            Step("chmod src/one 700", s => s.SetUnixMode("p/src/one", "700")),
            Step("add a file and restore src/one's times", s => s.ChangeAndRestoreTimes("p/src/one", () => s.Write("p/src/one/m.cs"))))
        {
            Platforms = Platforms.Unix,
        },
        new("L05", "Rename a populated folder over an empty one",
            Step("rename(2) newdir over src/emptydir", s =>
            {
                if (Rename(s.P("p/newdir"), s.P("p/src/emptydir")) != 0)
                {
                    throw new IOException($"rename failed: {Marshal.GetLastWin32Error()}");
                }
            }))
        {
            Platforms = Platforms.Unix,
            Setup = s => Tree(s, "p/newdir/n.cs").CreateDirectory("p/src/emptydir"),
        },
        new("L06", "Probe a dangling symbolic link and a path under one, then create their targets",
            Step("create the file target", s => s.Write("outside/missing.props")),
            Step("create the folder target with p.txt", s => s.Write("outside/missingdir/p.txt")),
            Step("delete both targets", s =>
            {
                s.Delete("outside/missing.props");
                s.Delete("outside/missingdir");
            }))
        {
            Platforms = Platforms.Unix,
            Setup = s =>
            {
                Tree(s).CreateDirectory("outside");
                s.SymbolicLink("p/src/d.props", "outside/missing.props");
                s.SymbolicLink("p/src/dl", "outside/missingdir", directory: true);
            },
            GlobalProperties = s => new() { ["ProbePath"] = s.P("p/src/d.props"), ["ProbePath2"] = s.P("p/src/dl/p.txt") },
            Expect = Reuse.None,
        },
        new("M01", "Bind-mount another folder over a cached folder, then unmount it",
            Step("mount --bind other src/one/two", s => s.Shell($"mount --bind '{s.P("other")}' '{s.P("p/src/one/two")}'")),
            Step("umount it", s => s.Shell($"umount '{s.P("p/src/one/two")}'")))
        {
            Platforms = Platforms.Linux,
            OptIn = NeedsRoot,
            Requires = RequireRoot,
            Setup = s => Tree(s, "other/bound.cs"),
            Cleanup = s => s.Shell($"umount '{s.P("p/src/one/two")}'", check: false),
        },
        new("M02", "Mount tmpfs over a cached folder, add a file, unmount it",
            Step("mount tmpfs on src/one", s => s.Shell($"mount -t tmpfs none '{s.P("p/src/one")}'")),
            Step("add a file in it", s => s.Write("p/src/one/in-tmpfs.cs")),
            Step("umount it", s => s.Shell($"umount '{s.P("p/src/one")}'")))
        {
            Platforms = Platforms.Linux,
            OptIn = NeedsRoot,
            Requires = RequireRoot,
            Cleanup = s => s.Shell($"umount '{s.P("p/src/one")}'", check: false),
        },
        new("M03", "Glob an OverlayFS folder, which isn't cached, next to a cached one",
            Step("add a file through the overlay", s => s.Write("ov/added.cs")),
            Step("delete a lower file through the overlay", s => s.Delete("ov/lo.cs")))
        {
            Platforms = Platforms.Linux,
            OptIn = NeedsRoot,
            Requires = RequireRoot,
            Setup = s =>
            {
                Tree(s, "lower/lo.cs", "upper/.keep", "work/.keep", "ov/.keep");
                s.Delete("upper/.keep");
                s.Delete("work/.keep");
                s.Delete("ov/.keep");
                s.Shell($"mount -t overlay overlay -o lowerdir='{s.P("lower")}',upperdir='{s.P("upper")}',workdir='{s.P("work")}' '{s.P("ov")}'");
            },
            GlobalProperties = s => Glob("src/**/*.cs", Path.Combine(s.P("ov"), "**", "*.cs")),
            ReusedGlobs = _ => ["src/**/*.cs"],
            Cleanup = s => s.Shell($"umount '{s.P("ov")}'", check: false),
        },
        new("M04", "Change a cached folder through a bind mount of it",
            Step("add a file through the bind mount", s => s.Write("alias/via-bind.cs")),
            Step("delete a file through the bind mount", s => s.Delete("alias/c.cs")))
        {
            Platforms = Platforms.Linux,
            OptIn = NeedsRoot,
            Requires = RequireRoot,
            Setup = s =>
            {
                Tree(s).CreateDirectory("alias");
                s.Shell($"mount --bind '{s.P("p/src/one")}' '{s.P("alias")}'");
            },
            Cleanup = s => s.Shell($"umount '{s.P("alias")}'", check: false),
        },
        StepClockBack("M05", "Step the clock back into a cached second, then add a file (ext4 with 1 s timestamps)", "-I 128"),
        StepClockBack("M06", "Step the clock back, then add a file (ext4 with nanosecond timestamps)", ""),
    ];

    private static ScenarioStep Step(string name, Action<ScenarioRun> mutate) => new(name, mutate);

    private static Dictionary<string, string> Glob(string spec = "src/**/*.cs", string? spec2 = null, string? exclude = null)
    {
        Dictionary<string, string> properties = new() { ["GlobSpec"] = spec };
        if (spec2 is not null)
        {
            properties["GlobSpec2"] = spec2;
        }

        if (exclude is not null)
        {
            properties["GlobExclude"] = exclude;
        }

        return properties;
    }

    /// <summary>
    /// The file specs of the globs that a scenario's global properties choose: <c>GlobSpec</c>, <c>GlobSpec2</c> and
    /// <c>WildImport</c>.
    /// </summary>
    private static IEnumerable<string> ProjectGlobs(ScenarioRun s)
        => s_globProperties.Where(s.GlobalProperties.ContainsKey).Select(name => s.GlobalProperties[name]);

    private static readonly string[] s_globProperties = ["GlobSpec", "GlobSpec2", "WildImport"];

    private static string Props(string name, string value) => $"<Project><PropertyGroup><{name}>{value}</{name}></PropertyGroup></Project>";

    /// <summary>
    /// Writes the common tree of sources and the given extra files.
    /// </summary>
    private static ScenarioRun Tree(ScenarioRun s, params string[] extraFiles)
    {
        foreach (string file in s_tree)
        {
            s.Write(file);
        }

        foreach (string file in extraFiles)
        {
            s.Write(file);
        }

        return s;
    }

    private static void NoTree(ScenarioRun s)
    {
    }

    private static string LongPath(string file)
    {
        string path = "p/src/long";
        while (path.Length < 300)
        {
            path += "/segment-with-a-long-name-0123456789";
        }

        return $"{path}/{file}";
    }

    private static bool IsRootOnUnix => !NativeMethodsShared.IsWindows && Environment.UserName == "root";

    private static string? RequireRoot(ScenarioRun s) => IsRootOnUnix ? null : "Needs root.";

    private static string? RequireSymbolicLinks(ScenarioRun s)
    {
        try
        {
            s.SymbolicLink("symlink-probe", "symlink-target");
            s.Delete("symlink-probe");
            return null;
        }
        catch (IOException ex)
        {
            return $"Can't create symbolic links: {ex.Message}";
        }
    }

    /// <summary>
    /// Makes an empty folder case-sensitive, as WSL does, or returns why that isn't possible.
    /// </summary>
    private static string? RequireCaseSensitiveFolder(ScenarioRun s, string folder)
    {
        s.CreateDirectory(folder);

        // Unelevated, fsutil needs full control of the folder, which an inherited permission may not grant.
        s.Run("icacls.exe", $"\"{s.P(folder)}\" /grant \"{CurrentUser}:(OI)(CI)F\"");
        string output = s.Run("fsutil.exe", $"file setCaseSensitiveInfo \"{s.P(folder)}\" enable", check: false);

        // fsutil exits with 0 even when it fails, so check that "PROBE" doesn't find "probe".
        s.Write($"{folder}/probe");
        bool caseSensitive = !File.Exists(s.P($"{folder}/PROBE"));
        s.Delete($"{folder}/probe");
        return caseSensitive ? null : $"Windows can't make a folder case-sensitive here: {output.Trim()}";
    }

    private static string CurrentUser => $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static void Deny(ScenarioRun s, string folder)
    {
        if (NativeMethodsShared.IsWindows)
        {
            s.Run("icacls.exe", $"\"{s.P(folder)}\" /deny \"{CurrentUser}:(RX)\"");
        }
        else
        {
            s.SetUnixMode(folder, "300");
        }
    }

    private static void Allow(ScenarioRun s, string folder)
    {
        if (!Directory.Exists(s.P(folder)))
        {
            return;
        }

        if (NativeMethodsShared.IsWindows)
        {
            s.Run("icacls.exe", $"\"{s.P(folder)}\" /remove:d \"{CurrentUser}\"");
        }
        else
        {
            s.SetUnixMode(folder, "755");
        }
    }

    /// <summary>
    /// Denies the current user access to <paramref name="folder"/> and to <paramref name="files"/> in it, so that existence
    /// checks report the files missing although they exist. On Windows the files' attributes can't be read and the folder can't
    /// be listed, so no other route reveals them; elsewhere the folder can't be searched.
    /// </summary>
    private static void DenyAccess(ScenarioRun s, string folder, params string[] files)
    {
        if (NativeMethodsShared.IsWindows)
        {
            foreach (string file in files)
            {
                s.Run("icacls.exe", $"\"{s.P($"{folder}/{file}")}\" /deny \"{CurrentUser}:(RA)\"");
            }

            s.Run("icacls.exe", $"\"{s.P(folder)}\" /deny \"{CurrentUser}:(RD)\"");
        }
        else
        {
            s.SetUnixMode(folder, "600");
        }

        foreach (string file in files)
        {
            if (File.Exists(s.P($"{folder}/{file}")))
            {
                throw new InvalidOperationException($"Denying access didn't hide {file}, so the scenario can't check answers for hidden files.");
            }
        }
    }

    /// <summary>
    /// Allows the current user to access <paramref name="folder"/> again; see <see cref="DenyAccess"/>.
    /// </summary>
    private static void AllowAccess(ScenarioRun s, string folder)
    {
        if (!Directory.Exists(s.P(folder)))
        {
            return;
        }

        if (NativeMethodsShared.IsWindows)
        {
            s.Run("icacls.exe", $"\"{s.P(folder)}\" /remove:d \"{CurrentUser}\"");
        }
        else
        {
            s.SetUnixMode(folder, "755");
        }
    }

    /// <summary>
    /// On Windows, allows the current user to read the attributes of <paramref name="files"/> again, while their folder may still
    /// deny listing it. Such a file exists again for existence checks, although nothing in its folder changed. Elsewhere a file's
    /// own permissions don't affect existence checks, so this does nothing.
    /// </summary>
    private static void AllowFiles(ScenarioRun s, string folder, params string[] files)
    {
        if (!NativeMethodsShared.IsWindows)
        {
            return;
        }

        foreach (string file in files)
        {
            // icacls finds a file through its folder's listing, which the folder may deny, so change the file's rules directly.
            RemoveDenyRules(s.P($"{folder}/{file}"));
        }
    }

    private static void RemoveDenyRules(string file)
    {
#if NET
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
#endif
        try
        {
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadAttributes, AccessControlType.Deny);
#if NET
            var info = new FileInfo(file);
            FileSecurity security = info.GetAccessControl();
            security.RemoveAccessRuleAll(rule);
            info.SetAccessControl(security);
#else
            FileSecurity security = File.GetAccessControl(file);
            security.RemoveAccessRuleAll(rule);
            File.SetAccessControl(file, security);
#endif
        }
        catch (FileNotFoundException)
        {
            // The file was never created, so nothing denies it.
        }
    }

    /// <summary>
    /// Writes the common tree and a graph: <c>p/graph.proj</c> references 16 projects under <c>p/g</c>, which glob and probe
    /// the folders under <c>p/src</c>, each from its own folder.
    /// </summary>
    private static void SetUpGraph(ScenarioRun s)
    {
        Tree(s).Write("p/graph.proj", """
            <Project>
              <ItemGroup>
                <ProjectReference Include="g/*/*.proj" />
                <ProjectReferenceTargets Include="Noop" Targets="Noop" />
              </ItemGroup>
              <Target Name="Noop" />
            </Project>
            """);
        string[] parts = ["one", "alt", "one/two", "one/two/three"];
        for (int i = 0; i < 16; i++)
        {
            s.Write($"p/g/g{i}/g{i}.proj", $$"""
                <Project>
                  <ItemGroup>
                    <G Include="../../src/**/*.cs" />
                    <G2 Include="../../src/{{parts[i % parts.Length]}}/**/*.cs" />
                  </ItemGroup>
                  <PropertyGroup>
                    <S_Exists Condition="Exists('../../src/one/two/m0.cs')">true</S_Exists>
                    <S_FileExists>$([System.IO.File]::Exists('$(MSBuildProjectDirectory)/../../src/one/m{{i % 8}}.cs'))</S_FileExists>
                  </PropertyGroup>
                  <Target Name="Noop" />
                </Project>
                """);
        }

        s.ProjectFile = s.P("p/graph.proj");
    }

    /// <summary>
    /// A project whose target copies the templates to the files it is given and deletes others, as code generation or a
    /// restore does before later projects of the same build are evaluated.
    /// </summary>
    private const string WriterXml = """
        <Project>
          <Target Name="Generate">
            <Copy SourceFiles="../templates/generated.txt" DestinationFiles="$(CreateSource)" Condition="'$(CreateSource)' != ''" />
            <Copy SourceFiles="../templates/scenario.g.props" DestinationFiles="$(CreateProps)" Condition="'$(CreateProps)' != ''" />
            <Delete Files="$(DeleteFiles)" Condition="'$(DeleteFiles)' != ''" />
          </Target>
        </Project>
        """;

    /// <summary>
    /// The global properties of the writer project for the change the current step makes.
    /// </summary>
    private static Dictionary<string, string> WriterProperties(ScenarioRun s)
        => s.Values.TryGetValue("writer", out string? change) ? change switch
        {
            "create" => new() { ["CreateSource"] = "src/gen/one.cs", ["CreateProps"] = "obj/scenario.g.props" },
            "delete" => new() { ["DeleteFiles"] = "src/gen/one.cs;obj/scenario.g.props" },
            "chain" => new() { ["CreateSource"] = "src/n1/n2/two.cs" },
            _ => throw new ArgumentOutOfRangeException(nameof(s), change, "Unknown change."),
        }
        : new();

    private static void CreateDenied(ScenarioRun s, string path, bool folder)
    {
        if (folder)
        {
            s.CreateDirectory(path);
        }
        else
        {
            s.Write(path);
        }

        s.Run("icacls.exe", $"\"{s.P(path)}\" /inheritance:r /deny \"{CurrentUser}:(F)\"");
    }

    private static FileStream OpenShared(string path) => new(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Changes files in four folders from another thread while the build manager builds, for 3 seconds.
    /// </summary>
    private static void ChangeWhileBuilding(ScenarioRun s)
    {
        string[] folders = ["p/src", "p/src/one", "p/src/one/two", "p/src/one/two/three/four/five"];
        int changes = 0;
        int builds = 0;
        using var stop = new CancellationTokenSource();
        var changer = new Thread(() =>
        {
            var random = new Random(42);
            while (!stop.IsCancellationRequested)
            {
                string file = s.P($"{folders[random.Next(folders.Length)]}/m{random.Next(8)}.cs");
                try
                {
                    switch (random.Next(3))
                    {
                        case 0:
                            File.WriteAllText(file, "m");
                            break;
                        case 1:
                            File.Delete(file);
                            break;
                        default:
                            string target = s.P($"{folders[random.Next(folders.Length)]}/m{random.Next(8)}.cs");
                            if (File.Exists(file) && !File.Exists(target))
                            {
                                File.Move(file, target);
                            }

                            break;
                    }

                    Interlocked.Increment(ref changes);
                }
                catch (IOException)
                {
                }

                Thread.Sleep(random.Next(3));
            }
        });
        changer.Start();
        var watch = Stopwatch.StartNew();
        try
        {
            while (watch.Elapsed < TimeSpan.FromSeconds(3))
            {
                s.EvaluateWithSharedCache();
                builds++;
            }
        }
        finally
        {
            stop.Cancel();
            changer.Join();
        }

        s.Log.Add($"{changes} changes during {builds} builds.");
    }

    /// <summary>
    /// Gets the WSL path of a Windows path, quoted for a command line, since the scenario root may contain spaces.
    /// </summary>
    private static string WslPath(string windowsPath)
        => $"\"/mnt/{char.ToLowerInvariant(windowsPath[0])}{windowsPath.Substring(2).Replace('\\', '/')}\"";

    private const string WindowsShell = "/mnt/c/Windows/System32/cmd.exe";

    private static string UncPath(string linuxPath)
        => $@"\\wsl.localhost\{Environment.GetEnvironmentVariable("WSL_DISTRO_NAME")}{linuxPath.Replace('/', '\\')}";

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename(string oldPath, string newPath);

    /// <summary>
    /// Mounts a new ext4 image, steps the clock back into the second its cached folder last changed, adds a file there and
    /// steps the clock forward again.
    /// </summary>
    private static Scenario StepClockBack(string id, string title, string mkfsOptions) => new(id, title,
        Step("step the clock back, add a file, restore the clock", s =>
        {
            string folder = s.P("mnt/src");
            string times = s.Shell($"stat -c '%Y %y %z' '{folder}'").Trim();
            long seconds = long.Parse(times.Split(' ')[0], CultureInfo.InvariantCulture);
            double now = double.Parse(s.Shell("date +%s.%N").Trim(), CultureInfo.InvariantCulture);
            var watch = Stopwatch.StartNew();
            try
            {
                s.Shell($"date -s @{seconds}.300000000 > /dev/null && touch '{folder}/clock.cs'");
            }
            finally
            {
                s.Shell($"date -s @{(now + watch.Elapsed.TotalSeconds).ToString("F6", CultureInfo.InvariantCulture)} > /dev/null");
            }

            s.Log.Add($"src times before: {times}; after: {s.Shell($"stat -c '%y %z' '{folder}'").Trim()}");
        }))
    {
        Platforms = Platforms.Linux,
        OptIn = NeedsRoot,
        Requires = RequireRoot,
        Setup = s =>
        {
            Tree(s);
            s.Shell($"truncate -s 64M '{s.P("img")}' && mkfs.ext4 -q -F {mkfsOptions} '{s.P("img")}' && mkdir -p '{s.P("mnt")}' && mount -o loop '{s.P("img")}' '{s.P("mnt")}'");
            s.Write("mnt/src/m.cs");
        },
        GlobalProperties = s => Glob("src/**/*.cs", Path.Combine(s.P("mnt"), "src", "*.cs")),
        Cleanup = s => s.Shell($"umount '{s.P("mnt")}'", check: false),
    };

#if FEATURE_WINDOWSINTEROP
    private static unsafe SafeFileHandle OpenFolder(string path)
    {
        if (!NativeMethodsShared.IsWindows)
        {
            throw new PlatformNotSupportedException();
        }

        var handle = new SafeFileHandle((IntPtr)NativeFolder.Open(path, FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES).Value, ownsHandle: true);
        return handle.IsInvalid ? throw new IOException($"Can't open {path}: {Marshal.GetLastWin32Error()}") : handle;
    }

    private static bool CanOpen(string folder)
    {
        try
        {
            OpenFolder(folder).Dispose();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the position of the change journal of the volume that holds <paramref name="path"/>.
    /// </summary>
    private static USN_JOURNAL_DATA_V0 QueryJournal(string path)
    {
        if (!NativeMethodsShared.IsWindows)
        {
            throw new PlatformNotSupportedException();
        }

        HANDLE folder = NativeFolder.Open(path, FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES);
        try
        {
            if (!NativeFolder.IsRealPath(folder, path, out Guid volumeId, out _))
            {
                throw new IOException($"Can't find the volume of {path}.");
            }

            using JournalVolume volume = JournalVolume.TryOpen(volumeId, folder, out _) ?? throw new IOException($"Can't open the journal of {path}.");
            return volume.Query(out USN_JOURNAL_DATA_V0 journal) ? journal : throw new IOException($"Can't query the journal of {path}.");
        }
        finally
        {
            PInvoke.CloseHandle(folder);
        }
    }

    /// <summary>
    /// Creates and deletes <paramref name="count"/> files, adding unrelated records to the change journal.
    /// </summary>
    private static void Churn(ScenarioRun s, int count)
    {
        s.CreateDirectory("churn");
        for (int i = 0; i < count; i++)
        {
            string file = s.P($"churn/churn-{i % 1000}.tmp");
            File.WriteAllText(file, "c");
            File.Delete(file);
        }
    }
#endif
}
