---
title: Refactor safely
description: Gather semantic evidence, preview a refactoring, and apply reviewed changes across your C# solution with Roslyn Tools.
order: 6
section: Refactoring
---

Gather semantic evidence through the CLI or MCP before changing code. An MCP host with startup repository approval exposes eligible refactoring tools with dry-run defaults. The workflow below uses the CLI: establish the workspace, select the symbol, preview the operation, then verify the repository diff.

## Preview before applying

Use `--dry-run` to inspect the intended source changes:

```powershell
rt refactor rename BookingService ReservationService \
  --solution MyApp.slnx --dry-run
```

For automation, request a structured format so the plan can be inspected without parsing rendered text:

```powershell
rt refactor move BookingService --to src/Reservations \
  --solution MyApp.slnx --dry-run --json
```

After applying a change, review `git diff` and run the owning build and tests.

## Make ambiguity repeatable

Commands that need a user choice can read and write a decisions file:

```powershell
rt refactor rename OldName NewName \
  --solution MyApp.slnx --decisions .rt-decisions.yml
```

When choices remain unresolved, `rt` records the candidates and exits with code `2`. Fill in the `choose:` values and rerun the same command. This turns an interactive choice into a reviewable input.

## Understand confidence limits

Closed-world claims require a complete workspace and evidence that relevant consumers are visible. Reflection, dependency injection, serialization, markup, generators, and external consumers can make apparently unused code reachable.

`delete-unreferenced` therefore prepares a deletion candidate rather than promising universal safety. Keep public and externally visible symbols unless the declared completeness and confidence policy supports the conclusion.

## Use narrow operations

Prefer the operation that expresses the intended change—`rename`, `move`, `extract-method`, `make-async`, or another focused refactoring—over a broad mechanical rewrite. Narrow commands produce clearer plans, smaller diffs, and more meaningful verification.

## Review what a shared literal means

Two literals with the same text do not always mean the same thing. `replace-with-constant` swaps the literals that repeat an existing `const string` for the constant, across every project that can see it. Its preview lists each candidate with an id, its file, line, member and source line, and gives a review token:

```powershell
rt refactor replace-with-constant --constant MyApp.WordXml.ParagraphProperties --solution MyApp.slnx
rt refactor replace-with-constant --constant MyApp.WordXml.ParagraphProperties --exclude "src/Legacy/Reader.cs:Reader.Read#1" --solution MyApp.slnx
rt refactor replace-with-constant --constant MyApp.WordXml.ParagraphProperties --exclude "src/Legacy/Reader.cs:Reader.Read#1" --reviewed 3f9c0a1b2c3d4e5f --dry-run false --solution MyApp.slnx
```

Read the list before applying.

- Leave out a candidate whose text only happens to match with `--exclude <id>` (or a whole file or folder), or keep only the right ones with `--include <id>`. An id names the file, the member and the literal's place in it, so it survives lines moving. A line number is not an id, and is refused.
- Run the preview again with your choices, then apply that same command with `--reviewed <token>`. The token is a hash of each candidate's id and source line and of which ones are replaced, so the apply refuses if a candidate's line changed, a candidate appeared or went, or its `--path`, `--include` or `--exclude` would replace other literals than the preview listed. It does not notice edits elsewhere in the file.
- A project built for several target frameworks is searched once, and so is every project that references any of its builds. A file is read as its first framework compiles it: a literal inside `#if` for another framework is not listed.
- Where adding a `using` would make another name in the file ambiguous, the site names the constant in full instead (`FullyQualified` in the result). The edit is compiled before and after, and a file it would break is skipped.
- If part of the workspace did not load, its files were not searched: the result lists the failures, and the apply refuses unless you pass `--allow-partial`.
- Literals inside other `const` declarations, `static readonly` initializers and interpolated strings, sites the constant cannot reach, and files also compiled by a project that cannot see the constant are reported as skipped, with the reason.
