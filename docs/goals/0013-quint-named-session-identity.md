# Goal 0013 — Correct named-session identity and lifetime

Status: Provisional — refine after 0012, especially the generation-loss contract and observable conformance boundary.

Prerequisite: Accepted goal 0012.

## Purpose

Make named FSI state trustworthy across concurrent turns, reset, expiry and daemon replacement. A caller must not observe another session's bindings or unknowingly continue against lost state.

Read [Core Design](../core-design.md), [Runtime Invariants](../runtime-invariants.md), [Converged Specification](../specs/2026-11-22-fsion-core-design.md), and the repository/goal agent instructions. The long-term intent is executable formal correctness evidence for fsion's high-risk coordination protocols, not a formal rewrite of fsion or a proof of arbitrary F# scripts. Quint is a development-time dependency only; preserve the zero-CRT Zig client, F# daemon, private IPC, hot-path performance, existing public semantics and repository gate. Keep archived contracts and historical evidence intact. The existing implementation is evidence, not the sole authority for the intended model.

## Provisional basis for acceptance

An executable Quint model establishes exclusive per-session use, serialized same-name turns, explicit reset and idle-eviction semantics, separation of independent session identities, and generation-scoped tombstones. It explores concurrent use/reset/TTL, disconnect during acquisition, and daemon replacement; a lost session must report the documented explicit session-lost outcome until reset rather than silently claiming continuity. Normal TTL expiry and generation loss must not be conflated. A stale reference cannot reclaim or dispose a newer session. Progress claims name eventual release and scheduler assumptions.

Model-derived conformance evidence exercises actual named-session behavior through the public CLI and/or a justified internal seam, observes persistent bindings, independent-session isolation, reset, TTL and generation loss, and records bounds, real counterexamples or their absence, and residual gaps. Existing relevant tests remain passing; do not change public behavior simply to satisfy a model.

Before activation, refine the model's boundary against the accepted daemon model and the current tombstone/reset/TTL implementation; resolve whether any combined cross-generation property belongs in 0012 or here. Select a meaningful finite configuration and testable observation boundary without making the goal a general FSI semantics proof. Preserve the 0011 evidence and verification conventions. Aim for the skill's normal feedback window, not a deadline.
