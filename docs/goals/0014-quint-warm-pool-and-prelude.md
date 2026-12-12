# Goal 0014 — Correct warm-session ownership and prelude freshness

Status: Provisional — refine after the initial verification experience.

Prerequisite: Accepted goal 0011; can be pursued independently of 0012–0013 if their accepted outcomes are not required by the refined model.

## Purpose

Protect fsion's latency-critical warm session pool from concurrency errors without sacrificing its fast path. A session must be owned once, must not be reused after executing a stateless script, and must match the prelude semantics promised to its consumer.

Read [Core Design](../core-design.md), [Runtime Invariants](../runtime-invariants.md), [Converged Specification](../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable formal correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Provisional basis for acceptance

A Quint model covers creation, publishing, foreground claim, background replenishment, prelude-tag change, retention and eviction, creation failure, and explicit warmup. It establishes mutually exclusive ownership, no lost or duplicated session claims, no reuse of used stateless sessions, correct prelude version at the documented observation boundary, no eviction of a pool with active claimers, and correct handling of publication races and stale or failed prelude evaluations. It distinguishes pool watermarks from actual hard bounds and allows cold claims, zero-pool/oneshot behavior, and concurrent edits according to the real contract; `--pool-size 0` disables warm pooling and oneshot creates only its requested session.

Verification reaches meaningful overlapping foreground/background activity and prelude changes, with actual code conformance evidence for publication/claim, retention and warmup outcomes. Record checker bounds, assumptions, nonvacuity evidence and uncovered paths. The existing latency and resource behavior must not be degraded to make the model easier to pass; use the project's existing performance evidence conventions if runtime code changes.

## Current implementation surface

`src/fsiond/SessionPool.fs` owns the per-spec pool (`targetPoolSize` from `DefaultPoolSize = 4` in `src/Fsion.Protocol/Protocol.fs`), creation/publishing, `Claim`, `replenish` and `EnsureWarm`; `src/fsiond/SessionHost.fs` retains two prelude specs, tracks `Claimers`, refreshes `Tag` under `creationGate` and gates refill on a 250 ms quiet window; `src/fsiond/Prelude.fs` defines `Spec`/`Tag` with SHA-256 file identity. File-prelude creation serializes through `ProcessStateGate` (`TryEnterFilePrelude`, `EnterFilePreludeBlocking`) plus `creationGate`, and a cold claim releases `creationGate` before blocking. Existing probes: `tests/Fsion.Tests/PreludeConcurrencyTests.fs`, `tests/Fsion.Tests/LatencyTests.fs` and `tests/Fsion.Tests/SeamCTests.fs`.

Before activation, refine how prelude identity is observed during concurrent file edits, the `ProcessStateGate` + `creationGate` atomicity boundary, and which pool/cleanup ownership transitions should be shared with 0015. Do not model the F# compiler, filesystem hashing algorithm or NuGet resolver themselves. Retain the established reproducible verification and evidence conventions.
