# Goal 0011 Evidence — Quint Reactor Admission and Pool Model

## Summary

Goal 0011 adds an executable Quint model of the in-process reactor admission path and a thin
ITF conformance replay over the production `fsiond` types. The model covers
`GlobalHooks.hookIsolationGate`, `ProcessStateGate` epochs/FIFO/file-prelude/TOCTOU,
`SessionPool` publication and retention, and named-session turn ownership. Quint, TLC and the JVM
are development-time dependencies only: `fsion` and `fsiond` never load them, and the 3-OS × 2-TFM
`gate` matrix is unchanged.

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
- `t1` is the named session (its script owns one process-wide handler); `t0` carries `--timeout`;
  `t2` is a nested same-daemon call without `--timeout`.
- One file prelude, pool target `2`, one retained pool, claims/probes for `Publishing` and
  `EnsureWarm`.
- Time is abstract: timeouts, disconnects and `AbortWedged` are adversarial events, not clocks.
  The model claims finite-state safety, not liveness.

## Results

### Exhaustive TLC check

`quint verify --backend=tlc --invariant=safety --max-steps=18`:

- **16,610,896 states generated, 2,254,743 distinct states found**, complete state graph,
  search depth `33`, **no violation** (`[ok] No violation found`, 36.5 s harness step time including JVM/Apalache startup on the local Windows host).
- TLC reported a fingerprint collision probability of `5.2e-9` (85-bit fingerprints), the expected
  residual risk of the disk-backed state set; the search completed without error.
- `safety` conjoins `hookMutualExclusion`, `hookAccounting`, `epochAccounting`,
  `filePreludeExclusive`, `queueAccounting`, `inFlightHoldsToken`, `doneHoldsNoClaim`,
  `namedOwnership`, `poolAccounting`, `claimAccounting`, `retentionProtectsClaimers`,
  `ensureTagSound`, `nestedRejectBeforeWait`, `wedgedNoWaiters`, `wedgedStopsAdmission`.
- `stutter` is enabled only when every turn is terminal and the pool is quiescent, so any other
  state without an enabled action is reported by TLC as a deadlock.

### Reachability (non-vacuity of the configuration)

`quint run --observation=<def>` fails when the state is never reached. Every checked-in trace in
`specs/quint/traces/` is such a witness:

| Witness | Trace | Reached state |
| --- | --- | --- |
| same-epoch read overlap | `epoch-overlap` | `activeRuns == 2` |
| file-prelude exclusivity | `file-prelude` | `filePrelude == 1 && activeRuns == 0` |
| handler re-attachment | `named-handlers` | `attached == 1 && hookWriter == 1` |
| abort drain | `abort-drain` | `wedged == 1 && activeRuns == 0 && all turns done` |
| nested fast reject | `nested-reject` | nested turn `DONE_NESTED` |
| publication handoff | `publishing` | `publishing == 1 && claimers == 1` |
| queued timeout | `timeout-queue` | timed-out turn, empty queue |
| FIFO waiter | `fifo-queue` | queue head is a waiting turn |
| TOCTOU balance | `toctou-balance` | `DONE_INVALID_CWD` with `activeRuns == 0` |

### Mutation witnesses

Each mutant replaces exactly one marked rule and must produce a `quint run` counterexample; the
harness fails closed when an anchor is missing or the mutant passes:

| Mutant | Violated property |
| --- | --- |
| `file-prelude-exclusive` (file prelude admits while runs are active) | `filePreludeExclusive` |
| `epoch-consistency` (incompatible epochs overlap) | `epochAccounting` |
| `hook-exclusive` (reader enters while the writer holds) | `hookMutualExclusion` |
| `named-handlers` (named turn takes the read side with saved handlers) | `namedOwnership` |
| `claim-accounting` (landing does not count its session) | `poolAccounting` |
| `ensure-tag` (superseded warmup reports success) | `ensureTagSound` |
| `retention` (pool with claimants is evicted) | `retentionProtectsClaimers` |
| `stale-wakeup` (canceled waiter stays queued) | `queueAccounting` |
| `toctou-claim` (failed cwd change still claims a run) | `epochAccounting` |

### Implementation conformance

`dotnet test tests/Fsion.Tests --filter "Category=Formal"` (also run by
`dotnet fsi build.fsx -- formal` against freshly generated traces):

1. `Model safety invariants hold on every generated ITF state` — parses 9 real
   `quint run --out-itf` traces (137 states), recomputes every model invariant from the ITF state,
   asserts each trace reaches its registered observation, then replays distinct configurations
   against the real types: `ProcessStateGate.Enter`/`TryEnterFilePrelude`/`Exit`,
   `IsNestedConflict`, `IsQuiet`, `GlobalHooks.tryEnterHookIsolation` reader/writer exclusion,
   and `NamedSessionEntry.Gate` turn exclusion. Observed outcomes must equal the model's allowed
   outcomes.
2. `SessionPool exposes the modelled target and tag surface` — constructs the real
   `SessionPool`/`SessionCleaner` with a builtin prelude and checks `TargetPoolSize = 2`,
   `DesiredSpec`, empty warm pool, and `ActivateSpec` returning the `Builtin` tag.
3. `InvalidWorkingDirectory leaves waiters and active runs balanced` — a real
   `InvalidWorkingDirectoryException` leaves the gate idle, the file prelude available and a
   later valid run admissible (no phantom claim).
4. `Queued cancellation cannot be admitted by a stale wake-up` — a queued incompatible waiter and
   a same-epoch FIFO waiter are exercised on the real gate: canceling the queued waiter releases
   the FIFO head without admitting it, and the next run proceeds.

## Repository footprint

- `dotnet fsi build.fsx -- formal` runs toolchain pins, typecheck, TLC, witnesses, mutants, the
  conformance test and a hygiene check; Quint children run in gitignored
  `artifacts/formal/work/` so `_apalache-out/` cannot land in the repository.
- CI adds one `ubuntu-latest` `formal` job (SHA-pinned actions, `permissions: contents: read`,
  `timeout-minutes: 30`) and leaves the 3-OS × 2-TFM `gate` matrix untouched.
- `CiWorkflowParityTests` now asserts the two-job workflow, the matrix exclusion, the pinned
  `actions/setup-java`/`actions/setup-node` SHAs, `distribution: temurin`, `java-version: 25`
  (and rejects 21) and the exact pinned Quint install line.

## Assumptions and residual gaps

- TLC explores the finite configuration above to its full depth; it is not a proof for unbounded
  turn counts, but `reactor.qnt` is parameterized only by small constants a maintainer can raise.
- Liveness is not claimed: waiters can always be canceled, and admitted runs can always exit, so a
  finite fairness assumption replaces a fairness proof.
- Epochs abstract `(working directory, environment)` to two identities; `ProcessStateGate`
  equality logic and the filesystem are not modeled beyond the exclusivity/TOCTOU properties.
- One file prelude and one retained pool are modeled; multiple file preludes and the two-slot
  trimming preference are covered by existing black-box tests (`PreludeConcurrencyTests`).
- `slot.Publishing` hands off abstract sessions; FCS/NuGet/`WarmSession` creation is out of scope.
- The `HardeningTests` `A1|B1|A2` assertion depends on `B1` enqueuing before `A2` is launched; the
  test's fixed 300 ms delay can invert that order on a loaded Windows host. The model shows FIFO
  admission and cancellation correctness at the gate boundary; the cross-process launch race is a
  test-harness timing assumption, not a violated gate invariant.
- Code checked in Stage 1; no push, PR, or goal archive, per the GDD Route A stage boundary.
