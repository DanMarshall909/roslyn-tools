---
title: Discover workflows
description: Find the right semantic operation from a plain-language goal, Git context, or the generated command catalogue.
order: 3
section: Workflows
---

Roslyn Tools keeps command metadata in the command implementation and projects it into help, suggestions, and host schemas. Start from the task you need to complete, then inspect the exact command contract before invoking it.

## Ask for a suggestion

Pass a plain-language goal to `suggest`:

```powershell
rt suggest "understand an unfamiliar service and its callers"
rt suggest "rename a public type safely"
rt suggest "find architecture cycles"
```

Run `rt suggest` without a query to classify the current Git changes and recommend relevant next steps. Suggestions never execute their follow-on commands automatically.

## Prime an agent session

`prime` emits a compact guide to the installed command surface:

```powershell
rt prime
```

MCP clients invoke `prime` with an empty object and receive the same structured primer, less any tool the host does not offer. It is intended for coding agents that need the product's operating rules without loading the complete human-formatted reference.

The primer serves both hosts. `hotCommands` holds `rt` commands for a CLI session. `mcpTools` names the MCP tools to start with, and `mcpNote` gives the rules for calling them. Each tool's input schema gives its arguments.

An MCP client also receives short `instructions` when it connects, before it reads any tool schema:

- Pass `solution` as an absolute `.sln` or `.slnx` path.
- Find a symbol with `search_symbols`, then inspect it by its fully qualified name.
- A tool that changes code only previews until told to apply. For most tools that is the dry-run parameter set to false; a few also need an `apply` or `reviewed` parameter.

Both the instructions and `mcpTools` name only the tools the host offers. If an MCP policy hides a tool, the host leaves it out.

## Browse the canonical catalogue

Use `dump-help` when you need deterministic command metadata:

```powershell
rt dump-help --compact
rt dump-help --json
rt dump-help --yaml
```

The catalogue includes names, categories, examples, options, maturity, effects, and supported formats. It is generated from the same definitions used by the CLI and MCP host.
Check a command's `Output` line in `--help` before choosing a format flag.
An unsupported explicit format exits with an error that lists the supported
formats before the command loads a solution.

## Use command groups

Public operations fall into three intent-oriented groups:

| Group | Purpose | Examples |
| --- | --- | --- |
| `inspect` | Read symbols and source relationships | `describe`, `outline`, `source`, `relationships` |
| `analyze` | Evaluate solution-wide structure and quality | `complexity`, `dependency-graph`, `circular-deps` |
| `refactor` | Prepare or apply source changes | `rename`, `move`, `extract-method` |

Unambiguous commands may also be available directly at the root. Prefer the grouped form in documentation and automation because it makes intent visible.

Continue with [semantic inspection](/docs/inspecting-code/) or [solution analysis](/docs/analyzing-solutions/).
