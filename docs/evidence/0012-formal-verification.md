# Goal 0012 Evidence — Endpoint lifecycle, multiplexed IPC and generation recovery

## Summary

Goal `0012` adds an executable Quint model of the fsion client/daemon boundary and a
production-code conformance suite above it. The model covers `AutoStartLock` cold-start
coordination and `.busy` attach, single-owner endpoint bind/teardown/release, Wedged/Tainted
retirement and replacement, POSIX idempotent socket stop, strict `--no-daemon` isolation,
named-session generation tombstones, multiplexed stdin detachment/late-chunk discard and
`fsion batch` retry classification. Quint, TLC and the JVM remain development-time dependencies:
the shipping binaries never load them, and the per-PR gate does not install them.

The implementation bug identified by Goal `0012` is fixed: `Server.handleConnection` now
observes a server stop/retirement token, so an idle or post-response sibling keep-alive
connection closes cleanly after any in-flight request completes instead of holding the 60 s
drain open or admitting a follow-up `Execute` that silently returns exit-1 `canceledOutcome`.
`fsion batch` therefore observes EOF on the old generation and reconnects to the replacement.

## Workflow policy

Quint/TLC is too heavy for every pull request. It runs from
[`.github/workflows/formal.yml`](../../.github/workflows/formal.yml), which supports manual
`workflow_dispatch` and reusable `workflow_call`; [`.github/workflows/release.yml`](../../.github/workflows/release.yml)
calls it as `formal` before `publish`. The per-PR `ci.yml` gate keeps the fast deterministic
`Category=Formal` conformance tests (ITF replay and real `fsion`/`fsiond`/`Fsion.Protocol`
probes), which need no Quint, Node or JDK. The `formal` entry point builds the shipping binaries
itself, so a clean checkout works with Zig, Node and JDK 25 installed.

## Toolchain

| Component | Version |
| --- | --- |
| Quint | `@informalsystems/quint@0.35.0` (pinned in `.harness/Formal.fs` and `formal.yml`) |
| TLC | `TLC2 Version 2026.12.12` (Quint `--backend=tlc`, 16 workers, 8192 MB heap) |
| TLA+ compilation | Apalache `0.62.4` (`quint verify` front end for TLC) |
| JVM | Eclipse Adoptium Temurin `25.0.5.1+2-LTS` (JDK 25 LTS; JDK 21 is rejected) |
| Models | [specs/quint/reactor.qnt](../../specs/quint/reactor.qnt) (997 LOC, module `reactor`), [specs/quint/endpoint.qnt](../../specs/quint/endpoint.qnt) (632 LOC, module `endpoint`) |

## Exhaustive TLC results

`dotnet fsi build.fsx -- formal` on Windows (local measurement, 2026-12-12), exhaustive
`quint verify --backend=tlc` with no `--max-steps` truncation:

| Spec | Generated states | Distinct states | Depth | TLC step |
| --- | ---: | ---: | ---: | ---: |
| `reactor.qnt` (`0011`) | 103,888,789 | 15,699,705 | 45 | 237.29 s |
| `endpoint.qnt` (`0012`) | 1,254,082 | 1,194,906 | 47 | 19.82 s |

`endpoint.qnt` is well under the `<= 5,000,000` distinct-state budget. The complete formal run
(toolchain, both typechecks, both TLC checks, 35 reachability witnesses, 26 mutation witnesses,
dual-TFM conformance and hygiene) took **997.38 s (16.62 min)** locally. The formal workflow has
a 45-minute timeout and the combined target is <= 30 minutes; the local measurement leaves the
required headroom, though ubuntu-latest wall-clock is measured in CI.

## Endpoint model bounds

- Two clients (`C_FIRST`, `C_BATCH`) compete for the per-endpoint startup lease; `.busy` attach is
  exercised without acquiring the lease or spawning.
- One shared endpoint with `GEN1` and replacement `GEN2`, plus an isolated one-shot lane.
- Endpoint ownership is a single `owner`; `listening` binds only after `hostReady`, teardown
  clears `listening` before `owner`, and a late idempotent `Stop` cannot clear a successor socket.
- One trigger connection and one sibling keep-alive connection; both idle/post-response closure
  and a healthy in-flight sibling drain are reachable.
- Retirement causes: post-evaluation timeout, client disconnect, non-wedged taint, explicit
  Shutdown, idle TTL and crash. Wedged always implies Tainted; cooperative `--timeout` stays healthy.
- One named session with a generation tombstone; stale-generation TTL sweeps preserve it and
  current-generation sweeps delete it.
- One active `Execute` stdin channel with detach-before-`Executed` and late-chunk discard.
- Batch delivery classes: fresh/reused send, delivered, stale EOF, no response, deadline,
  not delivered and reconnect.

## Reachability witnesses

`quint run --observation=<def>` fails when the state is never reached. The 24 checked-in endpoint
traces are pinned by seed and step bound in `.harness/Formal.fs`; each conformance expectation
also checks the claimed transition (not just the final state).

| Trace | Claimed transition |
| --- | --- |
| `cold-start-lease` | a client acquires the lease, spawns once and records the lease holder |
| `busy-attach` | `.busy` is observed, then the batch client connects without a second spawn |
| `endpoint-owner` | host initialization precedes listener bind and the socket identity |
| `sibling-idle-closed` | retirement closes an idle/post-response sibling keep-alive |
| `sibling-draining` | a sibling already in `Execute` is marked draining during retirement |
| `sibling-drained` | the draining sibling completes and closes |
| `wedge-timeout` | a post-evaluation timeout retires with Wedged + Tainted |
| `wedge-disconnect` | a disconnect retires with Wedged + Tainted |
| `tainted-drain` | a non-wedged tainted run retires with Tainted only |
| `cooperative-timeout` | a cooperative timeout leaves the generation healthy |
| `shutdown-no-respawn` | explicit Shutdown clears tombstones and does not respawn |
| `idempotent-stop` | a late Stop preserves the successor socket |
| `oneshot-collision` | a one-shot targeting a served endpoint fails closed before spawn |
| `oneshot-isolated` | a private one-shot spawns, serves and stops without shared ownership |
| `named-loss` | a non-reset named turn reports generation loss from a stale tombstone |
| `named-reset` | `--reset` deletes the tombstone before attaching a fresh session |
| `ttl-stale` | a stale-generation TTL sweep preserves the tombstone |
| `ttl-current` | a current-generation TTL sweep deletes the tombstone |
| `stdin-detached` | `PullStdinStream` is detached before `Executed` |
| `late-discard` | a late `StdinChunk` is discarded with no active `Execute` |
| `batch-stale-retry` | a reused `.eof_before_response` retries once and reconnects |
| `batch-no-response` | a reused `.no_response` closes without retry |
| `batch-deadline` | a reused `.deadline_expired` closes without retry |
| `batch-fresh-eof` | a fresh connection's EOF is terminal without retry |

## Mutation witnesses

Each mutant replaces exactly one marked line and must fail `quint run --invariant=<property>`
with an `Invariant violated` counterexample. The harness fails closed when an anchor is missing
or a mutant passes.

| Mutant | Broken rule | Property |
| --- | --- | --- |
| `cold-start-lease` | spawn without holding the startup lease | `coldStartSafe` |
| `bind-after-init` | bind the listener before SessionHost initialization | `endpointExclusive` |
| `sibling-idle-close` | leave an idle sibling keep-alive open after retirement | `siblingClosure` |
| `late-chunk-discard` | route a late stdin chunk to no active `Execute` | `multiplexSound` |
| `detach-before-executed` | send `Executed` without detaching `PullStdinStream` | `multiplexSound` |
| `cooperative-not-retire` | retire the generation on a cooperative timeout | `retirementSound` |
| `tombstone-only-shutdown` | clear tombstones on idle-TTL stop | `tombstoneSound` |
| `stop-before-release` | release endpoint ownership before listener teardown | `endpointExclusive` |
| `respawn-only-retirement` | spawn a replacement after Shutdown/idle/crash | `retirementSound` |
| `idempotent-socket` | unlink the successor socket on a late Stop | `endpointExclusive` |
| `generation-loss-before-acquire` | attach a stale named session as live | `tombstoneSound` |
| `ttl-stale-delete` | delete a stale-generation tombstone during TTL eviction | `tombstoneSound` |
| `ttl-current-generation-only` | delete a tombstone from a different generation | `tombstoneSound` |
| `oneshot-isolation` | let a one-shot join the shared daemon | `oneshotIsolation` |
| `batch-reuse-bad-outcome` | reuse a batch connection after `.no_response` | `batchRetrySound` |
| `batch-reuse-without-probe` | reuse a batch connection without `isAlive` | `batchRetrySound` |
| `batch-retry-cause` | retry a `.no_response` delivery | `batchRetrySound` |

The 0011 reactor witnesses and 9 reactor mutants remain unchanged and pass in the same run.

## Implementation conformance

`Fsion.Tests/FormalEndpointReplayTests.fs` (750 LOC, `Category=Formal`) checks every endpoint ITF
state against the model invariants, enforces repo-relative `#meta.source`, verifies each trace's
claimed transition, and drives production code on both `net10.0` and `net11.0`:

- a held `fsion batch` connection plus a wedged trigger: the sibling closes, the batch reconnects
  to the replacement without a 60 s wait and without a silent exit-1;
- a healthy sibling `Execute` still running when the trigger run is wedged: it completes normally,
  then the replacement generation serves;
- named-session generation loss across a wedged respawn, `--reset` recovery, explicit Shutdown
  clearing and idle-TTL preservation;
- current-generation-only TTL tombstone eviction using the real `NamedSessionStore`;
- strict `--no-daemon` collision fail-closed through `FSION_ONESHOT_PIPE`;
- a reused stale EOF retries exactly once, while a post-frame EOF on a reused connection is
  reported and never retried.

All test daemons use per-test `FSION_PIPE`/`FSIOND_PATH`; no shadow model or mocked daemon is
used for the production probes. The fast `Category=Formal` suite (14 tests per TFM: 5 reactor +
9 endpoint) passes on both target frameworks.

## Repository footprint

- `specs/quint/endpoint.qnt` (632 LOC) and 24 checked-in traces under
  `specs/quint/traces/endpoint/`, all with `#meta.source = specs/quint/endpoint.qnt`.
- `.harness/Formal.fs` (529 LOC) verifies both specs, writes per-spec traces/mutants under
  gitignored `artifacts/formal/`, and builds the shipping binaries before conformance.
- `src/fsiond/Server.fs` stop-token connection closure; `docs/runtime-invariants.md` records the
  sibling-close invariant.
- `formal.yml` manual/reusable workflow and `release.yml` wiring; `ci.yml` retains only the fast
  gate.
- Zero `_apalache-out/` leakage; LF hygiene and `CiWorkflowParityTests` stay green.

## Residual gaps

- Model results are finite-state safety results, not liveness, OS-lock correctness, pipe/socket
  semantics or arbitrary-script correctness.
- Windows and POSIX ownership are modeled at an abstract parameterized boundary, not separately
  replayed against every kernel primitive.
- TLC wall-clock above is a local Windows measurement; the formal workflow's ubuntu-latest runtime
  is verified in GitHub Actions. The goal budget is <= 30 minutes with a 45-minute timeout.
