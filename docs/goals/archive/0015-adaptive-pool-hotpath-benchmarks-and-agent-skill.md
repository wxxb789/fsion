# Goal 0015 — Adaptive SessionPool, hot-path zero-alloc polish, honest v0.3.0 benchmarks, Agent Skill and README positioning

Status: Active

Prerequisite: `main` @ `5c6f081` (Goals 0013 and 0014 merged).

## Purpose

Make `fsion` v0.3.0 self-consistent under bursty agent workloads and honest about what it is:
scale the collectible warm session pool adaptively within a bounded depth and let idle capacity
decay back to the baseline, remove avoidable hot-path allocations in output/diagnostic handling
and hook snapshot bookkeeping, measure the shipped v0.3.0 behavior instead of reusing older
numbers, and give coding agents and new users a direct entry point through an installable Agent
Skill and an accurate README.

Read [Core Design](../../core-design.md), [Runtime Invariants](../../runtime-invariants.md),
[Converged Specification](../../specs/2026-11-22-fsion-core-design.md), and the repository / goal
agent instructions. Preserve the zero-CRT Zig client, 100% F# daemon, private IPC, hot-path
latency budget, public semantics, protocol parity, repository gate, archived contracts, and
historical evidence.

## Scope

### 1. Goal contract and archive hygiene

- Move completed `0013-zero-friction-install-and-fsi-cli-dropin.md` and
  `0014-agent-batch-safety-streaming-v8-and-load-graph.md` into `docs/goals/archive/`, repairing
  only relative links for the `archive/` directory depth and leaving all scope, criteria, and
  measurements verbatim.
- Index Goal `0015` in `docs/goals/README.md` as the active contract and list `0013` and `0014`
  as completed and archived.

### 2. Bounded adaptive `SessionPool` sizing and formal alignment

- **Warm-depth policy.** Keep `--pool-size` / `FSION_POOL_SIZE` as the configured upper bound
  (default `4`, `0` disables warm sessions). Add `FSION_MAX_WARM_DEPTH` as an optional cap for the
  adaptive maximum and `FSION_WARM_DEPTH` as an explicit deterministic pin
  (`min == max == pinned`, including `0` to disable warm pooling); both overrides clamp to the
  configured `--pool-size` upper bound. Without a pin, the baseline
  `minWarmDepth` is `1`, the adaptive target starts at the baseline, and warmup raises it to the
  configured maximum while waiting for that depth.
- **Burst scaling.** On a pool miss, update demand time and raise the target by `+1` up to
  `maxWarmDepth` (and wake the replenisher). Warmup (`EnsureWarm`) fills to `maxWarmDepth`.
  Concurrent misses during a burst therefore converge on the bounded maximum and later burst
  requests are served from warm sessions instead of cold FSI creation.
- **Idle decay.** After an idle cooldown with no claims, queued claimants, or active warmup
  (`FSION_WARM_DECAY_MS`, default 30 s, `0` disables), decay the adaptive target back to
  `minWarmDepth`, trim excess warm sessions from every retained slot, and retire them through the
  existing discard/cleaner/collectible unload path so idle warm count, script assemblies, and RSS
  return to baseline. `EnsureWarm` and `Claim` refresh demand so active bursts do not decay.
- **Observability.** Preserve existing `MetricsInfo` fields (`PoolTarget` reports the current
  adaptive target) and add additive `warmTarget` / `warmMax` fields to running
  `daemon status --json` (and the plain status line), defaulting to `poolSize` when talking to a
  status frame without the extension. Update the Zig status codec and JSON writer in lockstep.
- **Formal model.** Update `specs/quint/reactor.qnt` with `MIN_WARM_DEPTH`,
  `MAX_WARM_DEPTH`, `warmTarget` and explicit idle-decay state semantics bound by
  `minWarmDepth <= warmTarget <= maxWarmDepth` and `warm <= warmTarget`, while preserving every
  existing safety invariant (hook isolation, epoch accounting, claim/publish accounting, no stale
  publication, pool retention, ALC/named-session ownership). Add a warm-miss bump witness, an
  idle-decay witness, and a bounds/decay mutant; regenerate checked-in reactor ITF traces and
  update `FormalTraceReplayTests` plus `.harness/Formal.fs` observations/mutations.
- **Deterministic tests.** Add black-box tests covering: burst contention raises the adaptive
  target within `FSION_MAX_WARM_DEPTH` and a subsequent burst is served without new cold claims;
  idle decay returns warm target, warm count, and script assemblies to the baseline; explicit
  `FSION_WARM_DEPTH=2` stays pinned through contention and `FSION_WARM_DEPTH=0` disables warm
  pooling; `daemon status --json` exposes additive `warmTarget`/`warmMax` without removing
  existing fields.

### 3. Hot-path zero-allocation polish

- **`src/fsiond/FsiEvaluator.fs` + `RunTextWriter.fs`**: eliminate redundant intermediate string
  allocations and passes on the eval/diagnostic/output path using single-pass
  `ReadOnlySpan<char>`/builder scans and single-materialization output text (for example, error
  detection over the writer without copying the whole buffer, marker-prefix truncation without a
  throwaway full string, and one output string per writer at response finalization). Preserve
  byte-for-byte output, diagnostic, exit-marker, streaming, and Windows header-normalization
  parity.
- **`src/fsiond/GlobalHooks.fs`**: replace the dynamic per-site `HookSite` closure layout and
  string-search snapshot bookkeeping with a fixed 13-slot flat layout and a `uint16` active-slot
  bitmask. Keep 100% of the existing session hook ownership, ALC/MVID attribution, multiset
  duplicate handling, named-session `SavedHandlers` re-attachment, drift detection, and
  `FormalTraceReplayTests` / `reactor.qnt` invariants.
- Keep all existing correctness tests green; do not re-introduce the reverted `HandleTracker`
  prefilter experiment or touch unrelated subsystems.

### 4. Honest 2026 v0.3.0 benchmark evidence

- Run the repository benchmark harness on this host after building the v0.3.0 binaries,
  comparing `fsion` against every available peer runner (`dotnet fsi`, and `bun`, `node`,
  `python`, `pwsh`, `powershell` where installed/supported), with real interleaved measurements
  and byte-parity verification.
- Measure and record: warm single-run unseen-script latency (`hello`, `typical`, `diverse`),
  the 12-script zero-gap burst (including an adaptive-pool burst starting from the baseline
  target), and `fsion batch` NDJSON throughput/latency alongside the equivalent CLI baselines where
  the harness supports them. Fix any benchmark-harness drift from Protocol v8 (for example the
  raw metrics request version in `_read_metrics`) rather than fabricating or bypassing numbers.
- Write `docs/evidence/0015-evidence.md` with exact environment, commands, raw medians/p95s,
  iterations, parity results, formal TLC state counts/depth, witness/mutant/conformance counts,
  honest caveats (cold vs warm vs burst vs batch; where native/peer runtimes win), and links to any
  generated benchmark report/results files. Do not mutate historical `0005` evidence.

### 5. Installable Agent Skill and v0.3.0 README positioning

- Add a concise, practical, installable fsion Agent Skill at `skills/fsion/SKILL.md` (plus any
  minimal supporting file if required) covering when to use `fsion`, `-e`, script-file execution,
  `--check [--json]`, `--session <id>` stateful exploration, `batch` NDJSON with
  `"replayable": false` / `outcomeUnknown`, `prelude.fsx` with transitive `#load` auto-refresh,
  `daemon status --json` and `daemon doctor`, and honest limits (when `dotnet build`/`dotnet test`
  are the right tool). Verify every flag and example against the built `main` CLI.
- Polish `README.md` for v0.3.0: lead with “The fast execution engine for F# scripts, .NET
  automation, and coding agents”, install quick start (`mise`, `install.sh`, `install.ps1`,
  `setup-fsion`), honest 2026 benchmark table linking to `docs/evidence/0015-evidence.md`, quick
  usage for drop-in `dotnet fsi` flags / `--check` / live streaming / adaptive pool, a pointer to
  the Agent Skill, and clear non-goals/boundaries. Keep CLI reference and boundary notes accurate
  to the shipped flags.

## Explicitly out of scope

- Cutting a git tag, publishing a release, pushing `main`, opening a PR, or merging; the work
  lands as clean reviewable commits on `feat/goal-0015-adaptive-pool-bench-skill`.
- Changing `ProtocolVersion`, the private IPC trust boundary, public HTTP/MCP surfaces, or any
  per-script disk artifact caching.
- Rewriting historical evidence (`0005` and earlier), archived goal contract scope, or unrelated
  daemon subsystems. Re-introducing the reverted `HandleTracker` prefilter experiment.
- Claiming benchmark numbers from runners that are not installed or from commands that did not
  run; silent fallbacks, mocked timings, or suppressed parity failures.

## Failure controls

- Never let `warmTarget` exceed `warmMax`, go below `0`, or bypass an explicit `FSION_WARM_DEPTH`
  pin; never disable `--pool-size 0` / `FSION_POOL_SIZE=0`.
- Never retire a claimed/in-use session during idle decay; trim only idle warm queue entries
  through the existing cleanup path and preserve collectible unloading.
- Do not weaken exact output/diagnostic/exit parity for allocation savings, and do not change the
  13 hook sites or their ALC/MVID ownership semantics during the flat-layout refactor.
- Do not fake benchmark parity or omit slow runs; report medians/p95s, sample counts, skipped
  runners, and caveats exactly as observed.
- Do not create temporary files inside the repository root; keep benchmark/work scratch in the
  harness-owned `bench/.work/` or `$TEMP`. Keep LF endings and `<= 1000` LOC per hand-written file.

## Done when

- `docs/goals/archive/` contains `0013` and `0014` with archive-correct relative links;
  `docs/goals/README.md` indexes `0015` active and lists `0013`/`0014` completed.
- Adaptive pool bounds, burst bump, idle decay, and explicit `FSION_WARM_DEPTH` pin/0 behavior
  are implemented in `SessionPool` + `SessionHost`/`Server`/client status codec, with deterministic
  tests passing and `warmTarget`/`warmMax` present in running `daemon status --json` alongside all
  previous fields.
- `reactor.qnt` models the bounded adaptive target with bump, decay and all prior invariants;
  `dotnet fsi build.fsx -- formal` passes TLC, regenerated ITF witnesses, mutations (including the
  new adaptive mutant), and dual-TFM conformance; checked-in reactor traces match the generated
  ones.
- `FsiEvaluator`/`RunTextWriter` show single-materialization/span-based diagnostic & output
  handling with full parity tests green; `GlobalHooks` uses a fixed 13-slot flat snapshot with a
  `uint16` active bitmask, and `IsolationTests`, `StateGuardTests`, `FormalTraceReplayTests`, and
  `ParityTests` pass.
- `docs/evidence/0015-evidence.md` records exact host environment, commands, raw medians/p95s for
  v0.3.0 warm single-run, 12-script adaptive burst, and batch mode versus installed peers, plus
  formal state counts/mutants and honest caveats; no historical evidence is altered.
- `skills/fsion/SKILL.md` exists and every command/flag in it is verified against the built CLI;
  `README.md` carries the v0.3.0 positioning, install quick start, honest benchmark table linking
  to `0015-evidence.md`, adaptive-pool/streaming/`--check`/Agent Skill pointers, and accurate
  boundaries.
- `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"` and the `net11.0`
  leg pass; `git ls-files --eol` shows only `i/lf`/`i/none`; every hand-written touched source is
  `<= 1000` LOC; `git status` is clean; work is committed on
  `feat/goal-0015-adaptive-pool-bench-skill` with no tag/push/PR.

## Evidence plan

Run the real commands and record exit codes plus excerpts:

1. `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`.
2. `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`.
3. `dotnet fsi build.fsx -- formal` (Quint/TLC + ITF witnesses + mutants + dual-TFM conformance).
4. Benchmark harness runs for v0.3.0 warm single-run, 12-script burst (including adaptive-pool
   burst), and `fsion batch`, recording environment, commands, raw timings, and parity.
5. Targeted `dotnet test --filter` runs for adaptive pool tests, hook/isolation/state guards,
   formal traces, and parity on both TFMs.
6. `git ls-files --eol`, LOC counts, `git status --short`, and `git log --oneline` for the branch.

## Merge condition

This goal is mergeable alone: adaptive pool behavior is bounded and preserves `--pool-size 0` and
explicit pins, status fields are additive, hot-path changes preserve parity and hook ownership,
benchmark evidence is additive under `docs/evidence/0015-*`, and the Agent Skill/README are
documentation-only. Requires no tag, push, or release publication to be accepted.

## Completion

Pending.
