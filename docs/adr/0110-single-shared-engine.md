# ADR-0110: One shared engine per user

- Status: Accepted
- Date: 2026-12-25
- Stories: single rt instance

## Context

Each Claude session starts its own MCP host. The daemon was off by default, so each
host could load its own copy of the same solution. Turning the daemon on did not
stop this:

- a busy daemon looked absent after one second, so clients loaded their own copy;
- a ten-second limit cut off cold loads, which can take minutes;
- previews and mutations always loaded in the calling process.

## Decision

At most one `rt` process per user holds a loaded workspace.

**The lock decides.** An operating-system lock on `engine.lock` is the authority. The
file is in `~/.rt`, or in `RT_STATE_DIR` when set. The operating system frees the
lock when its owner exits or crashes.

**The daemon is on by default** and holds the lock for its whole life.

**MCP hosts are thin.** There is still one per client, because stdio requires it. A
host never loads a workspace. Every command that needs one goes to the daemon,
previews and mutations included. If the daemon cannot be reached, the call returns a
typed error. The host does not load the solution itself. The one exception is the
installation-only `doctor` check: it loads no workspace and stays in the host, so it can
still answer when the daemon is what is broken.

**The CLI** sends daemon-preferred read-only commands to the daemon. A command that
must run in its own process asks the daemon to finish and stop, takes the lock, and
holds it until the process exits. The same applies when the CLI cannot start a daemon.

**One operation at a time.** The daemon accepts many clients at once but runs their
operations one after another, because services share a workspace loader.

**No response deadline.** Every connection starts with a greeting, so a client knows
whether its request could have been accepted. A client resends only a request that
provably never ran. A mutation is never resent after dispatch.

**One MSBuild per process.** When a request needs another SDK, the daemon finishes,
exits and is replaced. With `daemon.autoStart=false` nothing is replaced and the caller
gets the SDK mismatch as an error.

**The pipe** is named for the user and the state directory. The operating system
restricts it to the current user (`PipeOptions.CurrentUserOnly`). This meets the
[ADR-0009](0009-authenticated-daemon-endpoints.md) requirement for peer identity
enforced by the operating system. The root given by an invocation's
`--trust-repository` travels with its request and applies to that request only.

**Opting out.** `RT_DAEMON_EXPERIMENT=0` or `daemon.enabled=false` turns the daemon
off. This also gives up the guarantee: each process then loads its own workspace.

## Consequences

- Sessions share one loaded solution.
- A slow load delays every other client.
- A CLI mutation stops the daemon, so the warm cache is lost.
- Alternating between repositories pinned to different SDKs reloads each time.
- `solid_review` through MCP reads its API key from the environment of the process
  that started the daemon.
- A daemon started by hand also exits when idle. ADR-0006 kept it until stopped.
- An `rt` build older than this decision does not take the lock, so update the CLI and
  the MCP host together and restart open clients.
- The daemon now runs MCP-visible mutations. Before, it ran read-only operations only.

## Alternatives considered

- One daemon per SDK: rejected because it is more than one instance.
- Load locally when the daemon is unavailable: rejected because that caused the duplicates.
- Run operations concurrently now: rejected because the shared loader disposes its previous workspace.

## References

- Related ADRs: [0006](0006-mcp-lazy-daemon-lifetime.md), [0008](0008-daemon-transparent-passthrough-phase.md), [0009](0009-authenticated-daemon-endpoints.md), [0017](0017-bounded-read-only-workspace-reuse.md), [0055](0055-daemon-legacy-control-only.md)
- Related docs: [architecture overview](../architecture-overview.md)
