# Goal 0011 — Reactor admission, hook isolation and warm-pool ownership

Status: Completed

Prerequisite: None.

## Purpose

Make fsion's in-process reactor admission path independently checkable, not just stress-tested. A maintainer should be able to find invalid interleavings among hook isolation, cwd/environment epochs, file-prelude publication, warm-pool retention and named-session turn ownership before relying on the next optimization.

Read [Core Design](../../core-design.md), [Runtime Invariants](../../runtime-invariants.md), [Converged Specification](../../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Scope

Model the in-process lock and ownership graph that admits a turn into evaluation:

- `GlobalHooks.hookIsolationGate` (`ReaderWriterLockSlim`): stateless and handler-free named turns share the read side; a named session carrying `SavedHandlers` takes the write side. The hook wait and the subsequent cwd/environment wait consume one `remainingGateMs` deadline.
- `ProcessStateGate`: fair FIFO epoch admission, compatible same-epoch overlap, exclusive file-prelude entry, disconnect and `--timeout` cancellation, nested conflicting-epoch rejection, and the TOCTOU path where `applyRunEnvironment` raises `InvalidWorkingDirectoryException` after a waiter is dequeued and before a claim is counted.
- `SessionPool`: `poolGate` and `creationGate` publication/claim, `slot.Publishing` handoff, two-retained-slot eviction with `Claimers > 0` protection, `EnsureWarm` tag supersession, and stale or failed prelude evaluation.
- Named-session turn ownership: one `SemaphoreSlim` per named session, `SavedHandlers` re-attachment only during that session's admitted turn, and its interaction with the exclusive hook lock.
- Documented lock-order and handoff boundaries, including `creationGate` to `ProcessStateGate` file-prelude probes and the release-before-blocking rule for cold claims.

Represent cwd/environment as abstract epoch identities, hook isolation as shared/exclusive ownership, and prelude content as an abstract tag. Do not model the CLR, FCS, filesystem hashing, NuGet resolution, GC or arbitrary script effects. Keep the model finite and centered on these monitors; do not build a general scheduler or a second daemon.

## Current implementation surface

`src/fsiond/GlobalHooks.fs` owns `hookIsolationGate`, `tryEnterHookIsolation` and `exitHookIsolation`; `src/fsiond/SessionHost.fs` orders hook acquisition before `ProcessStateGate.Enter`, shares the gate deadline, and re-attaches named `SavedHandlers` under exclusive isolation. `src/fsiond/ProcessStateGate.fs` owns `Enter`/`Exit`, `EnterFilePreludeBlocking`, `TryEnterFilePrelude`, `ExitFilePrelude`, `IsNestedConflict`, `AbortWedged` and `InvalidWorkingDirectoryException`. `src/fsiond/SessionPool.fs` owns `poolGate`, `creationGate`, `slot.Publishing`, `Claimers`, `waitForWarm` and `EnsureWarm`; `src/fsiond/SessionLifecycle.fs` owns `NamedSessionEntry.Gate` and `SavedHandlers`. Existing probes: `tests/Fsion.Tests/HardeningTests.fs`, `tests/Fsion.Tests/PreludeConcurrencyTests.fs`, `tests/Fsion.Tests/StateGuardTests.fs` and `tests/Fsion.Tests/IsolationTests.fs`.

## Verification harness and CI footprint

- Keep Quint specs under `specs/quint/` and expose one explicit `.harness` command/group, invoked as `dotnet fsi build.fsx -- formal`, with a pinned `@informalsystems/quint` version and JDK 25 LTS (Temurin/OpenJDK 25 LTS).
- Run formal verification in a dedicated `ubuntu-latest` CI job using that pinned Quint and JDK 25 LTS toolchain. Do not add Node.js, a JVM, Quint or Apalache startup to the 3-OS × 2-TFM `gate` matrix.
- Any new package or lockfile must satisfy `.harness/LockfileHygiene.fs`; any workflow change must satisfy `tests/Fsion.Harness.Tests/CiWorkflowParityTests.fs`, including SHA-pinned actions.
- Prefer `quint verify --backend=tlc` for exhaustive finite-state checking and `quint run` for simulator traces and mutation counterexample witnesses. Apalache may be used only as an optional bounded cross-check; unbounded Z3 tuning is not a completion requirement.

## Done when

- A checked-in executable Quint specification models the transitions above and TLC checks the safety properties: incompatible hook ownership never overlaps, exclusive hook holders exclude readers, same-epoch read overlap and compatible epoch overlap remain reachable, incompatible epochs never overlap, file-prelude evaluation is exclusive, queued cancellation and timeout cannot be admitted by stale wake-ups, nested conflicting calls are rejected before waiting when timeout-free (and bounded when `--timeout` is set), and `AbortWedged` aborts waiters while active runs drain under the documented ceiling.
- The model checks accounting and progress at the actual boundaries: a failed `applyRunEnvironment` leaves `waiters` and `activeRuns` balanced with no phantom claim, completed/canceled/timed-out turns retain no gate claim, `slot.Publishing` cannot lose or duplicate a claim, no pool with `Claimers > 0` is evicted, `EnsureWarm` observes the exact prelude tag or fails fast on supersession, and a named session's `SavedHandlers` never fire in another turn. Progress claims state scheduler and eventual-release assumptions; do not claim unconditional liveness beyond TLC's finite state space.
- Model checking uses a nontrivial finite configuration with two or three concurrent turns, at least two epochs, a named session carrying handlers, one file prelude, pool target two, and cancellation, disconnect and timeout interleavings. The evidence explains why the configuration is meaningful, distinguishes normal terminal states from deadlock, and shows a deliberately mutated rule producing a TLC violation or `quint run` counterexample rather than a vacuous pass.
- Code conformance is one thin F# ITF trace-replay test in `tests/Fsion.Tests` over internal `fsiond` types (`ProcessStateGate`, `SessionPool`, `NamedSessionEntry`), consuming `quint run --out-itf` traces and comparing observed allowed outcomes. Do not build a cross-process MBT framework or a second mock implementation.
- `dotnet fsi build.fsx -- formal` runs from a clean checkout, the existing `gate` matrix is unchanged, no shippable binary or hot path depends on Quint, and the existing probes plus the applicable repository gate still pass.

## Evidence and stopping conditions

Use the repository-owned `formal` entry point and record the Quint and backend versions, model parameters, assumptions, explored bounds or completeness status, property results and any counterexamples. Distinguish simulation from exhaustive TLC checking, finite-state safety from unbounded guarantees, and model results from implementation conformance. Ensure the intended competing actions and failure paths are reachable; demonstrate non-vacuity with a deliberately broken rule. Model-to-implementation evidence must exercise real fsion code, not a shadow model. Retain useful failing traces as reproducible regressions where feasible. A model that passes while a known in-scope implementation violation remains unresolved is not completion.

Stop and report immediately if user-only information is missing at the start; otherwise choose and report reversible defaults. Stop rather than weaken a contract, hide a counterexample, or make an irreversible or out-of-scope decision. If a contradiction or resource limit prevents acceptance, report the exact blocked property and evidence instead of claiming success. End with an evidence-to-criterion mapping and explicit residual gaps. Preserve existing relevant tests and run the applicable repository gate; do not claim results on untested OS/TFM combinations.

## Completion

Completed on 2026-12-12. Implementation frozen at commit `142d89734ff3ff5d51bfaa02e03490abb4900b31` on
`wxxb789/fsion-0011` after two review-fix rounds and approved by the Opus 5.5 Stage 3 re-review
round 3 (0 blocking findings). Evidence: [0011-formal-verification.md](../../evidence/0011-formal-verification.md)
records the exhaustive TLC safety check (103,888,789 generated / 15,699,705 distinct states, search
depth 45, no violation), the 11 reachability witnesses and 9 mutation counterexamples, and the thin
ITF conformance replay over the real `ProcessStateGate`, `SessionPool` and `NamedSessionEntry` on
net10.0 and net11.0. The dedicated `ubuntu-latest` `formal` CI job pins `@informalsystems/quint@0.35.0`
and Temurin JDK 25 LTS and remains outside the 3-OS × 2-TFM `gate` matrix.
