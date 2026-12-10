# Goal 0012 — Correct endpoint ownership and daemon recovery

Status: Ready

Prerequisite: Accepted goal 0011 (reproducible formal verification and real-code conformance precedent).

## Purpose

Make fsion's daemon ownership and recovery protocol verifiably safe under racing clients and daemon generations, so one wedged script cannot silently corrupt ownership or unnecessarily disrupt other healthy work.

Read [Core Design](../core-design.md), [Runtime Invariants](../runtime-invariants.md), [Converged Specification](../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable formal correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Scope

Local endpoint acquisition, release and handoff, concurrent auto-start/start/stop/restart, cooperative cancellation, disconnect, evaluation-versus-acquisition timeout, non-collateral wedged draining, replacement startup and bounded old-generation retirement. Model Windows and POSIX ownership at an explicit abstract boundary; do not claim that OS locks, process scheduling, or arbitrary scripts are proved correct.

## Done when

- An executable Quint model allows multiple clients, competing daemon starts, overlapping old/new generations, cancellation, normal completion and uncooperative evaluation. It checks exclusive effective endpoint ownership, generation-scoped release/cleanup, no new admission after the drain boundary, and at-most-one terminal response per request (not exactly-once execution or delivery).
- Acquisition wait cancellation/timeout cannot trigger wedged-evaluation recovery. A cooperative cancellation leaves the serving daemon available; a genuinely wedged evaluation can relinquish its endpoint without immediately terminating healthy siblings. The model distinguishes graceful drain, explicit stop, crashes, and the documented hard retirement backstop. Healthy work is protected only within the contract's deadline; a successor's progress is conditional on startup and scheduling assumptions.
- Model checking includes racing startup, simultaneous drain triggers, late old-generation cleanup, interrupted handoff, healthy sibling completion and replacement startup failure/retry behavior consistent with the documented contract. Counterexamples, bounds and any unproved progress conditions are explicit.
- Model-derived tests exercise observable actual fsion CLI/IPC behavior: competing starts, timeout classification, endpoint handoff, a healthy overlapping request, and subsequent requests on the replacement. Test daemons are isolated per repository rules. Existing relevant runtime and packaging/IPC tests remain valid; report actual platform coverage and distinguish platform-specific integration evidence from abstract model results.
- The reproducible verification entry point from 0011 covers this model and relevant implementation conformance without adding shipping dependencies or changing existing semantics for convenience.

## Evidence and stopping conditions

Use a reproducible, repository-owned Quint verification entry point and record the tool/backend version, model parameters, assumptions, explored bounds or completeness status, property results and any counterexamples. Distinguish simulation from model checking, bounded safety from unbounded guarantees, and model results from implementation conformance. Ensure the intended competing actions and failure paths are reachable; demonstrate that a deliberately broken rule yields a counterexample rather than an invariant that passes vacuously. Model-to-implementation evidence must exercise real fsion code and compare observable outcomes, not a second mock implementation. Retain useful failing traces as reproducible regressions where feasible. A model that passes while a known in-scope implementation violation remains unresolved is not completion.

Stop and report immediately if user-only information is missing at the start; otherwise choose and report reversible defaults. Stop rather than weaken a contract, hide a counterexample, or make an irreversible or out-of-scope decision. If a contradiction or resource limit prevents acceptance, report the exact blocked property and evidence instead of claiming success. End with an evidence-to-criterion mapping and explicit residual gaps. Preserve existing relevant tests and run the applicable repository gate; do not claim results on untested OS/TFM combinations.
