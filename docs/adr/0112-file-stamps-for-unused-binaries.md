# ADR-0112: File stamps for binaries that no project uses

- Status: Accepted
- Date: 2026-12-30
- Amends: [ADR-0017](0017-bounded-read-only-workspace-reuse.md)

## Context

[ADR-0017](0017-bounded-read-only-workspace-reuse.md) fingerprints every relevant file in the
worktree by content. Relevant files include every DLL, executable and Windows metadata file, wherever
it lies, because one of them could be a reference. One load takes about ten fingerprints.

In a repository that holds other checkouts, build output or test data, almost all of that reading is
of binaries that the solution cannot use. One measured fingerprint read 7.4 GB, of which 7.33 GB was
such binaries.

A load is also thrown away and repeated when any input changes while it runs. Git's configuration is
an input, and Git rewrites the shared file whenever a branch is created or pushed in any linked
worktree. Nothing recorded why a load was thrown away.

## Decision

### Which files are read

The content of a file is still read when a project could use it:

- every relevant file that is not a binary, wherever it lies;
- every binary in the folder of a project that the solution reaches, directly or through project
  references, including references declared in imported and shared build files;
- every binary that a build file names (hint path, reference, analyzer, item) or that the loaded
  solution uses;
- every binary in a folder that a reached project builds into, such as `artifacts`.

A reached build file can name a path that is known only to MSBuild, because it holds a property or a
wildcard, or is relative in a shared build file.
Such a path counts for everything that it could mean: the files in the folder it starts in,
and those with the name it ends in. A name with wildcards counts for the files that it matches. A
property value or a later `..` can lead out of the starting folder, so that folder alone is not enough
then. When neither the folder nor the name settles it, every binary is read. Folders that a build file
adds to the reference search, such as `ReferencePath`, count as used in the same way.

For any other binary in the worktree the fingerprint holds a **stamp**: volume, file ID, length,
modified time and change time. A binary that is added, removed, moved or edited still changes the
fingerprint.

### When a stamp is trusted

Windows moves the change time on every ordinary write, also when the length stays the same and the
modified time is put back. A stamp is used only when:

- Windows confirms that the file is on a local NTFS or ReFS volume;
- the change time is at least 50 ms old, so that a second write within one clock step cannot hide.
  A more recent file is stamped again after a short wait.

In every other case, including all files on Linux and macOS, the content is read as before.

An edit through a memory-mapped view does not move the change time, so a stamp misses it. That is why
stamps never stand in for a file that a project could use.

### Git configuration

`branch.*` settings are left out, both from the configuration files and from Git's effective
configuration. They hold which remote a branch tracks, which the build does not read. Every other
setting still counts. Text that could be something else is kept, and output of an unexpected form makes
the inputs non-reusable.

### Discarded loads

Each load that is thrown away is recorded as a `Discard` event with the reason, the number of changed
inputs and the names of the first ten. Configuration values are never recorded. The error after two
failed attempts gives the same names.

An entry that is already known to be non-reusable is loaded again without checking its inputs first.

## Consequences

- The cost of a fingerprint follows the size of the solution, not of everything stored beside it.
- Completeness ([ADR-0111](0111-package-build-files-and-completeness.md)) is decided as before.
- A build that writes binaries inside the worktree during a load still throws that load away. The
  `Discard` event now shows it.

## Alternatives considered

- Remember the hash of every file by its stamp: rejected because a memory-mapped edit of a file that a
  project uses would go unnoticed.
- Leave unused binaries out: rejected because a file that is added or replaced could become a
  reference, and the stamp is cheap.
- Trust length and modified time: rejected because an edit can keep both.
