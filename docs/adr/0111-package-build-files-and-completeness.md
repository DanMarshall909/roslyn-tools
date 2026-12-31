# ADR-0111: Package build files and workspace completeness

- Status: Accepted
- Date: 2026-12-29

## Context

A NuGet package can add MSBuild files to a project. NuGet lists them in two generated files,
`obj/<project>.nuget.g.props` and `obj/<project>.nuget.g.targets`. The input fingerprint cannot
follow the package paths in those files without running MSBuild, so it marks the inputs as
non-reusable: a loaded workspace must not be kept and served again.

[ADR-0021](0021-authoritative-workspace-acquisition-evidence.md) also used that mark to decide
completeness. Any project that referenced xUnit, or targeted `netstandard2.0`, was therefore
`Partial`. `find-unused` gave low confidence and `delete-unreferenced` refused to run, although
everything had loaded.

The two questions are different. Reuse asks whether a later change would be noticed.
Completeness asks whether this load saw everything the real build compiles. A package can still
break the second one: a target that the load skips can add source, and a method used only there
would look unused.

The same is true without any package build file. A project can ask in a condition whether it is being
loaded or built, and a response file or solution mapping can change what a real build compiles. Such
a project can have reusable inputs, so reusable inputs alone do not prove completeness either.

## Decision

Completeness no longer follows from reusable inputs, and no longer requires them. Two checks decide it.

### Every project: no known cause for a different build

Each project is evaluated twice with MSBuild: with the properties the load uses, and with those a
real build of the solution uses. The two are compared: property values, item definitions, items and
imports. What the SDK's own files do differently for a load is expected, so a property, item
definition or import counts only when it comes from another file. Any difference in items counts. For
a project with several target frameworks the outer evaluation and each framework are compared. A
shared file that sets a default for a property is no difference when the other evaluation was given
that same value.

This compares results, so it needs no list of the properties that differ. It replaces the list of
design-time and solution properties that this decision first used.

A comparison of evaluations cannot see what targets do, or what is outside the project. These known
causes are therefore checked as well:

- the declared packages, their versions and asset settings, or the project references no longer match
  the last restore, or the project does not import a build file the restore gave it;
- a response file passes an option that can change the build. Options that only choose what is shown or
  how many processes run are accepted;
- the solution cannot be read, builds a project with another configuration, or does not build every
  project for one platform;
- `Directory.Solution.props`, `Directory.Solution.targets`, or a `before.` or `after.` targets file
  beside the solution does more than show messages and set its own properties;
- a project passes `Targets`, properties, a configuration or a platform to a referenced project. A
  `SetTargetFramework` that names only a target framework is accepted;
- a project removes the configuration, the platform or a solution property from what a referenced
  project is given;
- a project has a build event;
- a file of the project itself has a target that does more than show messages and set what nothing else
  reads, or that replaces an SDK target that is not empty;
- a condition outside a target tests for a file in an output folder of the project, or its compiler
  items come from there;
- a project copies a C# file to where a project compiles it, or into a project folder outside the
  output of the project nearest to it.

A cause keeps the workspace `Partial`, and the `workspace:input-set` detail names the file and the
reason. Ordinary projects have none of them. The stricter rules below are not applied to every project,
because they reject any build step they do not know.

A load also passes `Configuration` and `Platform`, as a solution build does. Without them, a
`Directory.Build.props` that tests the configuration was loaded wrongly, because the SDK sets its
default later. The configuration is `Debug` unless the environment sets another. The platform is the
one the solution gives its C# projects, for the solution platform that the environment selects or
else the default one. A load gives every project the same platform, so a solution that mixes them is
loaded as `AnyCPU` and is `Partial`.

A `.slnx` file is read with the reader that Roslyn's workspace uses, and a `.sln` file with MSBuild. The
MSBuild of a .NET 8 SDK cannot read `.slnx`, but Visual Studio can open such a solution, and its projects
can be built one by one. The result therefore depends on what the file says, not on the selected SDK.

A project that the solution leaves out of its build is still loaded and compared, and does not make the
workspace `Partial`. The load then sees more source than the solution build compiles, never less, so
code that only this project uses is not reported as unused. In a trial with SDK 10.0.405, a solution
build failed when a project it does build used code from such a project.

### Projects with package build files: everything must be known

A non-reusable capture is accepted only when there is no known cause and all of these hold:

- the only files that prevent reuse are NuGet's two generated files, files inside restored
  packages, and shared build files whose only fault is that they set `UseArtifactsOutput`;
- nothing else prevents reuse, such as an environment override or a solution path that cannot be
  resolved;
- every package and package build file in `project.assets.json` exists;
- no reference keeps properties away from the referenced project;
- every evaluated build file outside the SDK is **inert**, including the project itself and the
  outer build of a project with several target frameworks.

MSBuild reads three response files without being asked: the nearest `Directory.Build.rsp` at or above
the project or solution folder, `MSBuild.rsp` in that folder, and `MSBuild.rsp` beside MSBuild in the
selected SDK. Its documentation names only the last place for `MSBuild.rsp`, but a trial build with
SDK 10.0.405 used the project or solution folder too. A file with only comments passes no options.

A file is inert when nothing in it can make a real build compile something the load did not see.
It must not test properties of the build process.
Outside targets it must not:

- set a property that the SDK uses to decide which targets run, such as `BuildDependsOn`;
- add the items the SDK makes from project references to decide which projects to build;
- give an item a destination, such as `Link`, that is rooted or contains `..`, because the copy could
  replace the source of a project that is built later.

The names in the first two come from the SDK's own targets.

For targets this is an allow-list. An unknown target may only show messages, set items and properties
that nothing outside the targets of its own file mentions, and depend on other targets in the checked
files. It may not write or copy files, call a target, or depend on an SDK target. A target that does
more is accepted only when the whole target is one that a known package ships, including its schedule
and condition. Anything else is a doubt and keeps the workspace `Partial`. The `workspace:input-set`
detail names the file and the reason.

The shipped targets are:

- the test entry point is accepted only with a condition and body that Microsoft.NET.Test.Sdk
  ships, and only when no other target mentions what it reads;
- an analyzer removal is accepted only when its whole target is one of the three that
  System.Text.Json and the Microsoft.Extensions packages ship, apart from the package's own names.
  The target that collects the analyzers must match too, nothing else may mention their names, and
  no target may set the switch that turns the removal on;
- a coverage target is accepted only when it is one that coverlet.collector 6.0.0, 10.0.0 or 10.1.1,
  or Microsoft.CodeCoverage 17.8.0, 18.4.0, 18.11.0 or 18.12.0, ships. These copy the collector when
  the project is published, and write one list of source folders beside the compiled output. The
  properties that choose which target they run must be as shipped too, and nothing else may mention
  the names they use or add to the list of referenced projects they ask. The evaluated publish folder
  must be inside a `bin` or `artifacts` folder, because many properties can move it.

The SDK reads some names from properties and items, such as the properties it passes to source
generators. A value can give a name escaped, so the values that these files give to properties, items
and metadata are searched as well as their text. A property value that contains items is not known
until a target uses it, so it counts as mentioning every name.

Whether another file mentions a name is decided by comparing whole words. MSBuild names may contain
a hyphen, which splits a word, so a name with a hyphen always counts as mentioned.

Conditions outside targets are also refused when they name properties of the build process, a test
for a file in an output folder, and files, the registry or the environment. Two evaluations in one
process agree on those, so the comparison cannot find them.

### Warnings about vulnerable packages

NuGet checks restored packages for known vulnerabilities and gives the warnings NU1901 to NU1904. They
depend on the day the restore ran, and say nothing about what a build compiles. They do not affect
completeness. Results that describe the workspace, such as those of `find-unused`, and the result of
`replace-with-constant` show them as warnings with their code and project. A shortened result shows at most
24 kinds of message, and its evidence summary says how many it left out. Other commands, such as
`delete-unreferenced` and `ci check`, do not report workspace warnings in their results;
`--show-workspace-warnings` prints them. `ci check` and `replace-with-constant` do not count them as load
failures.

Roslyn reports every warning of a load as a failure, without its code. The text is therefore compared with
the restore result, `project.assets.json`, which has both. It must be the whole text Roslyn gives for that
project and message, in the language Roslyn uses, and the restore must have recorded that message only as
one of these warnings.

Every other message of the restore keeps the workspace `Partial`. So does one of these warnings that the
project's properties turn into an error, because a real build then fails. For a project with several target
frameworks, one framework that does so is enough, although the build may then still succeed. NU1900 and NU1905 say that the
vulnerability data could not be read. They are left as they are, and so are `Partial`.

### What is still not noticed

- Options the user gives on the command line of the real build, such as `-p:Extra=true` or
  `-c Release`.
- `Configuration` or `Platform` set only in the shell that sends a request. The shared daemon uses the
  environment it was started with.
- In a project without package build files, a condition that reads the environment, or a file outside
  the project's output folders.
- An `Analyzer` item, reference or import that points at the output of another project.
- A project that reads the project entries inside `CurrentSolutionConfigurationContents`. The comparison
  passes a value without entries, so it only finds projects that test whether the property is set.
- Two projects at the root of a `.slnx` file with the same `DisplayName`. MSBuild refuses to build such a
  solution, but the load accepts it.
- A response file or solution build file outside the repository that changes after the load, while the
  loaded workspace is reused because its files alone prove it. The evaluation of
  [ADR-0113](0113-reuse-after-evaluating-again.md) covers these files.

The other conditions do not change. Every imported build file is hashed as a required input
before it is read, all captures must agree, and the check that runs after semantic work accepts a
non-reusable capture only if it is identical to the one the load accepted.

This decision does not change reuse. [ADR-0113](0113-reuse-after-evaluating-again.md) decides when a
workspace that is non-reusable here can still be served from the cache.

| What prevents reuse | Completeness |
| --- | --- |
| None: the inputs are reusable, and there is no known cause | Accepted |
| None: the inputs are reusable, but there is a known cause | `Partial` |
| Generated NuGet files and package files: present, unchanged and inert | Accepted |
| `UseArtifactsOutput` in a shared build file | Accepted |
| The same files: missing, not imported, changed during the load, or not inert | `Partial` |
| None: the only message is a warning about a vulnerable package | Accepted |
| Custom targets or tasks in the project or in `Directory.Build` files | `Partial` |
| Environment overrides, unresolved solution or restore paths, projects outside the worktree | `Partial` |
| Unproven Git or SourceLink state, strong-name key inputs | `Partial` |

The last row probably affects only reuse. The fingerprint does not say which of those causes
applied, so they are not accepted.

## Consequences

- Ordinary test projects and `netstandard2.0` libraries can be `Complete`.
- A package with a build step that is not on the list keeps its projects `Partial`, even when the
  step is harmless. Supporting it means adding the step and a test.
- A new version of Microsoft.NET.Test.Sdk or of a coverage or analyzer package that changes one of
  these targets gives `Partial` until the new form is added.
- Packages that declare their own build task, such as coverlet.msbuild and Shouldly, keep their
  projects `Partial`.
- Projects with package build files are reused only under
  [ADR-0113](0113-reuse-after-evaluating-again.md).
- A project that uses one of the known causes becomes `Partial` although it was `Complete` before. The
  message says which file to change.
- Each load evaluates a project once more than before, or once more for each target framework.

## Alternatives considered

- **Accept every package build file that is present and unchanged.** Rejected: a package target
  can generate source that the load never sees, which would allow deletion of code in use.
- **List known package names.** Rejected: the content of a package decides what it does, and it
  changes between versions.
- **Follow package paths in the fingerprint so that the inputs become reusable.** Rejected here:
  it would loosen caching, and it would not show what the targets do.
- **Apply the strict rules to every project.** Rejected: any custom target would make an ordinary
  project `Partial`.
- **List the properties that differ between a load and a build.** Rejected: the list came from one SDK
  version, and it did not follow a value through another property.
- **Look for the word vulnerability in Roslyn's text.** Rejected: the text is translated, and another message
  could contain it.
- **Accept every restore warning.** Rejected: some of them say that another package version or another
  framework was used than the project asks for.
- **Run the real build and compare.** Rejected: it is slow, writes files and runs arbitrary code.

## References

- Related ADRs: [0017](0017-bounded-read-only-workspace-reuse.md),
  [0021](0021-authoritative-workspace-acquisition-evidence.md),
  [0081](0081-bounded-cli-workspace-evidence.md)
- Related docs: [architecture overview](../architecture-overview.md),
  [workspace acquisition evidence](../workspace-acquisition-preview.md)
