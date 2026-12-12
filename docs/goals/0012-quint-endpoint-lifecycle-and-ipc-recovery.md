# Goal 0012 — Cross-process endpoint lifecycle, multiplexed IPC and generation recovery

Status: Provisional — refine against accepted 0011 and the current Zig/F# endpoint implementation before activation.

Prerequisite: Accepted goal 0011.

## Purpose

Make fsion's cross-process endpoint ownership, multiplexed connection lifecycle and daemon-generation recovery verifiably safe under racing clients, wedged or tainted turns, and daemon replacement. One bad script must not corrupt ownership, strand a batch stream or silently continue a named session against lost state.

Read [Core Design](../core-design.md), [Runtime Invariants](../runtime-invariants.md), [Converged Specification](../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Scope

Model the client/daemon boundary for cold start, request service and replacement:

- `AutoStartLock`: per-endpoint 30 s startup lease, 500 ms post-lock re-probe, holder spawns only when the endpoint is still absent, and waiters connect but never spawn. Windows uses `.busy`/`ERROR_PIPE_BUSY` plus the standby `NamedPipeServerStream`; POSIX uses the `flock` lockfile and an idempotent `UnixListener.Stop()` that never unlinks a successor's socket.
- Endpoint ownership and release: listener bind after `SessionHost` initialization, explicit stop/restart, working-directory/environment handoff during respawn, and no new admission after the drain boundary.
- Both retirement sources: `ExecutionReport.Wedged` and `.Tainted` stop the listener, release endpoint ownership immediately, preserve the observed run outcome (a wedged evaluation reports its timeout outcome; taint preserves the real exit code/output), spawn a replacement generation when not oneshot, let healthy siblings finish up to the 60 s ceiling, then apply the hard-kill backstop. A cooperative `--timeout` is not taint.
- Strict `--no-daemon`: a fresh private endpoint, explicit `--pipe` rejected, collision fails closed, and no shared daemon or replacement generation is used.
- Named-session generation tombstones: private `<Ipc.runtimeStateDirectory()>/<endpoint-hash>/*.gen` files, startup pruning at `max(session TTL, 24 h)`, explicit `Shutdown` deletion, `Wedged`/`Tainted` preservation, `--reset` deletion, TTL sweep only for the current generation, and `IsGenerationLostBeforeAcquire`/`IsGenerationLostAfterAcquire` races with concurrent reset and expiry.
- Multiplexed `Server.handleConnection`: one reader task owns framing for the connection lifetime, a bounded 16-item request queue, `sendGate` for all responses, `StdinChunk` routing only to the active `Execute`, `PullStdinStream` detachment before `Executed`, late-chunk discard, sequential request service, and close on `Shutdown`, oneshot completion, EOF or retirement.
- `fsion batch`: one keep-alive connection across NDJSON items, `isAlive` probing before reuse, and a single reconnect only for `not_delivered` or a reused connection's `eof_before_response`; a half-read frame or expired deadline never reuses the stream. At-most-once execution after accepted bytes, never exactly-once delivery.

Model Windows and POSIX ownership at an explicit abstract boundary; do not claim that OS locks, pipe semantics, process scheduling, or arbitrary scripts are proved correct. Do not claim exactly-once execution or delivery.

## Current implementation surface

`src/fsion-client/daemon.zig` owns `ensureDaemon`/`startUnderLease`; `src/fsion-client/win32.zig` and `src/fsion-client/posix.zig` own `AutoStartLock`, `src/fsion-client/wintransport.zig` and `src/fsion-client/posix.zig` own `Connection`; `src/fsion-client/batch.zig` owns the keep-alive retry loop. `src/Fsion.Protocol/Ipc.fs` owns `WindowsListener` standby pipes, `UnixListener`, `spawnDetached` and `runtimeStateDirectory`; `src/fsiond/Server.fs` owns `handleConnection`, `retire` and `respawn`; `src/fsiond/Program.fs` owns process ownership and the oneshot lane; `src/fsiond/SessionLifecycle.fs` owns `.gen` tombstones and generation-lost checks. Existing probes: `tests/Fsion.Tests/SeamDTests.fs`, `tests/Fsion.Tests/RecoveryTests.fs`, `tests/Fsion.Tests/LifecycleTests.fs`, `tests/Fsion.Tests/BatchTests.fs` and `tests/Fsion.Tests/SessionTests.fs`.

## Provisional basis for acceptance

- An executable Quint model allows multiple clients, competing cold starts, `.busy` attach, lease waiters, old and replacement generations, wedge/taint retirement, batch reconnects, named-session reset/TTL and oneshot runs.
- Model checking establishes exclusive effective endpoint ownership, no duplicate spawn while a live endpoint answers, no new admission after the drain boundary, at-most-one terminal response per request, no unlink of a successor's socket, correct tombstone lifecycle, and explicit generation loss until `--reset`. The model distinguishes graceful drain, explicit stop, crashes and the hard retirement backstop; taint and wedge share the non-collateral path but preserve different run outcomes.
- The verification uses the `formal` harness and dedicated Linux CI job established by 0011; it does not expand the 3-OS × 2-TFM `gate` matrix or add shipping dependencies. Use the same `quint verify --backend=tlc` plus `quint run` preference, and report finite bounds and platform-specific evidence separately.
- Code conformance is deterministic `Fsion.Tests` regression tests encoding concrete boundary or counterexample scenarios discovered by the model, including a healthy overlapping request, a replacement-generation request, a batch stale-EOF retry, a named-session generation loss and a private-tombstone reset. It is not a sprawling cross-process MBT framework or a second mock implementation; test daemons stay isolated per repository rules.
- Counterexamples, unproved progress conditions and any platform-specific gaps are explicit. Existing runtime, packaging and IPC tests remain valid.

Before activation, refine the model boundary against the accepted 0011 admission model and the current `Ipc.fs`, `Server.fs`, `daemon.zig` and `batch.zig` behavior; choose a finite client/generation/tombstone configuration that fits the feedback window; and resolve whether any cross-generation tombstone property is already established by 0011's lock model. Preserve 0011's harness, evidence conventions and runtime contracts.

## Evidence and stopping conditions

Use the repository-owned `formal` entry point and record the Quint and backend versions, model parameters, assumptions, explored bounds or completeness status, property results and any counterexamples. Distinguish simulation from exhaustive TLC checking, bounded safety from unbounded guarantees, and model results from implementation conformance. Ensure the intended competing actions and failure paths are reachable; demonstrate non-vacuity with a deliberately broken rule. Model-to-implementation evidence must exercise real fsion code, not a shadow model. Retain useful failing traces as reproducible regressions where feasible. A model that passes while a known in-scope implementation violation remains unresolved is not completion.

Stop and report immediately if user-only information is missing at the start; otherwise choose and report reversible defaults. Stop rather than weaken a contract, hide a counterexample, or make an irreversible or out-of-scope decision. If a contradiction or resource limit prevents acceptance, report the exact blocked property and evidence instead of claiming success. End with an evidence-to-criterion mapping and explicit residual gaps. Preserve existing relevant tests and run the applicable repository gate; do not claim results on untested OS/TFM combinations.
