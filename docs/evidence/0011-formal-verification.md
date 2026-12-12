# Goal 0011 Evidence — Quint Reactor Admission and Pool Model

## Summary

Goal 0011 adds an executable Quint model of the in-process reactor admission path and a thin
ITF conformance replay over the production `fsiond` types. The model covers
`GlobalHooks.hookIsolationGate`, `ProcessStateGate` epochs/FIFO/file-prelude/TOCTOU, the
`SessionPool` claim/publish/ensure/eviction lifecycle (coupled to turn statuses), the shared
`remainingGateMs` timeout budget (including timeout-bounded nested calls) and named-session turn
ownership with `SavedHandlers` re-attachment. Quint, TLC and the JVM are development-time
dependencies only: `fsion` and `fsiond` never load them, and the 3-OS × 2-TFM `gate` matrix is
unchanged.

## Toolchain

| Component | Version |
| --- | --- |
| Quint | `@informalsystems/quint@0.35.0` (pinned in `.harness/Formal.fs` and CI) |
| TLC | `TLC2 Version 2026.12.12.060351` (Quint `--backend=tlc`, 16 workers, 8192 MB heap) |
| TLA+ compilation | Apalache `0.62.4` (`quint verify` front end for TLC) |
| JVM | Eclipse Adoptium Temurin `25.0.5.1+2-LTS` (JDK 25 LTS; JDK 21 is rejected by the harness) |
| Model | [specs/quint/reactor.qnt](../../specs/quint/reactor.qnt) (module `reactor`) |

## Model parameters

- Three turns: `t0`/`t1` share epoch `A`, `t2` requests epoch `B`.
- `t1` is the named session (its script owns one process-wide handler); `t0` carries `--timeout`.
- `t2` is a nested same-daemon call that may arrive **without** `--timeout` (fast-rejected before
  claiming on a conflicting epoch) or **with** `--timeout` (takes the normal claim/hook/queue path
  and can time out through `timeoutQueued`).
- A turn claims one pool session before touching the hook or gate; `claimers` is coupled to turn
  statuses plus the retained named-session claim and the background replenisher.
- One file prelude, pool target `2`, up to three pool slots (two kept after `trimExcessPools`).
- Time is abstract: timeouts, disconnects and `AbortWedged` are adversarial events, not clocks.
  The model claims finite-state safety, not liveness.

## Results

### Exhaustive TLC check

`quint verify --backend=tlc --invariant=safety` (no `--max-steps`: TLC explores the complete
graph and the reported depth is the depth it actually reached):

- **103,888,789 states generated, 15,699,705 distinct states found**, complete state graph,
  search depth `45`, **no violation** (`[ok] No violation found`, 207.6 s harness step time
  including JVM/Apalache startup on the local Windows host).
- `safety` conjoins `hookMutualExclusion`, `hookAccounting`, `epochAccounting`,
  `filePreludeExclusive`, `queueAccounting`, `inFlightHoldsToken`, `doneHoldsNoClaim`,
  `namedOwnership`, `claimAccounting`, `poolAccounting`, `retentionProtectsClaimers`,
  `ensureTagSound`, `nestedRejectBeforeWait`, `budgetAccounting`, `wedgedNoWaiters`,
  `wedgedStopsAdmission`, `wedgeDrainSound`.
- `poolAccounting` is `sessionsCreated == warm + claimers + discarded` with the discard term
  implicit: `sessionsCreated >= warm + claimers` and `claimers` is the coupled claim count.
- `stutter` is enabled only when finished, so any other state without an enabled action is
  reported by TLC as a deadlock.

### Reachability (non-vacuity of the configuration)

`quint run --observation=<def>` fails when the state is never reached. Every checked-in trace in
`specs/quint/traces/` is such a witness (seed and per-observation step bound are pinned in
`.harness/Formal.fs`):

| Witness | Trace | Reached state |
| --- | --- | --- |
| same-epoch read overlap | `epoch-overlap` | `activeRuns == 2` |
| file-prelude exclusivity | `file-prelude` | `filePrelude == 1 && activeRuns == 0` |
| handler re-attachment | `named-handlers` | `attached == 1 && hookWriter == 1` |
| abort drain | `abort-drain` | wedge landed with an admitted run (`abortDrain == 1 && activeRuns > 0`), then drained to all-terminal |
| nested fast reject | `nested-reject` | nested turn `DONE_NESTED` with `BUDGET_INF` |
| publication handoff | `publishing` | `publishing == 1 && replenisher == 1` |
| queued timeout | `timeout-queue` | a blocked queued waiter leaves through `timeoutQueued` (`RELEASE_TIMEOUT` with `BUDGET_SHARED`) |
| FIFO waiter | `fifo-queue` | queue head is a waiting turn |
| TOCTOU balance | `toctou-balance` | `DONE_INVALID_CWD` with `activeRuns == 0` |
| claim-blocked trim | `retention` | `slots == 3 && claimers > 0` |
| ensure-warm | `ensure-warm` | `ensureState == 2 && warm == 2` |

### Mutation witnesses

Each mutant replaces exactly one marked line and must produce a `quint run` counterexample
(`--max-steps=100 --max-samples=200000 --seed=11`); the harness fails closed when an anchor is missing or the mutant
passes:

| Mutant | Violated property |
| --- | --- |
| `file-prelude-exclusive` (cold file claim admits while runs are active) | `filePreludeExclusive` |
| `epoch-consistency` (incompatible epochs overlap) | `epochAccounting` |
| `hook-exclusive` (write acquisition also registers a reader) | `hookMutualExclusion` |
| `named-handlers` (named turn takes the read side with saved handlers) | `namedOwnership` |
| `claim-accounting` (publishing lands without releasing its claimer) | `poolAccounting` |
| `ensure-tag` (`EnsureWarm` may complete on an undemanded tag) | `ensureTagSound` |
| `retention` (claimed slot is trimmed) | `retentionProtectsClaimers` |
| `stale-wakeup` (canceled waiter stays queued) | `queueAccounting` |
| `toctou-claim` (failed cwd change still claims a run) | `epochAccounting` |

### Implementation conformance

`dotnet test tests/Fsion.Tests --filter "Category=Formal"` on **net10.0 and net11.0** (also run by
`dotnet fsi build.fsx -- formal` against freshly generated traces):

1. `Model safety invariants hold on every generated ITF state` — parses the 11 checked-in
   `quint run --out-itf` traces (159 states), recomputes every model invariant from the ITF state,
   asserts each trace reaches its registered observation (including a queued-budget timeout
   history), then **step-by-step replays every trace** against the real
   `ProcessStateGate`: direct admission, real FIFO waiter tasks (admission, cancellation,
   deadline timeout, wedge abort/drain), file-prelude acquisition/exit (blocking and non-blocking
   paths), TOCTOU `InvalidWorkingDirectoryException`, and `IsNestedConflict` probes. Real run
   counts, waiter presence and file-prelude exclusivity must match the model at every state.
2. `Trace sources are repo relative and carry no host paths` — enforces
   `#meta.source == specs/quint/reactor.qnt` and rejects drive-letter paths in every trace.
3. `SessionPool drives publish claim ensure supersession and eviction` — constructs the real
   `SessionPool`/`SessionCleaner` and drives `EnsureWarm` (replenisher, creationGate, Publishing
   handoff), `Claim`/`Release` (tag check, refill), a file-prelude tag supersession on disk
   (retryable failure, then success) and three-spec activation (two-slot trim, newest spec warms).
4. `InvalidWorkingDirectory leaves waiters and active runs balanced` — a real
   `InvalidWorkingDirectoryException` leaves the gate idle, the file prelude available and a
   later valid run admissible (no phantom claim).
5. `Queued cancellation cannot be admitted by a stale wake-up` — a queued incompatible waiter and
   a same-epoch FIFO waiter are exercised on the real gate: canceling the queued waiter releases
   the FIFO head without admitting it, and the next run proceeds.
6. `NamedSessionEntry` re-attachment is exercised through the real `GlobalHooks` registry: a saved
   delegate is re-attached at turn start, detached and re-saved at turn end, and a second turn
   re-attaches exactly one copy (`probeSavedHandlers` inside test 1).

## Repository footprint

- `dotnet fsi build.fsx -- formal` runs toolchain pins, typecheck, TLC, witnesses, mutants, the
  conformance test on both TFMs and a hygiene check; Quint children run in gitignored
  `artifacts/formal/work/` so `_apalache-out/` cannot land in the repository. Trace
  `#meta.source` is normalized to the repo-relative POSIX path after generation.
- CI adds one `ubuntu-latest` `formal` job (SHA-pinned actions, `permissions: contents: read`,
  `timeout-minutes: 45`) with the same dual-TFM `actions/setup-dotnet` inputs as the gate job
  (10.0.x + 11.0.x), and leaves the 3-OS × 2-TFM `gate` matrix untouched.
- `CiWorkflowParityTests` asserts the two-job workflow, the matrix exclusion, the pinned
  `actions/setup-java`/`actions/setup-node` SHAs, `distribution: temurin`, `java-version: 25`
  (and rejects 21) and the exact pinned Quint install line.

## Assumptions and residual gaps

- TLC explores the finite configuration above to its full depth; it is not a proof for unbounded
  turn counts, but `reactor.qnt` is parameterized only by small constants a maintainer can raise.
  The session counter is bounded (`MAX_SESSIONS = 4`) to keep the graph finite.
- Liveness is not claimed: waiters can always be canceled and admitted runs can always exit, so a
  finite fairness assumption replaces a fairness proof.
- Epochs abstract `(working directory, environment)` to two identities; `ProcessStateGate`
  equality logic and the filesystem are not modeled beyond the exclusivity/TOCTOU properties.
- A cold claim is serialized on `creationGate`; additional cold claimants block inside
  `SessionPool.Claim` before touching the file prelude or hook, so the model admits one cold
  claimer at a time. The file-waiter abort path models the blocked file-prelude claim.
- `slots` counts pool slots (1–3) and `warm` tracks the desired slot; `claimedSlotPresent` marks
  whether the desired slot survives. Multi-slot warm accounting for non-desired specs is out of
  scope; `trimExcessPools` preference order is modeled as "zero-claimer slot only".
- FCS/NuGet/`WarmSession` creation internals are out of scope; the pool conformance test drives
  the real production creation path once per spec.
- The `HardeningTests` `A1|B1|A2` assertion depends on `B1` enqueuing before `A2` is launched; the
  test's fixed 300 ms delay can invert that order on a loaded Windows host. The model shows FIFO
  admission and cancellation correctness at the gate boundary; the cross-process launch race is a
  test-harness timing assumption, not a violated gate invariant.
- Stage 3 fixes frozen locally; no push, PR, or goal archive, per the GDD Route A stage boundary.
