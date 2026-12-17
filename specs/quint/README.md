# Quint models — reactor admission and cross-process endpoint lifecycle

Executable models of the two high-risk fsiond coordination layers: the in-process admission path
that a turn walks before it evaluates, and the cross-process endpoint/daemon lifecycle above it.
They find bad interleavings between hook isolation, process-state epochs, file-prelude
publication, warm-pool retention, named-session ownership, startup leases, endpoint ownership,
Wedged/Tainted retirement, generation tombstones, multiplexed IPC and batch reconnects; they are
not models of the CLR, FCS, filesystem hashing, NuGet resolution, OS locks, process scheduling or
arbitrary script effects.

- Models: [reactor.qnt](reactor.qnt) (module `reactor`) and [endpoint.qnt](endpoint.qnt)
  (module `endpoint`).
- Checked-in traces: [traces/](traces/) (reactor) and [traces/endpoint/](traces/endpoint/)
  (endpoint), both from `quint run --out-itf`.
- Entry point: `dotnet fsi build.fsx -- formal` (`.harness/Formal.fs`).
- Toolchain (pinned): `@informalsystems/quint@0.35.0`, Temurin/OpenJDK **25 LTS** (never 21).
  `quint verify --backend=tlc` runs exhaustive finite-state checking; `quint run` supplies the
  reachability witnesses and the mutation counterexamples.

## Formal workflow policy

Quint/TLC is development-time tooling, not a per-PR cost. CI runs it from
[`.github/workflows/formal.yml`](../../.github/workflows/formal.yml), which supports manual
`workflow_dispatch` and reusable `workflow_call`; [`.github/workflows/release.yml`](../../.github/workflows/release.yml)
calls it before publishing a release. The per-PR `ci.yml` gate keeps the fast deterministic
`Category=Formal` conformance tests (real `fsion`/`fsiond`/`Fsion.Protocol` probes and ITF replay)
but does not install Quint, Node or the JVM.

## Reactor finite configuration

| Element | Value | Why |
| --- | --- | --- |
| Turns | `3` (`t0`, `t1`, `t2`) | two concurrent turns share an epoch; one carries the named session; one is nested |
| Epochs | `A` (`t0`, `t1`), `B` (`t2`) | compatible same-epoch overlap and incompatible-epoch serialization are both reachable |
| Named session | `t1`, script owns one handler | first turn saves handlers, the next turn re-attaches them under exclusive isolation |
| Timeout | `t0` | shared `remainingGateMs`: hook-wait timeout vs queued timeout, only while the gate blocks |
| Nested call | `t2`, with or without timeout | fast-rejected before claiming when no timeout and a conflicting epoch is active; with `--timeout` it queues and can time out |
| File prelude | one | cold-claim and replenisher entry paths, exclusive against runs |
| Pool | adaptive target `1..2`, up to three slots | claims are coupled to turn statuses, `Publishing` handoff, claim-miss target bump, warmup raise, idle-decay trim, claim-protected two-slot trim, tag supersession |

Cancellation (disconnect), timeout and `AbortWedged` are adversarial transitions, not clocks: a
waiter may be canceled or timed out at any point and an admitted run may always exit. No liveness
claim beyond TLC's finite state space is made.

## Abstracted identities

| Model | Implementation |
| --- | --- |
| epoch `A`/`B` | `ProcessStateGate` `(WorkingDirectory, Environment)` identity |
| read/write token | `GlobalHooks.tryEnterHookIsolation` / `hookIsolationGate` (`ReaderWriterLockSlim`) |
| `activeRuns`, `filePrelude`, `queue` | `ProcessStateGate.activeRuns`, `activeFilePreludes`, `waiters` |
| `RELEASE_*` statuses | the in-between state after `ProcessStateGate.Exit` and before `exitHookIsolation` |
| `creationGate`, `publishing`, `replenisher`, `claimers`, `warm`, `warmTarget`, `sessionsCreated`, `slots`, `claimedSlotPresent`, `poolTag` | `SessionPool.creationGate`, `slot.Publishing`, replenisher claimer, `slot.Claimers`, `slot.Warm`, `warmTarget`, created sessions, `pools` list trimming, claim pinning, `Prelude.Tag` |
| `budget` | the shared `remainingGateMs` budget across the hook wait and `ProcessStateGate.Enter` |
| `namedGate`, `namedSaved`, `attached` | `NamedSessionEntry.Gate`, `entry.SavedHandlers`, `GlobalHooks.add` during the admitted turn |
| `ensureState`, `demandedTag` | `EnsureWarm` / `waitForWarm` supersession |
| TOCTOU `RELEASE_INVALID_CWD` | `applyRunEnvironment` raising `InvalidWorkingDirectoryException` after dequeue |

## Properties

`val safety` in `reactor.qnt` conjoins every checked property:

- `hookMutualExclusion`, `hookAccounting` — one exclusive holder, readers and writer never overlap.
- `epochAccounting` — `activeRuns` counts admitted turns exactly, one epoch per admitted set.
- `filePreludeExclusive` — a file prelude excludes runs and belongs to one claimant.
- `queueAccounting` — the FIFO list is exactly the waiting turns plus at most one file waiter, all
  token holders; canceled and timed-out turns leave the queue.
- `inFlightHoldsToken`, `doneHoldsNoClaim` — no claim outlives its turn, no phantom claim survives
  a failed `applyRunEnvironment`, and terminal turns hold no gate claim.
- `namedOwnership` — `SavedHandlers` are attached only while that named session's own turn is
  admitted under the exclusive hook lock and its own turn gate.
- `poolAccounting`, `claimAccounting` — a claim is exactly a stateless turn's claim, a retained
  named-session claim or the replenisher; `Publishing` hands its created session to the pool
  without losing it, and `sessionsCreated >= warm + claimers` bounds the pool accounting.
- `adaptiveBounds` — `warmTarget` stays within `MIN_WARM .. MAX_WARM` and `warm <= warmTarget`
  across claim-miss bumps, `EnsureWarm` target raises, and idle-decay trimming.
- `retentionProtectsClaimers` — a claimed slot is never trimmed: `evict` requires `claimers == 0`
  and the desired slot stays pinned (`claimedSlotPresent`) while claims exist.
- `ensureTagSound` — a completed `EnsureWarm` observed the demanded tag (tag changes reset it).
- `nestedRejectBeforeWait` — a rejected nested call never acquired a hook token or a queue slot.
- `budgetAccounting` — the shared `remainingGateMs` budget is spent once: `BUDGET_FULL` only before
  the gate wait, `BUDGET_SHARED` only after it, and a queue timeout is only reachable while blocked.
- `wedgedNoWaiters`, `wedgedStopsAdmission`, `wedgeDrainSound` — `AbortWedged` aborts the queue
  (including a blocked file-prelude claimer) and stops admission while admitted runs drain.

`stutter` is enabled only in the all-terminal state, so TLC reports a deadlock anywhere else.

## Reachability witnesses

`quint run --observation=<def>` fails when the state is never reached, so each checked-in trace is
also a non-vacuity witness:

| Trace | Observation |
| --- | --- |
| `epoch-overlap` | `activeRuns == 2` (same-epoch read overlap) |
| `file-prelude` | `filePrelude == 1 && activeRuns == 0` |
| `named-handlers` | `attached == 1 && hookWriter == 1` |
| `abort-drain` | wedge landed with an admitted run (`abortDrain == 1 && activeRuns > 0`), then drained to all-terminal |
| `nested-reject` | nested turn `DONE_NESTED` |
| `publishing` | `publishing == 1 && claimers == 1` |
| `timeout-queue` | a blocked queued waiter leaves through `timeoutQueued` (`RELEASE_TIMEOUT`) |
| `fifo-queue` | queue head is a waiting turn |
| `toctou-balance` | `DONE_INVALID_CWD` with `activeRuns == 0` |
| `retention` | `slots == 3 && claimers > 0` (a claim blocks the two-slot trim) |
| `ensure-warm` | `ensureState == 2 && warm == 2` (`EnsureWarm` completed) |
| `adaptive-bump` | `warmTarget == 2 && ensureState == 0` (a pool miss raised the target) |
| `adaptive-decay` | `ensureState == 2 && warmTarget == 1 && warm <= 1` (idle decay trimmed capacity) |

## Mutation witnesses

Each mutant replaces exactly the line marked `// mutant:<id>` and must produce a `quint run`
counterexample for the named property (the harness fails closed if the anchor is missing or the
mutation passes):

| Mutant | Broken rule | Violated property |
| --- | --- | --- |
| `file-prelude-exclusive` | file prelude may enter while runs are active | `filePreludeExclusive` |
| `epoch-consistency` | an incompatible epoch may overlap | `epochAccounting` |
| `hook-exclusive` | writing the exclusive side also registers a reader | `hookMutualExclusion` |
| `named-handlers` | the named turn may take the read side while handlers are saved | `namedOwnership` |
| `claim-accounting` | a landing does not release the relying claimer | `poolAccounting` |
| `ensure-tag` | `EnsureWarm` may succeed on an undemanded tag | `ensureTagSound` |
| `retention` | a pool with claimants may be trimmed | `retentionProtectsClaimers` |
| `stale-wakeup` | a canceled waiter stays queued | `queueAccounting` |
| `toctou-claim` | a failed cwd change still claims a run | `epochAccounting` |
| `adaptive-bound` | a pool-miss bump raises `warmTarget` by 2 | `adaptiveBounds` |
| `decay-trim` | idle decay drops the target without trimming warm sessions | `adaptiveBounds` |

## Endpoint finite configuration

`endpoint.qnt` models the client/daemon boundary below the reactor. Stages are sequenced
(cold start, serve, retire/drain, tombstones, oneshot, batch, stream) to keep TLC finite without
enumerating unrelated sub-protocol products; every stage still admits its safety-relevant
interleavings.

| Element | Value | Why |
| --- | --- | --- |
| Clients | two (`C_FIRST`, `C_BATCH`) | competing cold start, `.busy` attach without the lease, batch keep-alive |
| Generations | `GEN1`, `GEN2`, plus an isolated one-shot | retirement handoff and an independent `--no-daemon` lane |
| Endpoint ownership | `owner`, `listening`, `hostReady`, `socket` | bind-after-init, teardown-before-release, POSIX idempotent stop |
| Connections | trigger `A`, sibling `B` | idle/post-response closure and a healthy in-flight sibling drain |
| Retirement | Wedged timeout, Wedged disconnect, Tainted, Shutdown, idle TTL, crash | non-collateral drain and replacement rules |
| Named session | one, with a `.gen` tombstone | generation loss, `--reset`, current-generation-only TTL eviction |
| IPC | one active `Execute`, detach-before-executed, late chunk | stdin routing and terminal-response accounting |
| Batch | fresh/reused send and delivery classes | one replay of an ambiguous accepted item; reconnect attempts only for incomplete writes |
| Batch policy | replayable/non-replayable, `BATCH_OUTCOME_UNKNOWN` | at-most-once execution for non-replayable items; unknown outcomes are never reported as replayable successes |
| Stream (v8) | chunks, terminal, mid-stream disconnect | chunk-before-terminal ordering, at-most-one terminal frame, no terminal after disconnect |

TLC explores 2,810,145 generated / 1,891,959 distinct states at depth 46 (exhaustive
`quint verify --backend=tlc`, well under the 5M goal budget). `val safety` conjoins
`endpointExclusive`, `coldStartSafe`, `retirementSound`, `siblingClosure`, `tombstoneSound`,
`multiplexSound`, `oneshotIsolation`, `batchRetrySound`, `batchOutcomeSound` and `streamSound`.

Thirty-two checked-in witnesses cover cold-start lease/`.busy`, endpoint ownership, sibling
idle closure/drain, Wedged timeout/disconnect, Tainted drain, cooperative timeout, shutdown
without respawn, idempotent stop, one-shot collision/isolation, named loss/reset, stale/current
TTL sweeps, stdin detachment, late discard, batch stale-EOF/no-response/deadline/fresh-EOF/outcome-unknown,
stream chunks-then-terminal and a mid-stream disconnect without a terminal frame.

Twenty-two single-line mutants each produce a `quint run` counterexample for the intended rule:
lease-less spawn,
bind before init, sibling keep-alive left open, late chunk routed, Executed before detach,
cooperative timeout retiring, idle stop clearing tombstones, release before teardown, respawn
outside retirement, successor socket unlinked, generation loss claimed as live, stale/current
TTL deletion, one-shot sharing the daemon, batch reuse after `.no_response`, batch reuse without
a probe, batch retry from `.no_response`, a non-replayable item retried, an unbounded stream
chunk counter, and a terminal flag without the terminal state.

## FIFO ordering note

`HardeningTests` asserts `A1|B1|A2` on the wire. The model treats admission as strict FIFO with
the documented `hasConflictingWaiterAhead` bypass (a same-epoch run may pass a queued file
prelude), and `queueAccounting` plus the cancellation test show a canceled waiter cannot be
admitted afterwards. The cross-process order still depends on `B1` enqueuing before `A2` is
launched; the test's fixed 300 ms sleep can invert `A1|B1|A2` into `A1|A2|B1` on a loaded host
without any gate violation. That ordering race is a test-harness timing assumption, not a model
or gate invariant.

## Local run

```bash
# CI installs a pinned global Quint; locally set QUINT_BIN to its dist/src/cli.js on Windows.
QUINT_BIN=/path/to/@informalsystems/quint/dist/src/cli.js dotnet fsi build.fsx -- formal
```

Every Quint call runs with `artifacts/formal/work` as its working directory so the TLC backend's
`_apalache-out/` never lands in the repository; the `hygiene` step fails if it does. Trace
`#meta.source` is normalized to `specs/quint/reactor.qnt` or `specs/quint/endpoint.qnt` after
generation, and guard tests reject any absolute host path in the checked-in fixtures. The
`formal` entry point builds the shipping `fsion`/`fsiond` binaries itself, so it also works from a
clean checkout with Zig, Node and JDK 25 installed.
