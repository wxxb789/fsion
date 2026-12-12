# Goal 0015 — Correct session retirement and bounded cleanup

Status: Provisional — refine after the session and pool outcomes.

Prerequisite: Accepted goals 0013 and 0014.

## Purpose

Ensure that session retirement, deferred cleanup and backpressure preserve ownership and resource accounting during cancellation, reset, TTL, creation failures and concurrent cleanup. This closes the highest-risk lifecycle obligations in the initial formal verification series.

Read [Core Design](../core-design.md), [Runtime Invariants](../runtime-invariants.md), [Converged Specification](../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable formal correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Provisional basis for acceptance

A Quint model of the relevant lifecycle transitions establishes that a retired session cannot be claimed, cleanup ownership is not duplicated or lost, active work is not disposed by another request, the documented pending-cleanup queue bound of 16 holds at the actual accounting boundary, and required cleanup occurs before the corresponding response or metric barrier when the contract requires it. Retirement detaches both stateless script-owned handlers and named-session `SavedHandlers`, and the unload probe tracks `WeakReference`s to collectible assemblies selected by `Assembly.IsCollectible`, never by `AssemblyLoadContext.GetLoadContext`. It covers concurrent enqueue/drain, creation failure, cancellation, reset/TTL retirement, and forced versus quiet-gated cleanup; `prepareCleanupWork` (`clearScriptStatics` plus `IDisposable.Dispose`) runs outside the backpressure gate. Lock-order and progress properties are checked only under explicit assumptions about external callbacks, GC and eventual completion.

Model-derived conformance evidence exercises actual cleanup accounting, retirement paths and relevant metrics, alongside existing runtime tests for handle release and collectible unloading. Distinguish abstract ownership guarantees from physical resource release, runtime GC behavior and arbitrary user disposers. Report exact limits, supported and unsupported properties, counterexamples and actual platform coverage. The series leaves a reproducible verification surface with stable named properties and maintained implementation conformance evidence; it does not introduce a runtime scheduler or a second daemon implementation.

## Current implementation surface

`SessionCleaner` (`src/fsiond/SessionLifecycle.fs`) owns `pendingCleanups` (backpressure at 15, bound 16), `releasedSessions`, two-phase unload and `DrainBlocking` (the `GetMetrics` barrier); `src/fsiond/RuntimeGuards.fs` owns `clearScriptStatics`, `src/fsiond/HandleTracker.fs` owns the file-handle baseline and sweep, `src/fsiond/GlobalHooks.fs` owns handler attribution/detachment, and `src/fsiond/SessionHost.fs` orders stateless `ProcessStateGate.Exit` before release and reply. Existing probes: `tests/Fsion.Tests/StateGuardTests.fs`, `tests/Fsion.Tests/PreludeConcurrencyTests.fs`, `tests/Fsion.Tests/IsolationTests.fs` and `tests/Fsion.Tests/LatencyTests.fs`.

Before activation, refine whether the existing 0013/0014 models already establish some retirement obligations and avoid duplicate modeling. Establish the smallest remaining meaningful scope and observable cleanup seam from prior evidence; split only if the feedback window would otherwise be exceeded. Preserve previous accepted behavior and verification evidence.
