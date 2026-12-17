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
| Adaptive pool runtime | `src/Fsion.Protocol/Protocol.fs` (`FSION_WARM_DEPTH`, `FSION_MAX_WARM_DEPTH`, `FSION_WARM_DECAY_MS`, additive `StatusInfo.WarmTarget`/`WarmMax`), `src/fsiond/SessionPool.fs` (`WarmPoolPolicy`, bounded target, idle decay), `src/fsiond/SessionHost.fs`, `src/fsiond/Server.fs` |
| Zig status codec | `src/fsion-client/protocol.zig` (optional trailing `warm_target`/`warm_max` with `poolSize` fallback), `daemon.zig` plain status line, `json.zig` JSON keys |
| Hot-path polish | `src/fsiond/RunTextWriter.fs` (`DiagnosticNormalizer`, span scans, marker truncation), `src/fsiond/FsiEvaluator.fs` (span whitespace/`#if` checks, normalizer reuse, no redundant output materialization), `src/fsiond/SessionHost.fs` (captured-exit one-materialization output), `src/fsiond/GlobalHooks.fs` (fixed 13-slot flat `HookSnapshot` + `uint16 Active` bitmask) |
| Formal model | `specs/quint/reactor.qnt` (`MIN_WARM=1`, `MAX_WARM=2`, `warmTarget`, `bumpedWarmTarget`, `ensureRaiseTarget`, `decayWarmTarget`, `adaptiveBounds`, `observeAdaptiveBump`, `observeAdaptiveDecay`), `.harness/Formal.fs` (13 reactor witnesses, 10 reactor mutants), `specs/quint/traces/*.itf.json` (13 regenerated reactor traces including `adaptive-bump` and `adaptive-decay`), `tests/Fsion.Tests/FormalTraceReplayTests.fs` |
| Tests | `tests/Fsion.Tests/AdaptivePoolTests.fs` (5 facts), `fsproj` include; existing `IsolationTests`, `ParityTests`, `StreamingTests`, `StateGuardTests`, `FormalTraceReplayTests` |
| Benchmarks | `bench/run-bench.py` (Protocol v8 metrics, adaptive 12-script burst, batch mode, warm-pool reset before batch comparisons), `docs/evidence/0015-benchmark-report.md`, `docs/evidence/0015-benchmark-results.json` |
| Skill and docs | `skills/fsion/SKILL.md`, `README.md`, `docs/runtime-invariants.md`, `docs/goals/README.md` |

Largest touched hand-written files: `bench/run-bench.py` 1000 lines, `specs/quint/reactor.qnt`
918, `tests/Fsion.Tests/FormalTraceReplayTests.fs` 891, `src/fsiond/FsiEvaluator.fs` 794,
`src/fsiond/SessionHost.fs` 758, `src/fsiond/SessionPool.fs` 755, `src/fsiond/Server.fs` 732,
`src/fsion-client/daemon.zig` 730, `src/fsion-client/json.zig` 686, `src/Fsion.Protocol/Protocol.fs`
664, `src/fsiond/GlobalHooks.fs` 660, `.harness/Formal.fs` 557, `src/fsiond/RunTextWriter.fs` 497,
`tests/Fsion.Tests/AdaptivePoolTests.fs` 281, `src/fsion-client/protocol.zig` 269 — all
`<= 1000` LOC (gate `loc-guard`).

## 2. Bounded adaptive SessionPool and status extension

Policy: `--pool-size` / `FSION_POOL_SIZE` is the configured upper bound (default 4; `0` disables
warm sessions). Without a pin, `minWarmDepth = 1`, `maxWarmDepth` defaults to the configured
maximum (or `FSION_MAX_WARM_DEPTH`), the target starts at `1`, a pool miss records demand time and
raises the target `+1` up to `maxWarmDepth` (waking the replenisher), and `EnsureWarm` raises the
target to `maxWarmDepth` before waiting. `FSION_WARM_DEPTH` pins `min == max == target` (including
`0`); `FSION_WARM_DECAY_MS` sets the idle cooldown (default 30000 ms, `0` disables decay). After
the cooldown with no claimants, warmup waiters, replenisher, publication, or creation gate,
`decayWarmTarget` returns the target to `minWarmDepth` and drains excess warm sessions per slot
through the existing discard/cleaner/collectible unload path.

`StatusInfo` appends optional trailing `WarmTarget`/`WarmMax` after `GenerationId`; the Zig client
accepts the extension or falls back to `poolSize`, and `daemon status --json` adds `warmTarget` and
`warmMax` without removing any field. Example from the built net10.0 client during skill smoke:
`{"running":true,...,"poolSize":4,...,"warmTarget":4,"warmMax":4}`.

`Fsion.Tests.AdaptivePoolTests` (5 facts):

- `unit burst bumps target to max and decays back to min after idle cooldown` exercises the
  unit-level claim/replenish/decay state machine with a short cooldown.
- `burst contention scales warm target within max and subsequent burst hits warm pool` drives a
  real `fsion`/`fsiond` pair over IPC with `FSION_MAX_WARM_DEPTH=2`, checks `warmTarget` rises
  `1 -> 2` within `warmMax`, and verifies the following sustained burst does not add cold claims.
- `idle decay returns warm target and warm sessions to baseline` observes status `warmTarget`
  returning `4 -> 1`, warm count returning to baseline, and script assemblies unloading.
- `explicit FSION_WARM_DEPTH pins fixed depth through contention and decay` requires
  `warmTarget == warmMax == 2` after a burst and after the idle window.
- `FSION_WARM_DEPTH=0 disables warm pooling and status reports zero target/max` requires
  `warmTarget == 0` and `warmMax == 0` with no warm sessions retained.

Focused run before the gate: `AdaptivePoolTests` passed 5/5 on `net11.0`; the full gate legs
below re-run the complete product suites on both TFMs.

## 3. Hot-path zero-allocation polish

`RunTextWriter.fs` now owns one `DiagnosticNormalizer` (`StdinFs0078` or
`WindowsPath(sourcePath, fileName)`) applied line-by-line over `ReadOnlySpan<char>` chunks only
when a line changes, with `SafeContainsFrom` scanning appended chunks, `SafeTextBeforeMarker` /
`TruncateBeforeMarker` / `SafeTextBeforeMarker` for single-materialization exit-marker handling,
and span-based `indexOfInBuilderFrom` (KMP) for the marker. `FsiEvaluator.fs` reuses the same
normalizer for buffered and streamed diagnostics, checks interaction whitespace and `#if` headers
with spans, and scans only newly appended stderr for compiler errors; `SessionHost.fs` skips
Stdout/Stderr materialization when a captured exit marker already provides the terminal text.
`ParityTests`, `StreamingTests`, and `StateGuardTests` (50 focused tests on `net11.0` before the
gate) stayed green with byte-identical plain/JSON/streamed diagnostics and output.

`GlobalHooks.fs` replaces the dynamic per-site `HookSite` closure/dictionary layout with a fixed
13-slot flat `HookSnapshot` (`Slots: Delegate[][]`, compile-time slot constants) and a `uint16`
active-slot bitmask; snapshot/add/remove/diff paths use direct indices and `handlersOf/ofEntries`
helpers with no name lookup. Multiset duplicate handling, ALC/MVID ownership, named-session
`SavedHandlers` reattachment, drift detection, and `reactor.qnt` hook ownership semantics are
unchanged; `IsolationTests`, `StateGuardTests`, `FormalTraceReplayTests`, and `ParityTests` pass.

## 4. Formal verification

Command (Quint 0.35.0, TLC 2026.12.16, Temurin 25.0.5.1):

```powershell
$env:QUINT_BIN = 'Q:\.tools\.npm-global\node_modules\@informalsystems\quint\dist\src\cli.js'
dotnet fsi build.fsx -- formal
```

Result: **FORMAL: PASS**, `11 steps, 0 failed` in **21m 49s**.

| Step | Result |
|---|---|
| toolchain | PASS (Quint 0.35.0, OpenJDK 25) |
| reactor: typecheck | PASS |
| reactor: TLC | PASS, safety holds, **143,670,442 generated / 20,115,285 distinct states, depth 48** (342.20 s), including `adaptiveBounds` (`MIN_WARM <= warmTarget <= MAX_WARM`, `warm <= warmTarget`) |
| reactor: observations | PASS, **13 reachability witnesses** (108.27 s), including `adaptive-bump` (`observeAdaptiveBump`: target `MAX_WARM` with `ensureState == 0`) and `adaptive-decay` (`observeAdaptiveDecay`: `ensureState == 2`, target `MIN_WARM`, `warm <= MIN_WARM`) |
| reactor: mutations | PASS, **10 counterexamples** (341.63 s), including `adaptive-bound` (`bumpedWarmTarget` `+2` mutant violates `adaptiveBounds`) |
| endpoint: typecheck | PASS |
| endpoint: TLC | PASS, 2,810,145 generated / 1,891,959 distinct, depth 46 (31.10 s) |
| endpoint: observations | PASS, **32 witnesses** (147.02 s) |
| endpoint: mutations | PASS, **22 counterexamples** (98.28 s) |
| conformance | PASS (226.06 s), `FormalTraceReplayTests` against generated traces on **net10.0 and net11.0** |
| hygiene | PASS, no Apalache state in the repository |

The first formal attempt after adding adaptive transitions failed only `observeFifoQueue` at
`--max-steps=30` (the simulator exhausted 20,000 samples before reaching a two-waiter FIFO queue;
22.2 s). Raising that witness bound to `50` steps (seed `31`) made all 13 reactor witnesses pass;
`fifo-queue.itf.json` and the other reactor traces were regenerated and copied into
`specs/quint/traces/` (13 files, `#meta.source` normalized to `specs/quint/reactor.qnt`). Endpoint
traces stayed unchanged.

## 5. Honest 2026 v0.3.0 benchmark evidence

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
stdev 167.0 ms and one 563 ms outlier; dotnet-fsi `hello` mean 2231.7 ms with p95 4314.9 ms).
Medians are reported above; no outliers were dropped. `fsion` speedups over `dotnet fsi`:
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
  retained; idle decay returns them to baseline after the 30 s cooldown)
- item timings: `202.9, 796.5, 753.7, 867.4, 878.8, 751.8, 718.2, 844.0, 719.0, 634.4, 561.9,
  483.6` ms; median **735.4 ms**, p95/max **878.8 ms**

Honest caveat: scaling the target during sequential cold misses does not eliminate the FCS
creation cost of that first burst when the daemon starts at baseline and no warm pool exists;
subsequent bursts (and the warm-pool burst above) hit the scaled pool with zero cold claims.

### Batch mode

One `fsion batch` process carried 12 fresh `typical` NDJSON items; CLI rows are 12 separate
process invocations of the same generated scripts. The fsion pool was warmed before each fsion
path so both rows start from the same full warm pool (a first harness attempt without that reset
measured the post-batch refill cost and was discarded as an ordering artifact):

| Path | Total ms | Median / item ms | p95 / item ms | Items |
|---|---:|---:|---:|---:|
| fsion batch (one process) | 416.4 | 34.7 | — | 12 |
| fsion CLI (separate processes) | 709.8 | 55.0 | 81.2 | 12 |
| dotnet fsi CLI (separate processes) | 21,976.1 | 1,810.1 | 2,019.0 | 12 |

All 12 batch items exited 0 with byte-identical stdout and matching item ids; `batch` is a
buffered NDJSON lane, not live streaming. Caveat: `dotnet fsi` pays ~1.8 s per process, so its
21.98 s total is dominated by startup; `fsion batch` is **52.8x** faster in total than 12
`dotnet fsi` processes and **1.7x** faster in total than 12 separate warm `fsion` CLI processes
(its per-item median is 34.7 ms vs 55.0 ms).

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
  (8/8) on retry: build 4.43 s; Zig client 7.72 s (144,896 bytes); product tests **250 passed /
  0 failed** (18 m 19 s); harness tests **162 passed / 0 failed** (57 s); line endings 209 tracked
  and 217 non-ignored files clean; lockfile hygiene clean; LOC guard **93 source files
  <= 1000**; secret scan clean (217 staged files). The first net10.0 gate attempt failed only
  `HardeningTests.runtimeconfig enables ConserveMemory and idle working set trims on Windows`
  (`WorkingSet64 before=44 MB -> after=70 MB`), an environmental memory-trim flake; the focused
  runtimeconfig tests passed 3/3 in 14 s and the full retry passed 250/250.
- `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`: **GATE PASS**
  (8/8): build 20.88 s; Zig client 2.78 s (144,896 bytes); product tests **250 passed /
  0 failed** (16 m 31 s); harness tests **162 passed / 0 failed** (41 s); line endings 209
  tracked and 217 non-ignored files clean; lockfile hygiene clean; LOC guard **93 source files
  <= 1000**; secret scan clean (217 staged files).

## 7. Hygiene and commit

- `git ls-files --eol` and `git ls-files -co --exclude-standard` were checked after the final
  edits: every entry is `i/lf` or `i/none`, and non-ignored text files contain no CR bytes
  (matching the gate `line-endings` result).
- LOC guard: 93 hand-written source files `<= 1000` LOC, including `bench/run-bench.py` at
  exactly 1000 and `specs/quint/reactor.qnt` at 918.
- `git status --short` is clean after committing on `feat/goal-0015-adaptive-pool-bench-skill`.
- No tag, push, or PR created; historical `0005` (and all other pre-existing) evidence is
  untouched; new evidence is additive under `docs/evidence/0015-*`.
