# fsion — Project Agent Instructions

Fast, Windows-first F# script execution (`fsion` zero-CRT Zig thin CLI + `fsiond` CoreCLR reactor daemon) for coding-agent dynamic F# workflows and everyday `.fsx` scripting.

## Read First

- Architectural laws, latency budget, and forbidden anti-patterns: [docs/core-design.md](docs/core-design.md)
- Subsystem runtime invariants (wire protocol, IPC ownership, session pool, cleanup/GC, timeouts/respawn, prelude/NuGet cache, stdin/exit/global-state guards, benchmark/CI): [docs/runtime-invariants.md](docs/runtime-invariants.md) — **read before editing `src/`, `bench/`, or `tests/`**
- Converged scope and black-box testing seam: [docs/specs/2026-11-22-fsion-core-design.md](docs/specs/2026-11-22-fsion-core-design.md)
- Active and archived goal contracts: [docs/goals/README.md](docs/goals/README.md) and [docs/goals/AGENTS.md](docs/goals/AGENTS.md)
- Measured evidence records: [docs/evidence/](docs/evidence/)
- Build harness commands, CI wiring, and platform guards: [.harness/README.md](.harness/README.md)

## Repository Layout

|Path|Kind|Purpose|
|---|---|---|
|`src/Fsion.Protocol`|F# lib (`net10.0;net11.0`)|Wire framing/DTOs (`Protocol.fs`, v7), prelude config (`Prelude.fs`), local IPC & detached spawn (`Ipc.fs`).|
|`src/fsion-client`|Zig native exe|Standalone zero-CRT thin CLI (~70–115 KB; Windows: `kernel32.dll`+`ntdll.dll` only; Linux: static zero-libc).|
|`src/fsiond`|CoreCLR exe|F# reactor: endpoint listener, warm collectible `FsiEvaluationSession` pool & `ProcessStateGate` (`SessionHost.fs`), `AsyncLocal` console (`Ambient.fs`), NuGet cache (`NugetCache.fs`).|
|`tests/Fsion.Tests`|xunit (`net10.0;net11.0`)|Black-box tests driving built `fsion` over real IPC against `dotnet fsi` with per-test `FSION_PIPE`/`FSIOND_PATH` isolation.|
|`tests/Fsion.Harness.Tests`|xunit (`net10.0;net11.0`)|Unit tests for the harness modules and a real-YAML CI-parity proof of `ci.yml`.|
|`bench/`|F# scripts + json|BenchmarkDotNet unseen-script benchmark (`run-bench.fsx` entrypoint, `Workloads`/`Measure`/`Latency`/`Modes`/`Report.fsx`, `data.json`); generated scripts and BDN artifacts live in gitignored `bench/.work/`.|
|`.harness/`|F# modules|`Proc`, `Host`, `Client`, `Test`, `LineEndings`, `Gate`, `Package`, `Cli` and `Fsion.Harness.fsproj`; the testable behavior behind `build.fsx`.|
|`build.fsx`|F# script|Thin `dotnet fsi` dispatcher (≤40 lines) that `#load`s `.harness/` modules for `gate\|client\|package\|formal\|bump-version`.|
|`.github/workflows/ci.yml`|workflow|3-OS (`windows`, `macos`, `ubuntu`) x 2-TFM (`net10.0`, `net11.0`) gate + `net10.0` packaging smoke test.|
|`docs/plans/`, `docs/evidence/`|docs|Per-goal implementation choices and measured evidence records.|

## Commands

- **Repository gate** (build Release both TFMs, build Zig `fsion` into `artifacts/publish/fsion/<tfm>/`, run product and harness `dotnet test` per TFM, check LF hygiene):
  `dotnet fsi build.fsx -- gate`
  (Pass `--framework net10.0|net11.0` or `--filter "..."` to narrow. Tests resolve `artifacts/publish/fsion/<tfm>/fsion(.exe)` and `src/fsiond/bin/Release/<tfm>/fsiond.exe`, so build before testing.)
- **Host packaging + smoke test** (Zig client + ReadyToRun `fsiond` in `artifacts/package/fsion-<rid>-<tfm>/`, tested from a fresh temp dir without `FSIOND_PATH`):
  `dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>]`
- **Benchmark** (run separately from builds/tests; keep repo-local `bench/.work/` carrier because `%TEMP%` on this host makes `bun` ~2x slower):
  `dotnet fsi bench/run-bench.fsx` (`-- --help` for flags)
- **Formal verification** (dev-only; pinned `@informalsystems/quint` + Temurin/OpenJDK 25 LTS, never 21; not part of the `gate` matrix):
  `dotnet fsi build.fsx -- formal` (TLC model check, ITF reachability traces, mutation witnesses, conformance replay)

## Non-Negotiable Cross-Cutting Invariants

- **Zero temporary `.dll` writes on the hot path**: Evaluate scripts in memory (`Reflection.Emit` / `FsiEvaluationSession` with `--optimize- --multiemit-`) so Windows Defender never scans per-run binaries.
- **Windows detached spawn**: Spawn `fsiond` on Windows strictly via Win32 `CreateProcessW` with `bInheritHandles=false` and `CREATE_NO_WINDOW | DETACHED_PROCESS` (`Ipc.spawnDetached`, `src/fsion-client/win32.zig`). Never revert to `Process.Start`, which inherits redirected stdout/stderr write ends and deadlocks callers.
- **Two shipping binaries, strict build**: `fsion` is zero-CRT Zig; `fsiond` is 100% F# (`net10.0;net11.0`, `TreatWarningsAsErrors=true`, `Deterministic=true`) over private local IPC only (Windows Named Pipe `CurrentUserOnly` / POSIX `0700`+`0600` UDS).
- **Process & shell hygiene**: Never kill processes globally by name (`taskkill /IM dotnet.exe`, `pkill -f dotnet`); isolate test daemons via `FSION_PIPE`/`FSIOND_PATH` and shut down only your own instance. On Windows Git Bash, never run `find /` (use `dotnet nuget locals global-packages -l` for NuGet cache inspection).
- **F# only, no Python**: Harness, tests, benchmarks, and workflow steps are F# (`.harness/`, `bench/*.fsx`, `build.fsx` commands). The gate's `no-python` check rejects any `.py` file; `bench-typecheck` keeps `bench/run-bench.fsx` compiling.
- **Line endings & comments**: All tracked and non-ignored text files must be LF-terminated (`git ls-files --eol` -> `i/lf`). Default to zero comments; keep short inline notes only for non-obvious platform/IPC/AOT hazards.
- **Ephemeral worktrees & scratch**: Keep the repo root clean—never create `.tmp/`, `tmp/`, `temp/`, `.scratch/`, `.context/`, or `.claude/worktrees/` inside the repo. Place ephemeral worktrees and scratch files outside the repo per HOA `workspace.yaml` (e.g., `.wt/fsion/<slug>` or `$TEMP`). Exception: `bench/.work/` is the gitignored benchmark carrier.
- **Historical evidence immutability**: Keep historical `0005` benchmark records unchanged (exception: owner-authorized privacy/security redaction preserving all benchmark numbers verbatim).

## Goal Close Ritual

When closing an active goal `docs/goals/NNNN-<slug>.md`:
1. Move the goal file into `docs/goals/archive/NNNN-<slug>.md`, repairing relative Markdown links for its new directory depth while keeping all scope, criteria, and measurements verbatim.
2. Update [docs/goals/README.md](docs/goals/README.md) (`Active Series` -> `Completed and Archived`).
3. Update [docs/runtime-invariants.md](docs/runtime-invariants.md) with any newly established or superseded subsystem invariants (organized by topic, removing obsolete text). Update `AGENTS.md` only if repository layout, gate commands, or cross-cutting invariants changed—keep `AGENTS.md` <= 120 lines and <= 9 KB.
