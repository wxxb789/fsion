# Goal 0012 Evidence — Endpoint lifecycle, multiplexed IPC and generation recovery

## Summary

Goal `0012` adds an executable Quint model of the fsion client/daemon boundary and a
production-code conformance suite above it. The endpoint model is state-backed: cold-start lease
and `.busy` re-probe, pending/admitted request boundaries, endpoint ownership, Wedged/Tainted
retirement and replacement, POSIX idempotent socket stop, strict `--no-daemon` isolation, named-
session generation races, stdin routing/discard, per-request execution/response counts and batch
retry classification. Quint, TLC and the JVM remain development-time dependencies: the shipping
binaries never load them, and the per-PR gate does not install them.

`Server.handleConnection` now closes a request that was canceled before evaluation instead of
sending an exit-1 `Executed` frame. `retire()` cancels the stop token before aborting gate waiters,
and `SessionHost` reports `CanceledBeforeExecution`; the connection is disposed without a terminal
response. The model carries the same non-atomic boundary as `CONN_PENDING` and `pendingClosed`, so a
request taken just before retirement closes with no response instead of entering the wedged gate.

## Workflow policy

Quint/TLC is too heavy for every pull request. It runs from
[`.github/workflows/formal.yml`](../../.github/workflows/formal.yml), which supports manual
`workflow_dispatch` and reusable `workflow_call`; [`.github/workflows/release.yml`](../../.github/workflows/release.yml)
calls it as `formal` before `publish`. The per-PR `ci.yml` gate keeps the fast deterministic
`Category=Formal` conformance tests, which need no Quint, Node or JDK. The `formal` entry point builds
the shipping binaries itself, so a clean checkout works with Zig, Node and JDK 25 installed.

## Toolchain

| Component | Version |
| --- | --- |
| Quint | `@informalsystems/quint@0.35.0` (pinned in `.harness/Formal.fs` and `formal.yml`) |
| TLC | `TLC2 Version 2026.12.12.154714` (Quint `--backend=tlc`, 16 workers, 8192 MB heap) |
| TLA+ compilation | Apalache `0.62.4` (`quint verify` front end for TLC) |
| JVM | Eclipse Adoptium Temurin `25.0.5.1+2-LTS` (JDK 25 LTS; JDK 21 is rejected) |
| Models | [specs/quint/reactor.qnt](../../specs/quint/reactor.qnt) (997 LOC, module `reactor`), [specs/quint/endpoint.qnt](../../specs/quint/endpoint.qnt) (747 LOC, module `endpoint`) |

## Exhaustive TLC results

The table below is a local Windows measurement (2026-12-13), exhaustive
`quint verify --backend=tlc` with no `--max-steps`:

| Spec | Generated states | Distinct states | Depth | TLC step |
| --- | ---: | ---: | ---: | ---: |
| `reactor.qnt` (`0011`) | 103,888,789 | 15,699,705 | 45 | 224.47 s |
| `endpoint.qnt` (`0012`) | 2,810,040 | 1,891,927 | 46 | 27.25 s |

`endpoint.qnt` is well under the `<= 5,000,000` distinct-state budget. The complete formal run
(toolchain, both typechecks, both TLC checks, 40 reachability witnesses, 28 mutation witnesses,
dual-TFM conformance and hygiene) took **1004.43 s (16.74 min)** locally. The formal workflow has a
45-minute timeout and the combined target is <= 30 minutes; the local measurement leaves the
required headroom. The `ubuntu-latest` `formal` workflow was then measured at
[run 49006008511](https://github.com/wxxb789/fsion/actions/runs/49006008511): **23m36s** from run
creation (23m33s job; reactor TLC 677.94s, endpoint TLC 42.85s), all 11 steps PASS with 0
violations.

## Endpoint model bounds

- Two clients (`C_FIRST`, `C_BATCH`) compete for the per-endpoint startup lease; `.busy` is observed
  before attach, and the lease holder re-probes before spawning. Spawn guards are `lease != NONE`
  plus a holder/probe condition; no `spawns == 0` guard hides the lease/500 ms re-probe race.
- One shared endpoint with `GEN1` and replacement `GEN2`, plus an isolated one-shot lane.
- Endpoint ownership is a single `owner`; `listening` binds only after `hostReady`, teardown
  clears `listening` before `owner`, and a late idempotent `Stop` cannot clear a successor socket.
- Connections expose `ABSENT`, `IDLE`, `PENDING`, `INFLIGHT`, `DRAINING`, `RESPONDED`, `CLOSED` and
  `DONE`. Retirement leaves a `PENDING` request until it is closed with no response; only admitted
  in-flight siblings drain.
- Retirement causes: post-evaluation timeout, client disconnect, non-wedged taint, explicit
  Shutdown, idle TTL and crash. Wedged always implies Tainted; cooperative `--timeout` stays healthy.
- `hardKillDrain` and `crashStop` may fire while a sibling connection is in flight; they close both
  connections, clear the active stdin owner and record `hardKilled`/`crashKilled`.
- One named session with a generation tombstone; checks before and after acquire can interleave
  with a concurrent reset or TTL sweep. A stale-generation TTL sweep preserves the tombstone;
  current-generation sweep deletes it.
- One active `Execute` stdin channel with routing counts, detach-before-`Executed` and late-chunk
  discard. Per-connection execution and terminal-response counts are bounded by
  `respA/B <= execA/B <= 1`.
- The batch lane is a phase-composed finite model entered after the one-shot stage with a
  canonical endpoint state. It covers fresh/reused send, delivered, stale EOF, no response,
  deadline, not delivered, killed and reconnect. `batchResps <= 1` and
  `batchExecs <= 1 + batchKilledInFlight`.

## At-most-once boundary

The model proves at most one terminal response per request and at most one execution per admitted
request. A batch operation is at-most-once only while `batchKilledInFlight == 0`; a hard kill or
crash after evaluation starts and before the client observes a response, followed by the reused-
connection `.eof_before_response` retry, can execute the same item twice on the replacement. The
model exposes exactly that: `batchKilledInFlight == 1` permits `batchExecs == 2` while
`batchResps <= 1`. The evidence does not claim exactly-once side effects after accepted bytes.

## Reachability witnesses

`quint run --observation=<def>` fails when the state is never reached. Every endpoint trace is
pinned by seed and step bound in `.harness/Formal.fs`; each conformance expectation also checks the
claimed transition, not just the final state. The endpoint suite has 29 traces.

| Trace | Claimed transition |
| --- | --- |
| `cold-start-lease` | a client acquires the lease, spawns once and records the lease holder |
| `busy-attach` | `.busy` is observed, then the client connects without a second spawn |
| `endpoint-owner` | host initialization precedes listener bind and the socket identity |
| `retirement-pending` | a taken-but-unadmitted request closes after retirement with no response |
| `sibling-idle-closed` | retirement closes an idle/post-response sibling keep-alive |
| `sibling-draining` | a sibling already in `Execute` is marked draining during retirement |
| `sibling-drained` | the draining sibling completes and sends its one response |
| `wedge-timeout` | a post-evaluation timeout retires with Wedged + Tainted |
| `wedge-disconnect` | a disconnect retires with Wedged + Tainted |
| `tainted-drain` | a non-wedged tainted run retires with Tainted only |
| `cooperative-timeout` | a cooperative timeout leaves the generation healthy |
| `shutdown-no-respawn` | explicit Shutdown clears tombstones and does not respawn |
| `idempotent-stop` | a late Stop preserves the successor socket |
| `oneshot-collision` | a one-shot targeting a served endpoint fails closed before spawn |
| `oneshot-isolated` | a one-shot in a free lane spawns, serves and stops without shared ownership |
| `named-loss` | a non-reset named turn reports generation loss from a stale tombstone |
| `named-reset` | `--reset` deletes the tombstone before attaching a fresh session |
| `generation-reset-race` | a concurrent reset changes the generation after acquire and reports loss |
| `generation-ttl-race` | a concurrent stale TTL sweep leaves the tombstone and reports loss |
| `ttl-stale` | a stale-generation TTL sweep preserves the tombstone |
| `ttl-current` | a current-generation TTL sweep deletes the tombstone |
| `stdin-detached` | `PullStdinStream` is detached before `Executed` |
| `stdin-routing` | a requested stdin chunk is routed to the active `Execute` |
| `late-discard` | a late `StdinChunk` is discarded with no active `Execute` |
| `batch-stale-retry` | a reused `.eof_before_response` retries once and emits one response |
| `batch-hardkill-retry` | a killed in-flight attempt retries and executes again (boundary) |
| `batch-no-response` | a reused `.no_response` closes without retry |
| `batch-deadline` | a reused `.deadline_expired` closes without retry |
| `batch-fresh-eof` | a fresh connection's EOF is terminal without retry |

## Mutation witnesses

Each mutant replaces exactly one marked line and must violate the named property in a seeded
`quint run` simulation. The harness fails closed when an anchor is missing or a mutant passes.

| Mutant | Broken rule | Property |
| --- | --- | --- |
| `cold-start-lease` | spawn without the startup lease/probe condition | `coldStartSafe` |
| `bind-after-init` | bind the listener before SessionHost initialization | `endpointExclusive` |
| `sibling-idle-close` | leave an idle sibling keep-alive open after retirement | `siblingClosure` |
| `late-chunk-discard` | route a late stdin chunk with no active `Execute` | `multiplexSound` |
| `detach-before-executed` | send `Executed` without detaching `PullStdinStream` | `multiplexSound` |
| `cooperative-not-retire` | retire the generation on a cooperative timeout | `retirementSound` |
| `tombstone-only-shutdown` | clear tombstones on idle-TTL stop | `tombstoneSound` |
| `stop-before-release` | release endpoint ownership before listener teardown | `endpointExclusive` |
| `respawn-only-retirement` | spawn a replacement after Shutdown/idle/crash | `retirementSound` |
| `idempotent-socket` | unlink the successor socket on a late Stop | `endpointExclusive` |
| `generation-loss-before-acquire` | attach a stale named session as live | `tombstoneSound` |
| `ttl-stale-delete` | delete a stale-generation tombstone during TTL eviction | `tombstoneSound` |
| `ttl-current-generation-only` | delete a tombstone from a different generation | `tombstoneSound` |
| `oneshot-isolation` | let a one-shot own the shared endpoint | `oneshotIsolation` |
| `batch-reuse-without-probe` | reuse a batch connection without `isAlive` | `batchRetrySound` |
| `batch-retry-cause` | retry a `.no_response` delivery | `batchRetrySound` |
| `duplicate-execution` | finish a second execution for one request | `multiplexSound` |
| `duplicate-response` | send a second terminal response for one request | `multiplexSound` |
| `pending-exit1` | send a terminal response for a pending pre-admission request | `multiplexSound` |

The 0011 reactor witnesses and 9 reactor mutants remain unchanged and pass in the same run.

## Implementation conformance

`Fsion.Tests/FormalEndpointReplayTests.fs` (815 LOC, `Category=Formal`) checks every endpoint ITF
state against the model invariants, enforces repo-relative `#meta.source`, verifies each trace's
claimed transition, and drives production code on both `net10.0` and `net11.0`:

- a held `fsion batch` connection plus a wedged trigger: the sibling closes, the batch reconnects
  to the replacement without a 60 s wait and without a silent exit-1;
- deterministic replacement wait on `DaemonPid()` change before the batch resend;
- a healthy sibling `Execute` still running when the trigger run is wedged: it completes normally,
  then the replacement generation serves;
- named-session generation loss across a wedged respawn, `--reset` recovery, explicit Shutdown
  clearing and idle-TTL preservation;
- current-generation-only TTL tombstone eviction using the real `NamedSessionStore`;
- strict `--no-daemon` collision fail-closed through `FSION_ONESHOT_PIPE`;
- a reused stale EOF retries exactly once, while a post-frame EOF on a reused connection is
  reported and never retried.

All test daemons use per-test `FSION_PIPE`/`FSIOND_PATH`; no shadow model or mocked daemon is used
for the production probes. The fast `Category=Formal` suite (14 tests per TFM: 5 reactor + 9
endpoint) passes on both target frameworks.

## Repository footprint

- `specs/quint/endpoint.qnt` (747 LOC) and 29 checked-in traces under
  `specs/quint/traces/endpoint/`, all with `#meta.source = specs/quint/endpoint.qnt`.
- `.harness/Formal.fs` (540 LOC) verifies both specs, writes per-spec traces/mutants under
  gitignored `artifacts/formal/`, and builds the shipping binaries before conformance.
- `src/fsiond/Server.fs` stop-token connection closure and `SessionHost` canceled-before-execution
  reporting; `docs/runtime-invariants.md` records the sibling-close invariant.
- `formal.yml` manual/reusable workflow and `release.yml` wiring; `ci.yml` retains only the fast
  gate.
- Zero `_apalache-out/` leakage; LF hygiene and `CiWorkflowParityTests` stay green.

## Residual gaps

- Model results are finite-state safety results, not liveness, OS-lock correctness, pipe/socket
  semantics or arbitrary-script correctness.
- Windows `.busy` probing and POSIX `flock`/idempotent socket stop are represented by one abstract
  ownership/lock boundary. The model has no platform parameter and does not replay every kernel
  primitive; it proves protocol-level safety, not per-OS lock semantics.
- The batch phase resets unrelated endpoint history after one-shot completion to keep the finite
  graph bounded; batch safety is proven in that canonical phase.
- The table above is a local Windows measurement. The `ubuntu-latest` `formal` run linked above took
  23m36s end to end, inside the 45-minute timeout and the <= 30-minute combined target.
- Stage 1 ended with a clean local commit; Stage 4 archives the goal and opens the PR under owner
  authorization.
