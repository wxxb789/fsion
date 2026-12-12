# Quint model — reactor admission, hook isolation and pool ownership

Executable model of the in-process admission path that `fsiond` walks before a turn evaluates.
It exists to find bad interleavings between hook isolation, process-state epochs, file-prelude
publication, warm-pool retention and named-session turn ownership; it is not a model of the CLR,
FCS, filesystem hashing, NuGet resolution or script effects.

- Model: [reactor.qnt](reactor.qnt) (module `reactor`).
- Checked-in traces: [traces/](traces/) (`quint run --out-itf`).
- Entry point: `dotnet fsi build.fsx -- formal` (`.harness/Formal.fs`).
- Toolchain (pinned): `@informalsystems/quint@0.35.0`, Temurin/OpenJDK **25 LTS** (never 21).
  `quint verify --backend=tlc` runs exhaustive finite-state checking; `quint run` supplies the
  reachability witnesses and the mutation counterexamples.

## Finite configuration

| Element | Value | Why |
| --- | --- | --- |
| Turns | `3` (`t0`, `t1`, `t2`) | two concurrent turns share an epoch; one carries the named session; one is nested |
| Epochs | `A` (`t0`, `t1`), `B` (`t2`) | compatible same-epoch overlap and incompatible-epoch serialization are both reachable |
| Named session | `t1`, script owns one handler | first turn saves handlers, the next turn re-attaches them under exclusive isolation |
| Timeout | `t0` | queued timeout and hook-wait timeout; `--timeout` also bounds a nested call through the same queue path |
| Nested call | `t2`, no timeout | rejected before waiting when a conflicting epoch is already active |
| File prelude | one | cold-claim and replenisher entry paths, exclusive against runs |
| Pool | target `2`, one retained slot | `Publishing`, claim accounting, two-retained eviction protection, tag supersession |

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
| `creationGate`, `publishing`, `claimers`, `warm`, `discarded`, `retained`, `poolTag` | `SessionPool.creationGate`, `slot.Publishing`, `slot.Claimers`, `slot.Warm`, discarded sessions, pool trimming, `Prelude.Tag` |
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
- `poolAccounting`, `claimAccounting` — `Publishing` handoff neither loses nor duplicates a claim;
  `creationGate` and `Publishing` require a claimant; `creationGate` is released before hashing.
- `retentionProtectsClaimers` — no pool with `Claimers > 0` is evicted.
- `ensureTagSound` — a completed `EnsureWarm` observed the demanded tag (tag changes reset it).
- `nestedRejectBeforeWait` — a rejected nested call never acquired a hook token or a queue slot.
- `wedgedNoWaiters`, `wedgedStopsAdmission` — `AbortWedged` drains waiters and stops admission.

`stutter` is enabled only in the all-terminal state, so TLC reports a deadlock anywhere else.

## Reachability witnesses

`quint run --observation=<def>` fails when the state is never reached, so each checked-in trace is
also a non-vacuity witness:

| Trace | Observation |
| --- | --- |
| `epoch-overlap` | `activeRuns == 2` (same-epoch read overlap) |
| `file-prelude` | `filePrelude == 1 && activeRuns == 0` |
| `named-handlers` | `attached == 1 && hookWriter == 1` |
| `abort-drain` | `wedged == 1 && activeRuns == 0 && all turns done` |
| `nested-reject` | nested turn `DONE_NESTED` |
| `publishing` | `publishing == 1 && claimers == 1` |
| `timeout-queue` | timed-out turn with an empty queue |
| `fifo-queue` | queue head is a waiting turn |
| `toctou-balance` | `DONE_INVALID_CWD` with `activeRuns == 0` |

## Mutation witnesses

Each mutant replaces exactly the line marked `// mutant:<id>` and must produce a `quint run`
counterexample for the named property (the harness fails closed if the anchor is missing or the
mutation passes):

| Mutant | Broken rule | Violated property |
| --- | --- | --- |
| `file-prelude-exclusive` | file prelude may enter while runs are active | `filePreludeExclusive` |
| `epoch-consistency` | an incompatible epoch may overlap | `epochAccounting` |
| `hook-exclusive` | a reader may enter while the writer holds | `hookMutualExclusion` |
| `named-handlers` | the named turn may take the read side while handlers are saved | `namedOwnership` |
| `claim-accounting` | a landing does not count its session | `poolAccounting` |
| `ensure-tag` | superseded warmup reports success | `ensureTagSound` |
| `retention` | a pool with claimants may be evicted | `retentionProtectsClaimers` |
| `stale-wakeup` | a canceled waiter stays queued | `queueAccounting` |
| `toctou-claim` | a failed cwd change still claims a run | `epochAccounting` |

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
`_apalache-out/` never lands in the repository; the `hygiene` step fails if it does.
