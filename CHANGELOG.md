# Changelog

All notable changes to **fsion** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed
- **Benchmark harness ported to F# + BenchmarkDotNet**: `bench/run-bench.py`, `bench_modes.py`, and `workloads.py` are replaced by `dotnet fsi bench/run-bench.fsx` (`Workloads`, `Measure`, `Latency`, `Modes`, `Report.fsx`). BenchmarkDotNet (`RunStrategy.Monitoring`, one fresh script per iteration with byte-exact stdout verification) drives the per-runner latency matrix and statistics; Argu parses flags; daemon metrics use the `#load`ed `Fsion.Protocol` sources. Cases now run sequentially per `(workload, runner)` instead of interleaved rounds, and results move to `schema: 3`.
- **No Python anywhere**: `ProcTests` use shell children instead of `python`, `version-bump.yml` calls the new `dotnet fsi build.fsx -- bump-version patch|minor|major`, and the gate adds `bench-typecheck` and `no-python` checks.

## [0.3.0] - 2026-12-18

### Added
- **Zero-friction distribution & installers**: verified `scripts/install.sh` (Linux/macOS) and `scripts/install.ps1` (Windows) with SHA-256 verification against `SHA256SUMS.txt`, `mise` installation (`mise use -g github:wxxb789/fsion`), the composite `.github/actions/setup-fsion` GitHub Action, `win-arm64` and `linux-arm64` release bundles, and an isolated real-archive packaging smoke test from a fresh temporary directory outside the repository without `FSIOND_PATH` or repository path dependencies.
- **`dotnet fsi` CLI drop-in and `--check`**: drop-in flags (`-d:`/`--define:` repeatable conditional defines applied to execution and `--check` and restored afterwards, `--exec`, `--quiet`, `--nologo`, and `--` script-argument pass-through), `fsion --check [--json]` FCS typecheck-only lane with no execution and compiler diagnostics, and lightweight `daemon status --json` / `daemon doctor [--json]` introspection that never triggers `SessionHost.Metrics()`, pool refill, or forced GC.
- **Protocol v8 live output streaming**: default plain `stdout`/`stderr` streaming with `StdoutChunk`/`StderrChunk` frames, `ArrayPool<byte>` frame buffers, byte-budget progress-based drain backpressure, and lazy stdin forwarding (`PullStdinStream` allocated only on the first actual read); `--json` and `batch` remain buffered.
- **Batch outcome safety**: opt-in non-replayable items via `"replayable": false` or `batch --no-retry`, reporting `outcomeUnknown` instead of silently replaying after post-dispatch transport loss; incremental linear NDJSON scanning in `StdinLineReader` and rejection of unknown flags/item keys.
- **Transitive prelude graph hashing and runtime guards**: `#load`/`#I` dependency graph hashing parsed through the `FSharp.Compiler.Service` AST for automatic warm-pool and NuGet-cache refresh on transitive edits; startup FCS reflection canary in `RuntimeGuards`; Native Assets NuGet cache tests on Windows, Linux, and macOS.
- **Bounded adaptive `SessionPool` and formal verification**: adaptive warm-depth scaling on misses with idle decay (`FSION_WARM_DEPTH` pin, `FSION_MAX_WARM_DEPTH` cap, `FSION_WARM_DECAY_MS` cooldown, all clamped to `--pool-size`), additive v8+ `warmTarget`/`warmMax` status fields in `daemon status --json` and plain status, updated `specs/quint/reactor.qnt` (TLC 20.1M distinct states, 13 witnesses, 11 mutants, real adaptive `SessionPool` conformance replay) and `specs/quint/endpoint.qnt` (32 witnesses, 22 mutants).
- **Agent Skill and 2026 benchmark suite**: installable `skills/fsion/SKILL.md`, benchmark harness extensions in `bench/bench_modes.py`, and the 2026 v0.3.0 evidence in `docs/evidence/0015-evidence.md`, `docs/evidence/0015-benchmark-report.md`, and `docs/evidence/0015-benchmark-results.json`.

### Changed
- **POSIX daemon discovery and runtime roll-forward**: symlinked `fsion` resolves its real executable path (`/proc/self/exe` on Linux, `realpath(3)` on macOS) to locate the sibling `fsiond`, and `fsiond` declares `<RollForward>Major</RollForward>`.
- **Hot-path zero-allocation polish**: single-pass span-based diagnostics and output handling in `FsiEvaluator`/`RunTextWriter` with single output materialization, and a fixed 13-slot flat `HookSlot[]` + `uint16` active bitmask in `GlobalHooks`.
- **Documentation**: updated `README.md` for v0.3.0 positioning, install quick start (`mise`, `install.sh`, `install.ps1`, `setup-fsion`), honest 2026 benchmark table, CLI/adaptive-pool/Agent Skill pointers, and boundary notes; install version pins remain `0.2.0` until the `v0.3.0` release assets exist.

## [0.2.0] - 2026-12-13

### Added
- **Unified F# build & verification harness (`.harness/`)**: replaced `eng/*.ps1` with a thin `build.fsx` entrypoint backed by testable `.harness/` modules (`Proc`, `Host`, `Client`, `Test`, `LineEndings`, `LockfileHygiene`, `Secrets`, `Gate`, `Formal`, `Package`, `Cli`) and `tests/Fsion.Harness.Tests` (including real-YAML CI-parity and SHA-pinning proofs).
- **Formal verification with Quint + TLC**:
  - Goal `0011` (`specs/quint/reactor.qnt`): exhaustive TLC safety verification (15.7M distinct states, depth 45, 0 violations) of `GlobalHooks`, `ProcessStateGate`, `SessionPool`, timeout budget, and named-session ownership, plus 11 reachability traces, 9 mutation witnesses, and `Category=Formal` ITF conformance replay.
  - Goal `0012` (`specs/quint/endpoint.qnt`): exhaustive TLC safety verification (1.89M distinct states, depth 46, 0 violations) of cold-start lease/probe, endpoint ownership, retirement/draining, stdin multiplexing, named-session generation tombstones, and batch retry boundaries, plus 29 reachability traces, 19 mutation witnesses, and production conformance replay.
  - Standalone `.github/workflows/formal.yml` (manual `workflow_dispatch` + reusable `workflow_call`) wired into `.github/workflows/release.yml` as a release gate.
- **Release & CI automation**: added `.github/workflows/release.yml`, `.github/workflows/version-bump.yml`, SHA-pinned actions, gitleaks secret scanning, lockfile/feed hygiene checks, and MIT `LICENSE`.

### Changed
- **Reactor module deepening & Seams A–D hardening**:
  - Deepened `SessionHost` into cohesive runtime modules (`FsiEvaluator`, `SessionLifecycle`, `SessionPool`, `ProcessStateGate`, `RuntimeGuards`, `GlobalHooks`, `HandleTracker`, `Log`).
  - **Seam A**: compiler-exact lexing, typecheck-only diagnostics, and log isolation.
  - **Seam B**: `AssemblyLoadContext`-scoped `GlobalHooks`, taint-and-retire isolation, private runtime state, and strict `--no-daemon` isolation.
  - **Seam C**: cross-language TTL, protocol, and BOM parity plus pre-claim working-directory validation.
  - **Seam D**: transport ownership, multiplexed batch IPC, POSIX autostart locking, and pre-admission cancellation cleanup on daemon retirement (`Server.handleConnection` closes pending requests without spurious exit-1 frames).
- **Documentation & agent hygiene**: trimmed `AGENTS.md` and consolidated subsystem invariants into `docs/runtime-invariants.md`; repaired relative links across archived goals and plans.
- **Dependencies**:
  - Upgraded `FSharp.Compiler.Service` to `43.14.102` (aligned `FSharpCoreImplicitPackageVersion` to `11.0.102`).
  - Upgraded `xunit.runner.visualstudio` to `4.0.2`, `Microsoft.NET.Test.Sdk` to `18.13.0`, and `YamlDotNet` to `18.1.1`.

## [0.1.0] - 2026-11-30

Initial public release of **fsion** (`fsion` zero-CRT Zig thin client + `fsiond` CoreCLR reactor daemon) with Windows, Linux, and macOS `net10.0` ReadyToRun bundles.

[0.3.0]: https://github.com/wxxb789/fsion/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/wxxb789/fsion/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/wxxb789/fsion/releases/tag/v0.1.0
