# Goal 0011 — Executable correctness of ProcessStateGate

Status: Ready

Prerequisite: None; builds on the accepted ProcessStateGate behavior recorded in goal 0007.

## Purpose

Make the highest-leverage fsion concurrency contract independently checkable and establish a useful reference for subsequent formal verification. A maintainer should be able to discover invalid interleavings in the design and detect divergence of real ProcessStateGate behavior before relying on the next optimization.

Read [Core Design](../core-design.md), [Runtime Invariants](../runtime-invariants.md), [Converged Specification](../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable formal correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Scope

The gate's admission, active epochs, exclusive file-prelude access, release, queued cancellation/timeout, FIFO fairness and nested conflicting-epoch behavior. Represent cwd/environment as abstract epoch identities. Respect the documented final-turn cwd restoration and cancellation semantics; do not claim isolation from arbitrary scripts that deliberately mutate process-global state. Keep the first feedback window focused on this gate rather than building a general verification framework; `creationGate`, prelude compilation and session cleanup appear only as abstract prelude activity, with their ownership contracts in 0014 and 0015.

## Current implementation surface

`ProcessStateGate` (`src/fsiond/ProcessStateGate.fs`) owns `Enter`/`Exit`, file-prelude admission, the FIFO wait queue and `AbortWedged`; `SessionHost.Execute` (`src/fsiond/SessionHost.fs`) rejects a blank or missing working directory before `Enter`, classifies a directory that disappears at `applyRunEnvironment` as `InvalidWorkingDirectoryException`, and rejects a timeout-free conflicting nested call through `IsNestedConflict`. File-prelude claims enter through `src/fsiond/SessionPool.fs` (`TryEnterFilePrelude` on background refill, `EnterFilePreludeBlocking` on a cold claim). Existing probes: `tests/Fsion.Tests/HardeningTests.fs` and `tests/Fsion.Tests/PreludeConcurrencyTests.fs`.

## Done when

- A checked-in executable Quint specification describes legitimate concurrent gate transitions, including overlapping same-epoch runs, distinct epochs, exclusive prelude evaluation, queued requests, cancellation and release. Model checking checks that incompatible active epochs never overlap, prelude evaluation is exclusive, canceled waiters cannot be admitted by stale wake-ups, ownership/release accounting is consistent, and a timeout-free conflicting nested call is rejected before `Enter` instead of waiting on itself (a nested call with `--timeout` is bounded by that deadline). A completed, canceled or timed-out run, and a waiter aborted by generation retirement (`AbortWedged`), cannot retain a gate claim; an active run at retirement drains under the 60 s ceiling. A blank or missing working directory is rejected before any claim.
- The documented FIFO policy is encoded at its actual admission boundary, including a queued competing epoch and subsequent same-epoch arrivals. Legal same-epoch overlap remains reachable. Progress/starvation claims state their scheduler and eventual-release assumptions; exercise finite waiting/cancellation races and do not claim unconditional liveness if the checker cannot establish it.
- Verification runs on a nontrivial finite configuration with multiple competing requests, at least two distinct epochs, prelude activity and cancellation/release interleavings. The evidence states why the configuration is meaningful, distinguishes normal terminal states from deadlock, and exhibits a counterexample for an intentionally violated isolation or admission rule.
- Real gate behavior is tested against model-derived scenarios or traces, including compatible overlap, incompatible admission, exclusive prelude, cancellation while waiting and conflicting nested access. The observed events/outcomes are checked against the model's allowed behavior; relevant existing tests pass. Any discovered in-scope design/implementation discrepancy is resolved under the existing contract or reported as a blocker.
- Maintainers can rerun the checks from a clean development checkout using a documented, reproducible entry point integrated with the project's existing verification conventions; Quint does not become a shipping dependency or a requirement on the execution hot path.

## Evidence and stopping conditions

Use a reproducible, repository-owned Quint verification entry point and record the tool/backend version, model parameters, assumptions, explored bounds or completeness status, property results and any counterexamples. Distinguish simulation from model checking, bounded safety from unbounded guarantees, and model results from implementation conformance. Ensure the intended competing actions and failure paths are reachable; demonstrate that a deliberately broken rule yields a counterexample rather than an invariant that passes vacuously. Model-to-implementation evidence must exercise real fsion code and compare observable outcomes, not a second mock implementation. Retain useful failing traces as reproducible regressions where feasible. A model that passes while a known in-scope implementation violation remains unresolved is not completion.

Stop and report immediately if user-only information is missing at the start; otherwise choose and report reversible defaults. Stop rather than weaken a contract, hide a counterexample, or make an irreversible or out-of-scope decision. If a contradiction or resource limit prevents acceptance, report the exact blocked property and evidence instead of claiming success. End with an evidence-to-criterion mapping and explicit residual gaps. Preserve existing relevant tests and run the applicable repository gate; do not claim results on untested OS/TFM combinations.
