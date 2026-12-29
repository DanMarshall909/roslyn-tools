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

## Decision

Completeness no longer requires reusable inputs. It accepts a non-reusable capture only when all
of these hold:

- the only files that prevent reuse are NuGet's two generated files and files inside restored
  packages;
- nothing else prevents reuse, such as an environment override or a solution path that cannot be
  resolved;
- every package and package build file in `project.assets.json` exists, and the project imports
  every build file the restore gave it;
- the declared packages, their versions and asset settings, and the project references still match
  the last restore, because a real build restores again when they do not;
- nothing outside the project changes the real build: no options in a response file, no
  solution that builds another configuration or platform, no extra properties passed to a
  referenced project, and no build events;
- every evaluated build file outside the SDK is **inert**, including the project itself and the
  outer build of a project with several target frameworks.

MSBuild reads three response files without being asked: the nearest `Directory.Build.rsp` at or above
the project or solution folder, `MSBuild.rsp` in that folder, and `MSBuild.rsp` beside MSBuild in the
selected SDK. Its documentation names only the last place for `MSBuild.rsp`, but a trial build with
SDK 10.0.405 used the project or solution folder too. A file with only comments passes no options.

A file is inert when nothing in it can make a real build compile something the load did not see.
It must not test properties that only a load, the command line or a solution build sets.
For targets this is an allow-list. The known safe steps are messages, copies to the publish
folder, one kind of write to the output folder, items and properties no other file mentions, and the exact steps
that Microsoft.NET.Test.Sdk, coverage packages and analyzer packages use. Anything else is a
doubt and keeps the workspace `Partial`. The `workspace:input-set` detail names the file and the
reason.

Two of those steps change what is compiled, so an indirect test must not reach them either, such as
a property that another target copies from `DesignTimeBuild`:

- the test entry point is accepted only with a condition and body that Microsoft.NET.Test.Sdk
  ships, and only when no other target mentions what it reads;
- an analyzer removal is accepted only when its whole target is one of the three that
  System.Text.Json and the Microsoft.Extensions packages ship, apart from the package's own names.
  The target that collects the analyzers must match too, nothing else may mention their names, and
  no target may set the switch that turns the removal on.

Whether another file mentions a name is decided by comparing whole words. MSBuild names may contain
a hyphen, which splits a word, so a name with a hyphen always counts as mentioned.

Properties and conditions outside targets cannot be listed in the same way, because packages may
define any. They are refused when they name a setting known to differ: design-time and solution
properties, properties of the build process, a test for a file in an output folder, and files, the
registry or the environment. A difference that is not on that list is not noticed. For example, a
test for build output is not recognised when its path comes from another property or a wildcard.

The other conditions do not change. Every imported build file is hashed as a required input
before it is read, all captures must agree, and the check that runs after semantic work accepts a
non-reusable capture only if it is identical to the one the load accepted.

Reuse does not change. A non-reusable workspace is loaded again for every request and is never
served from the cache.

| Reason inputs are not reusable | Completeness |
| --- | --- |
| Generated NuGet files and package files: present, unchanged and inert | Accepted |
| The same files: missing, not imported, changed during the load, or not inert | `Partial` |
| References changed since the last restore, or a real build is given other settings | `Partial` |
| Custom targets or tasks in the project or in `Directory.Build` files | `Partial` |
| Environment overrides, unresolved solution or restore paths, projects outside the worktree | `Partial` |
| Unproven Git or SourceLink state, strong-name key inputs | `Partial` |

The last row probably affects only reuse. The fingerprint does not say which of those causes
applied, so they are not accepted.

## Consequences

- Ordinary test projects and `netstandard2.0` libraries can be `Complete`.
- A package with a build step that is not on the list keeps its projects `Partial`, even when the
  step is harmless. Supporting it means adding the step and a test.
- A new version of Microsoft.NET.Test.Sdk that changes its entry-point target, or of an analyzer
  package that changes how it removes analyzers, gives `Partial` until the new steps are added.
- Projects with package build files still load again for each request.
- These checks apply only when package build files are what prevents reuse. A project without them
  is judged as before, so changed central versions, response files, solution mappings and similar
  settings are not noticed there. That gap is older than this decision.

## Alternatives considered

- **Accept every package build file that is present and unchanged.** Rejected: a package target
  can generate source that the load never sees, which would allow deletion of code in use.
- **List known package names.** Rejected: the content of a package decides what it does, and it
  changes between versions.
- **Follow package paths in the fingerprint so that the inputs become reusable.** Rejected here:
  it would loosen caching, and it would not show what the targets do.
- **Run the real build and compare.** Rejected: it is slow, writes files and runs arbitrary code.

## References

- Related ADRs: [0017](0017-bounded-read-only-workspace-reuse.md),
  [0021](0021-authoritative-workspace-acquisition-evidence.md),
  [0081](0081-bounded-cli-workspace-evidence.md)
- Related docs: [architecture overview](../architecture-overview.md),
  [workspace acquisition evidence](../workspace-acquisition-preview.md)
