# ADR-0113: Reuse a loaded workspace after evaluating its projects again

- Status: Accepted
- Date: 2026-12-31
- Amends: [ADR-0017](0017-bounded-read-only-workspace-reuse.md),
  [ADR-0111](0111-package-build-files-and-completeness.md)

## Context

[ADR-0017](0017-bounded-read-only-workspace-reuse.md) reuses a loaded workspace only when reading its
build files as text proves which files the load depends on. Text cannot settle a condition, a property
in a path or a wildcard. Almost every package with build files has one of these, and so does a project
outside the worktree. Such a workspace was loaded again for every request, however little had changed.

For a large solution that means minutes for each question.

## Decision

When the files alone do not prove that a workspace can be reused, rt evaluates its projects again. An
evaluation resolves conditions, properties, wildcards and imports, but runs no build step. The workspace
is reused only when all of these hold:

1. The input fingerprint of ADR-0017 is the same, and the loaded documents match the disk.
2. The evaluation gives the same result as before and after the load.
3. The fingerprint is still the same after that evaluation.
4. Every build step that a load can run is known to give the same result from the same input.

A workspace that the files alone prove is reused as before, without an evaluation.

### What the evaluation covers

Every project that the solution reaches through project references, in each target framework, both with
the properties of a load and with those of a real build. Completeness was decided by comparing the two.
The result holds:

- every property, item, item metadata value, item default and imported file;
- the content of every imported file outside the SDK, every project file, every restore result and every
  file that an item names;
- whether each file exists that the reference search could choose: hint paths, assemblies named like a
  reference, restored package folders and their assemblies, and installed targeting packs;
- the current commit of the repository that holds each project;
- the response files and solution build files that a real build would read, including those not there yet.

The SDK itself is part of the environment identity of ADR-0017. Build output that the SDK lists in its own
output folders is left out, because a load writes there.

### Which build steps are accepted

The targets that a load can run are followed from those that Roslyn and the SDK ask for, through their
dependencies and the targets hooked before and after them. A target is left out only when its condition
is false and uses no value that a running target can change.

Steps of the SDK are trusted, except when they run a command, ask another project for an unknown target or
use a task that another file registered. Any other target must be one of these:

- it only sets properties and items, writes messages, reads the identity of a named assembly or looks for
  a value in a list, and it uses only functions that work with their arguments. A file it asks for by
  `Exists` must be known from the evaluation, and is then recorded;
- it is one of the shipped steps in `ShippedLoadSteps`, compared as a whole.

A target of the first kind may not set a property, or add an item, that a step of the SDK then uses. The
SDK could look for files with it that nothing records. Items that only become files of the loaded solution,
such as `Compile`, are allowed, because the fingerprint covers those files. `Analyzer` is not: a load
ignores a missing analyzer, and nothing would notice when it appears. What a target
includes or removes may not come from metadata or from a property that a target sets, because either can
hold a wildcard. A property that names an item list counts as unknown until the targets run.

A target that replaces one of those that Roslyn and the SDK ask for is always a doubt.

A file that a machine adds to the SDK's own `ImportBefore` and `ImportAfter` folders, or as
`Custom.Before.*` or `Custom.After.*`, is not part of the
SDK, and neither is a file it imports.

Anything else is a **doubt**, and the workspace is loaded for each request as before. So are strong-name
keys, rulesets, custom assembly search paths, COM references, a `.NETFramework` reference without a hint
path, and a reference that gives another project its own properties.

### What evaluation does not settle

Unproven Git state, an unreadable solution, loaded signing options, and ambiguous or overriding environment
variables prevent reuse as before. So do the build files in the MSBuild extension folders when they cannot
be read or have changed since rt started. What those files contain is settled by the evaluation. When one
of these applies, no evaluation is done.

The `Load` and `Refresh` events carry the doubt as `ReuseDoubt`, and the daemon's log prints it, so that
a slow second request can be explained.

## Consequences

- A second request on an unchanged workspace costs two fingerprints and one evaluation, not a load.
- A load that needs an evaluation costs two more of them.
- Completeness is assessed for every request, reused or not, and by the same rules.
- A package with an unknown build step keeps its workspace slow. The log names the step. Supporting it
  means adding the step and a test.
- When only the loaded solution shows a project outside the worktree, the first load is not evaluated.
  The second is, and the third request reuses it. The log says so.
- A file that cannot be read, or an evaluation that fails, is a doubt. It never fails the request.
- Projects are evaluated side by side, each in its own MSBuild collection, and joined in a fixed order.

## Alternatives considered

- **Trust the fingerprint alone.** Rejected: a new file in a project outside the worktree, or a changed
  result of a condition, would go unnoticed, and a wrong `Complete` permits deleting code in use.
- **Trust any build step whose files are unchanged.** Rejected: a step can read the clock, the registry,
  the network or a file that nothing names.
- **Evaluate every workspace.** Rejected: the files already prove the simple ones, and more cheaply.
- **Run the design-time build again and compare.** Rejected: that is most of the cost of a load.
