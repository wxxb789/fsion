# Goal 0015 Evidence — Adaptive SessionPool, hot-path zero-alloc polish, honest v0.3.0 benchmarks, Agent Skill and README positioning

Status: Phase 1 implementation and verification record (gate legs recorded below after execution).

This record maps every Goal 0015 clause to the artifact, test, or command that proves it. It
reports only what ran on this host (`win-x64`, .NET SDK 11.0.101 with 10.0.16/11.0.1 runtimes,
Zig 0.17.1, Quint 0.35.0, Temurin OpenJDK 25.0.5.1, Node 26.15.0, bun 1.4.5, Python 3.12.10,
PowerShell 7.7.1 / Windows PowerShell 5.1). POSIX behavior is covered by the 3-OS gate matrix
and OS-agnostic test bodies; it is not claimed as executed here.

## 1. Contract, archive and layout

| Area | Files |
|---|---|
| Contract | `docs/goals/0015-adaptive-pool-hotpath-benchmarks-and-agent-skill.md`; `0013` and `0014` moved to `docs/goals/archive/` with archive-depth evidence links repaired only |
| Adaptive pool runtime | `src/Fsion.Protocol/Protocol.fs` (`WarmPoolPolicy` with clamped `FSION_WARM_DEPTH`/`FSION_MAX_WARM_DEPTH` resolution and `FSION_WARM_DECAY_MS`, v8-gated `StatusInfo.WarmTarget`/`WarmMax`), `src/fsiond/SessionPool.fs` (required `warmPolicy`, bounded target, idle decay), `src/fsiond/Program.fs` (single env parse and policy resolution), `src/fsiond/SessionHost.fs`, `src/fsiond/Server.fs` |
| Zig status codec | `src/fsion-client/protocol.zig` (reads `warm_target`/`warm_max` together or neither, `poolSize` fallback, ignores trailing status bytes; boundary tests), `daemon.zig` plain status line, `json.zig` JSON keys |
| Hot-path polish | `src/fsiond/RunTextWriter.fs` (`DiagnosticNormalizer`, span line mapping, `String.Concat`, chunk scan with pooled carry, marker truncation), `src/fsiond/FsiEvaluator.fs` (span whitespace/`#if` checks, normalizer reuse including `WindowsPath` stdin FS0078 parity), `src/fsiond/SessionHost.fs` (direct captured-exit outcome), `src/fsiond/GlobalHooks.fs` (one 13-entry `HookSlot[]` table, privately constructed `HookSnapshot`, `uint16 Active` mask computed by factory) |
| Formal model | `specs/quint/reactor.qnt` (`MIN_WARM=1`, `MAX_WARM=2`, `warmTarget`, `bumpedWarmTarget`, `ensureRaiseTarget`, `decayWarmTarget` with trim mutant, `adaptiveBounds`, `observeAdaptiveBump`, `observeAdaptiveDecay`), `.harness/Formal.fs` (13 reactor witnesses, 11 reactor mutants), `specs/quint/traces/*.itf.json` (13 regenerated reactor traces including `adaptive-bump` and `adaptive-decay`), `tests/Fsion.Tests/FormalTraceReplayTests.fs` (real adaptive `SessionPool` replay) |
| Tests | `tests/Fsion.Tests/AdaptivePoolTests.fs` (6 facts), `tests/Fsion.Tests/ProtocolStatusTests.fs` (v7 legacy status), `tests/Fsion.Tests/FormalTraceReplayTests.fs` (adaptive trace pool replay), `src/fsion-client/protocol.zig` (2 Zig tests invoked by gate `zig-client`); existing `IsolationTests`, `ParityTests`, `StreamingTests`, `StateGuardTests` |
| Benchmarks | `bench/run-bench.py` (core interleaved rounds, burst) and `bench/bench_modes.py` (adaptive burst, batch, phase probe, report), `docs/evidence/0015-benchmark-report.md`, `docs/evidence/0015-benchmark-results.json` |
| Skill and docs | `skills/fsion/SKILL.md`, `README.md`, `docs/runtime-invariants.md`, `docs/goals/README.md` |

Largest touched hand-written files: `tests/Fsion.Tests/FormalTraceReplayTests.fs` 998 lines,
`specs/quint/reactor.qnt` 917, `src/fsiond/FsiEvaluator.fs` 794, `src/fsiond/SessionHost.fs` 752,
`src/Fsion.Protocol/Protocol.fs` 708, `src/fsiond/SessionPool.fs` 689, `bench/bench_modes.py`
681, `src/fsiond/GlobalHooks.fs` 654, `bench/run-bench.py` 618, `.harness/Formal.fs` 560,
`src/fsiond/RunTextWriter.fs` 480, `src/fsion-client/protocol.zig` 344,
`tests/Fsion.Tests/AdaptivePoolTests.fs` 314, `tests/Fsion.Tests/ProtocolStatusTests.fs` 80 — all
`<= 1000` LOC (gate `loc-guard`; the existing `SeamCTests.fs` remains untouched at 962 lines).

## 2. Bounded adaptive SessionPool and status extension

Policy: `--pool-size` / `FSION_POOL_SIZE` is the hard configured upper bound (default 4; `0`
disables warm sessions). `WarmPoolPolicy.resolve` clamps both `FSION_MAX_WARM_DEPTH` (adaptive
maximum) and `FSION_WARM_DEPTH` (fixed pin, including `0`) to that configured bound; invalid or
negative env values are ignored, `FSION_WARM_DECAY_MS` defaults to `30000` (`0` disables decay),
and `Adaptive` is derived as `MaxDepth > MinDepth`. `Program.fs` parses the env values once and
calls `WarmPoolPolicy.resolve` once next to `PoolSize`; `SessionPool` requires the resolved policy.
Without a pin, `minWarmDepth = 1`, the target starts at `1`, a pool miss records demand time and
raises the target `+1` up to `maxWarmDepth` (waking the replenisher), and `EnsureWarm` raises the
target to `maxWarmDepth` before waiting. The warm-pool variables are daemon-start settings: a
bare `FSION_WARM_DEPTH=... fsion ...` applies them only when that call auto-starts the daemon.

Decay: the replenisher calls `decayIdleTarget` only when `MaxDepth > MinDepth`, `IdleDecayMs > 0`,
`claimWaiters = 0` and `ensureWarmActive = 0`; under `poolGate` it then requires demand idle time
`>= IdleDecayMs` and no slot `Claimers`/`WarmupWaiters` (publication and creation-gate invariants
follow from running on the replenisher thread). When all hold, `warmTarget` returns to
`minWarmDepth` and excess warm sessions per slot go through the existing discard/cleaner path
(collectible unload).

`StatusInfo` carries additive trailing `WarmTarget`/`WarmMax` after `GenerationId`.
`writeResponsePayloadWithVersion` writes those two fields only for response version `>= 8`; a v7
response omits them so the released v0.2.0 v7 client still decodes `daemon status` (its decoder
requires exact payload consumption). F# `parseResponse` and Zig `protocol.zig` both read the
warm pair together or neither and fall back both fields to `PoolSize` when absent; the Zig decoder
also ignores trailing bytes after known status fields like F#. `ProtocolStatusTests` covers a v7
writer frame, a raw legacy v7 status frame, and a v8 frame; `protocol.zig` has two Zig tests for
the legacy/pair/trailing cases, and gate `zig-client` runs them. `daemon status --json` adds
`warmTarget` and `warmMax` without removing any field. Example from the built net10.0 client
during skill smoke: `{"running":true,...,"poolSize":4,...,"warmTarget":4,"warmMax":4}`.

`Fsion.Tests.AdaptivePoolTests` (6 facts; three unit facts in `AdaptivePoolUnitTests` and three
black-box facts in `AdaptivePoolBlackBoxTests`):

- `burst contention scales adaptive target within max and later claims stay warm` exercises the
  unit-level claim/replenish state machine with `IdleDecayMs = 0`.
- `idle decay returns adaptive target and warm count to min depth` exercises the unit-level
  cooldown (`IdleDecayMs = 150`) and verifies no alive disposed sessions remain.
- `warm policy caps env overrides within configured pool size` verifies `WarmPoolPolicy.resolve`
  clamps both depth overrides to the configured maximum, honors `0`/configured-0 disables, and
  keeps the default decay.
- `burst contention scales warm target and a subsequent burst has no cold claims` drives a real
  `fsion`/`fsiond` pair over IPC with `FSION_MAX_WARM_DEPTH=2` and `FSION_WARM_DECAY_MS=0`,
  checks `warmTarget` rises `1 -> 2` within `warmMax`, and verifies the following two-script
  burst does not add cold claims.
- `idle decay returns warm target count and script assemblies to baseline` uses
  `FSION_WARM_DECAY_MS=800` after `warmup`, observes `warmTarget` `4 -> 1`, `PoolWarm = 1`,
  `AliveDisposedSessions = 0`, `ScriptAssemblies <= 1`, and `warmMax` remaining 4.
- `explicit FSION_WARM_DEPTH pins fixed depth and zero disables warm pooling` sets
  `FSION_WARM_DEPTH=2`, `FSION_MAX_WARM_DEPTH=4`, `FSION_WARM_DECAY_MS=0` (decay disabled),
  requires `warmTarget == warmMax == 2` after its burst with no idle window waited, and nests
  both the `FSION_WARM_DEPTH=0` cold-pool case and a clamp case (`FSION_WARM_DEPTH=9` with
  `--pool-size 2` reports `poolSize == warmTarget == warmMax == 2`).

The full gate legs in section 6 re-run the complete product suites (including these facts and
the Zig `protocol.zig` tests) on both TFMs.

## 3. Hot-path zero-allocation polish

`RunTextWriter.fs` owns one `DiagnosticNormalizer` (`StdinFs0078` or
`WindowsPath(sourcePath, fileName)`) applied line-by-line over `ReadOnlySpan<char>` chunks only
when a line changes. The `WindowsPath` case applies `normalizeStdinLine` after path rewriting so
the old stdin FS0078 behavior is preserved unconditionally; `normalizeDiagnosticLine` builds its
result with `String.Concat` over spans. `SafeContainsFrom` skips chunks before `startIndex` and
`indexOfInBuilderFrom` uses a pooled-carry chunk scan (no per-call KMP `int[]` allocation);
`SafeTextBeforeMarker` / `TruncateBeforeMarker` / `SafeTextBeforeMarker` keep exit-marker handling
to one output materialization. `NormalizeBuffered` keeps only the `builder.Length = 0` early exit
before the lazy-builder `mapLines` pass. `FsiEvaluator.fs` reuses the same normalizer for buffered
and streamed diagnostics, checks interaction whitespace and `#if` headers with spans, and scans
only newly appended stderr for compiler errors; `SessionHost.fs` returns `exitOutcome` directly
from the evaluation branch when `capturedExit` is `Some` instead of materializing placeholder
empty outputs. `ParityTests`, `StreamingTests`, and `StateGuardTests` stayed green with
byte-identical plain/JSON/streamed diagnostics and output.

`GlobalHooks.fs` replaces the dynamic per-site `HookSite` closure/dictionary layout with one
fixed 13-entry `HookSlot[]` table (name, field, target, event, event target) and a privately
constructed `HookSnapshot` whose `uint16 Active` mask is computed by its `Create` factory from
non-empty slots; snapshot/add/remove/diff paths use direct indices, `slotOfName` returns a `-1`
sentinel without allocating an option, and `handlersOf/ofEntries` use the integer slot index.
Multiset duplicate handling, ALC/MVID ownership, named-session `SavedHandlers` reattachment,
drift detection, and `reactor.qnt` hook ownership semantics are unchanged; `IsolationTests`,
`StateGuardTests`, `FormalTraceReplayTests`, and `ParityTests` pass.

## 4. Formal verification

Command (Quint 0.35.0, TLC 2026.12.18, Temurin 25.0.5.1):

```powershell
$env:QUINT_BIN = 'Q:\.tools\.npm-global\node_modules\@informalsystems\quint\dist\src\cli.js'
dotnet fsi build.fsx -- formal
```

Result: **FORMAL: PASS**, `11 steps, 0 failed` in **19m 55s**.

| Step | Result |
|---|---|
| toolchain | PASS (Quint 0.35.0, OpenJDK 25, 1.32 s) |
| reactor: typecheck | PASS (3.68 s) |
| reactor: TLC | PASS, safety holds, **143,670,442 generated / 20,115,285 distinct states, depth 48** (325.49 s), including `adaptiveBounds` (`MIN_WARM <= warmTarget <= MAX_WARM`, `warm <= warmTarget`) |
| reactor: observations | PASS, **13 reachability witnesses** (87.12 s), including `adaptive-bump` (`observeAdaptiveBump`: target `MAX_WARM` with `ensureState == 0`) and `adaptive-decay` (`observeAdaptiveDecay`: `ensureState == 2`, target `MIN_WARM`, `warm <= MIN_WARM`) |
| reactor: mutations | PASS, **11 counterexamples** (308.54 s), including `adaptive-bound` (`bumpedWarmTarget` `+2` mutant violates `adaptiveBounds`) and `decay-trim` (`decayWarmTarget` skipping warm trimming leaves `warm > warmTarget`, violating `adaptiveBounds`) |
| endpoint: typecheck | PASS (2.98 s) |
| endpoint: TLC | PASS, 2,810,145 generated / 1,891,959 distinct, depth 46 (30.69 s) |
| endpoint: observations | PASS, **32 witnesses** (124.57 s) |
| endpoint: mutations | PASS, **22 counterexamples** (78.86 s) |
| conformance | PASS (224.76 s), `FormalTraceReplayTests` against generated traces on **net10.0 and net11.0** (including the real adaptive `SessionPool` bump/decay replay) |
| hygiene | PASS, no Apalache state in the repository (0.00 s) |

All 13 reactor traces in `specs/quint/traces/` were regenerated by this run (13 files,
`#meta.source` normalized to `specs/quint/reactor.qnt`); endpoint traces stayed unchanged. The
`fifo-queue` witness keeps its seed `31` / max-steps `50` bound; `adaptive-bump` and
`adaptive-decay` keep seed `3`/30 and seed `1`/40 respectively.

## 5. Honest 2026 v0.3.0 benchmark evidence

Provenance: these measurements were collected on the Phase-1 Goal 0015 build (commit
`e1f54d0`, 2026-12-18) with the command below and salt `b0521a2a`. The review follow-up edits
changed v7 status-frame gating, warm-policy clamping/parsing, tests, docs, and refactors; the
30-round benchmark was not re-collected after those edits, and the raw data in
`docs/evidence/0015-benchmark-results.json` are the unmodified Phase-1 run.

Environment recorded by the harness:

- Host: `windows-amd64`, platform `Windows-11-10.0.26300-SP0`, processor
  `AMD64 Family 25 Model 1 Stepping 1, AuthenticAMD` (AMD EPYC 7763 64-Core)
- `.NET SDK` 11.0.101 (runtimes 10.0.16 / 11.0.1); fsion TFM `net10.0`; fsion client **144,896
  bytes**; fsiond `src/fsiond/bin/Release/net10.0/fsiond.exe`
- `bun` 1.4.5, `node` v26.15.0, Python 3.12.10, `pwsh` 7.7.1, `powershell` 5.1.26100.10229
- Harness salt **`b0521a2a`**; started `2026-12-18T01:17:54+08:00`; **30 measured rounds + 3
  discarded warmups** per workload; workloads `hello`, `typical`, `diverse`; `--phase-samples 12`
- Command:
  `python bench/run-bench.py --phase-samples 12 --report docs/evidence/0015-benchmark-report.md --results docs/evidence/0015-benchmark-results.json`

Parity: all 30 measured rounds × 3 workloads (90 round-workloads × 7 runners = 630 timed
invocations) produced byte-identical stdout with exit code 0 across `fsion`, `dotnet-fsi`, `bun`,
`node`, `python`, `pwsh`, and `powershell`; all 12 `batch` items and all 12 adaptive-burst scripts
also matched expected stdout byte-for-byte. Skipped runners: none.

Medians / p95s in milliseconds (`n = 30` per workload runner; full means/stdevs/maxima and
per-round hashes are in `docs/evidence/0015-benchmark-results.json`):

| Workload | Runner | Median | p95 | Min | Max |
|---|---|---:|---:|---:|---:|
| `hello` | fsion | 43.4 | 521.1 | 30.8 | 577.1 |
| `hello` | dotnet-fsi | 1856.7 | 4314.9 | 1675.7 | 5597.3 |
| `hello` | bun | 61.9 | 95.1 | 52.6 | 135.8 |
| `hello` | node | 97.7 | 168.3 | 83.9 | 339.1 |
| `hello` | python | 70.4 | 215.3 | 59.2 | 288.3 |
| `hello` | pwsh | 493.8 | 969.0 | 436.5 | 2647.1 |
| `hello` | powershell | 371.8 | 783.2 | 317.0 | 1419.5 |
| `typical` | fsion | 57.3 | 93.2 | 45.2 | 141.5 |
| `typical` | dotnet-fsi | 2014.7 | 4368.9 | 1789.9 | 5281.9 |
| `typical` | bun | 62.0 | 129.4 | 52.5 | 139.9 |
| `typical` | node | 95.2 | 185.0 | 83.6 | 190.3 |
| `typical` | python | 110.8 | 411.7 | 95.5 | 417.4 |
| `typical` | pwsh | 614.0 | 1470.7 | 554.3 | 1798.2 |
| `typical` | powershell | 572.1 | 1336.6 | 510.7 | 1852.3 |
| `diverse` | fsion | 43.1 | 81.2 | 30.8 | 87.7 |
| `diverse` | dotnet-fsi | 2006.5 | 4545.6 | 1695.9 | 5617.5 |
| `diverse` | bun | 59.2 | 115.1 | 52.8 | 115.3 |
| `diverse` | node | 97.2 | 166.9 | 82.6 | 206.0 |
| `diverse` | python | 73.0 | 185.3 | 58.1 | 217.6 |
| `diverse` | pwsh | 507.5 | 1023.1 | 446.4 | 1174.5 |
| `diverse` | powershell | 363.9 | 639.9 | 319.2 | 943.8 |

This run was noisy on a shared/virtualized host (for example `hello` fsion mean 112.6 ms with
stdev 167.0 ms and **four periodic outliers at rounds 7, 14, 21, and 28: 577.1, 506.0, 502.4,
and 521.1 ms**; dotnet-fsi `hello` mean 2231.7 ms with p95 4314.9 ms). The every-7-rounds pattern
is pre-existing behavior, not a Goal 0015 regression. Medians are reported above; no outliers
were dropped. `fsion` speedups over `dotnet fsi`:
`hello` **42.8x**, `typical` **35.2x**, `diverse` **46.5x**; `fsion`/`bun` median ratios were
0.70x, 0.92x, and 0.73x. Overall AC-07 verdict: **PASS** (`typical` 35.2x >= 20x, 0.924x bun
<= 1.00x). Goal 0006 thresholds: `hello FSI speedup` 42.8x vs `>= 50x` **FAIL** and `typical FSI
speedup` 35.2x vs `>= 40x` **FAIL** (honestly recorded, not tuned); all latency, burst, and leak
thresholds passed (`typical` 57.3 ms < 84.9 ms, `diverse` 43.1 ms < 75.6 ms, burst/typical ratio
1.099 <= 1.25, burst max 85.1 ms < 750 ms, alive disposed 0).

### Warm 12-script zero-gap burst

Daemon warmed with `--pool-size 12` (`poolTarget=12`, `poolWarm=12`, `coldClaims=0` before and
after; `executed 99 -> 111`, `AliveDisposedSessions=0`):

| Runner | Median | p95 | Max | Individual ms |
|---|---:|---:|---:|---|
| fsion | 62.9 | 85.1 | 85.1 | 56.0, 63.0, 85.1, 49.2, 62.9, 77.0, 66.2, 58.7, 66.8, 77.5, 49.4, 60.9 |
| bun | 64.7 | 77.9 | 77.9 | 57.6, 57.4, 61.5, 77.9, 62.7, 67.3, 68.5, 64.8, 64.6, 62.1, 68.7, 69.8 |
| pwsh | 608.2 | 774.6 | 774.6 | 628.3, 617.2, 673.9, 621.0, 580.1, 599.2, 594.8, 585.0, 585.6, 774.6, 676.5, 593.4 |
| powershell | 580.2 | 683.5 | 683.5 | 631.7, 642.6, 550.1, 510.5, 553.3, 579.6, 561.9, 629.2, 683.5, 661.9, 580.8, 522.0 |

### Adaptive-pool 12-script burst

Daemon started on a separate endpoint with `--pool-size 12` and **no warmup**, reaching
`poolWarm >= 1` before the burst; 12 fresh `typical` scripts ran sequentially with zero gap:

- `poolTarget` **1 -> 12**, `poolWarm` **1 -> 12**, `coldClaims` **0 -> 11**, `executed`
  **0 -> 12**, `scriptAssemblies` **1 -> 12**, `aliveDisposedSessions` 0
- managed heap **45,407,816 -> 387,833,904 bytes** at the post-burst reading (12 warm sessions
  retained; this run used `--pool-size 12` rather than the default maximum of 4)
- item timings: `202.9, 796.5, 753.7, 867.4, 878.8, 751.8, 718.2, 844.0, 719.0, 634.4, 561.9,
  483.6` ms; median **735.4 ms**, p95/max **878.8 ms**

Honest caveat: scaling the target during sequential cold misses does not eliminate the FCS
creation cost of that first burst when the daemon starts at baseline and no warm pool exists;
the warm-pool burst above starts from a full pool and stays at 62.9 ms. This benchmark measured
only the first adaptive burst from baseline; it did **not** measure a second adaptive burst or
the default 30 s idle decay. Those behaviors are covered separately by the black-box
`AdaptivePoolTests`: a subsequent two-script burst at `FSION_MAX_WARM_DEPTH=2` adds no cold
claims, and `FSION_WARM_DECAY_MS=800` returns `warmTarget` from 4 to 1 with `PoolWarm = 1` and
`ScriptAssemblies <= 1`. The default 30 s cooldown is a policy setting, not a measured value in
this benchmark run.

### Batch mode

One `fsion batch` process carried 12 fresh `typical` NDJSON items; CLI rows are 12 separate
process invocations of the same generated scripts. The fsion pool was warmed before each fsion
path so both rows start from the same full warm pool (a first harness attempt without that reset
measured the post-batch refill cost and was discarded as an ordering artifact):

| Path | Total ms | Mean / item (wall) ms | Median / run ms | p95 / run ms | Items |
|---|---:|---:|---:|---:|---:|
| fsion batch (one process) | 416.4 | 34.7 | — | — | 12 |
| fsion CLI (separate processes) | 709.8 | 59.1 | 55.0 | 81.2 | 12 |
| dotnet fsi CLI (separate processes) | 21,976.1 | 1,831.3 | 1,810.1 | 2,019.0 | 12 |

All 12 batch items exited 0 with byte-identical stdout and matching item ids; `batch` is a
buffered NDJSON lane, not live streaming. The fsion batch row's `Mean / item (wall)` is
whole-process total divided by 12, not a median (the report column is labeled accordingly);
CLI median/p95 columns are per separate process run. Caveat: `dotnet fsi` pays ~1.8 s per process, so its
21.98 s total is dominated by startup; `fsion batch` is **52.8x** faster in total than 12
`dotnet fsi` processes and **1.7x** faster in total than 12 separate warm `fsion` CLI processes
(its mean wall per item is 34.7 ms vs 59.1 ms mean per CLI run, whose median is 55.0 ms).

### Typical phase probe

Separate 12 spaced runs with daemon logging (`--phase-samples 12`, not part of aggregates):
median wall **79.1 ms**, client + IPC **22.4 ms**, daemon gate/release **4.8 ms**, FCS
compile + execution **52.2 ms**. Caveat: client + IPC is a residual estimate, and FCS timing
includes evaluation bookkeeping.

### Skill verification

`skills/fsion/SKILL.md` flags and examples were exercised against the built `net10.0` client
with an isolated endpoint:

- `fsion --version` (source `VERSION_STR` remains `0.2.0`; version bump/release cut is out of
  scope), `fsion -e 'printfn "%d" (1 + 1)'` -> `2`
- `fsion script.fsx` and `fsion --check script.fsx` exit 0; `fsion --check -e 'let x = 1 + 1'`
  exit 0
- `fsion --check --json -e 'let x: int = "bad"'` exit 1 with `FS0001` diagnostics in JSON
- `fsion --session explore -e 'let items = [1; 2; 3]'`, then
  `fsion --session explore -e 'printfn "%d" (List.sum items)'` -> `6`, then `--reset`
- NDJSON `fsion batch` returned two result documents (`hello`, `42`) including an item with
  `"replayable": false`; `fsion batch --no-retry` returned the expected result
- `fsion daemon status --json` reported all prior fields plus `warmTarget`/`warmMax`;
  `fsion daemon doctor --json` reported paths/runtime; `fsion daemon stop` stopped only the
  isolated endpoint

## 6. Gate legs

- `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`: **GATE PASS**
  (8/8): build 18.41 s; Zig client 4.12 s (144,896 bytes, including 2 passing `protocol.zig`
  Zig tests); product tests **253 passed / 0 failed** (17 m 22 s); harness tests **162 passed /
  0 failed** (46 s); line endings 217 tracked and 219 non-ignored files clean; lockfile hygiene
  clean; LOC guard **95 source files <= 1000**; secret scan clean (219 staged files).
- `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`: **GATE PASS**
  (8/8): build 18.28 s; Zig client 3.91 s (144,896 bytes, including 2 passing `protocol.zig`
  Zig tests); product tests **253 passed / 0 failed** (17 m 21 s); harness tests **162 passed /
  0 failed** (49 s); line endings 217 tracked and 219 non-ignored files clean; lockfile hygiene
  clean; LOC guard **95 source files <= 1000**; secret scan clean (219 staged files).

## 7. Hygiene and commit

- `git ls-files --eol` and `git ls-files -co --exclude-standard` were checked after the final
  edits: every entry is `i/lf` or `i/none`, and non-ignored text files contain no CR bytes
  (matching the gate `line-endings` result).
- LOC guard: 95 hand-written source files `<= 1000` LOC; largest touched files are
  `tests/Fsion.Tests/FormalTraceReplayTests.fs` (998), `specs/quint/reactor.qnt` (917),
  `bench/bench_modes.py` (681), and `bench/run-bench.py` (618), with no compressed formatting or
  `;`-chaining in the benchmark scripts.
- `git status --short` is clean after committing on `feat/goal-0015-adaptive-pool-bench-skill`.
- No tag, push, or PR created; historical `0005` (and all other pre-existing) evidence is
  untouched; new evidence is additive under `docs/evidence/0015-*`.
