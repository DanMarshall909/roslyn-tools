---
tags:
  - architecture
  - daemon
  - linux
ticket: rt-014
severity: High
status: Resolved
area: architecture
owner: ""
reported: 2026-08-26
summary: "rt daemon start reports ready on Linux, but the spawned daemon exits with its launcher"
---

# Keep a manually started daemon alive on Linux

## Context

During the command-port migration design session, the published Release apphost was
used to start the daemon:

```text
$ src/RoslynTools.Cli/bin/Release/net10.0/rt daemon start
[rt-daemon] PID 1618970 listening on /tmp/CoreFxPipe_rt-daemon
Daemon ready. PID 1618970
```

The launcher exited successfully, but the daemon process disappeared immediately.
`rt daemon status` then reported `STOPPED (stale)`, and a typed `outline` invocation
reported that the daemon was unavailable. The daemon log contains `daemon ready` but
no clean `daemon stopped` entry.

This contradicts the manual lifecycle contract in ADR-0006: `rt daemon start` should
remain resident until `rt daemon stop`.

## Acceptance Criteria

- [x] On Linux, `rt daemon start` returns after readiness while the spawned daemon remains alive.
- [x] A subsequent typed CLI command connects to that daemon successfully.
- [x] `rt daemon stop` terminates it and removes `~/.rt/daemon.json`.
- [x] The spawned process is detached without sending daemon stdout or stderr into command result output.
- [x] A process-level regression test covers start, launcher exit, command invocation, and stop.

## Resolution (2026-12-29)

The command is now `rt maintainer daemon start`. On `main` at `aaf5c4ce` the daemon
already outlived a launcher that exited normally. It still died, with no
`daemon stopped` log entry, when its starter's terminal closed or its starter's process
group was signalled: it stayed in that command's session and process group. Ctrl+C there
stopped it too. An agent that ends a finished command's process group does the same.
That may be what the original report saw; the original failure itself was not reproduced.

The daemon now calls `setsid` as it starts (`DaemonSession.LeaveStarter`), so it leads a
session of its own. `DaemonSessionProcessTests` starts a real daemon by hand, fails when
it shares its starter's session, runs a typed command against it, and stops it.

A daemon still ends when the container, sandbox or control group it runs in is ended.

Checked on Linux x64 with a Release build, before and after the change:

| Event after `daemon start` | Before | After |
|---|---|---|
| Terminal closed (`ssh -tt`, then hang up) | daemon gone | running, served a typed command |
| `SIGHUP` to the starter's process group | daemon gone | running |
| `SIGINT` to the starter's process group | daemon stopped | running |

Not changed: a daemon started by hand still exits when idle
([ADR-0110](../../../adr/0110-single-shared-engine.md)), which replaces the ADR-0006
contract quoted above. Windows is unchanged and macOS was not run.
