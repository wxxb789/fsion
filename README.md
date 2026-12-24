# fsion

**The fast execution engine for F# scripts, .NET automation, and coding agents.**

`fsion` runs short, freshly generated F# scripts at native-tool latency. It is a fast
`dotnet fsi` replacement built for coding-agent Code Mode workflows and everyday `.fsx`
scripting — especially on Windows, where `dotnet fsi` pays a multi-second startup per
invocation loading `FSharp.Compiler.Service`, scanning SDK reference
assemblies, and importing `FSharp.Core`.

A tiny zero-CRT Zig thin client (`fsion`, ~70–150 KB) talks over a private local IPC endpoint to a warm
CoreCLR reactor daemon (`fsiond`) that keeps a pool of pre-warmed, collectible
`FSharp.Compiler.Service` sessions. Stateless runs claim a warm session in ~0 ms,
evaluate the script in memory, and unload the collectible session; named sessions keep
bindings alive across agent turns.

## Install

Prebuilt release bundles contain `fsion` and its sibling `fsiond`. `fsiond` is
framework-dependent and declares `RollForward=Major`, so a bundle built for .NET 10 uses the
.NET 10 runtime when it is installed and otherwise rolls forward to the next installed major
runtime (a .NET 10+ runtime is required once).

```bash
mise use -g github:wxxb789/fsion
fsion -e 'printfn "hello"'
fsion path/to/script.fsx
```

`mise` selects the canonical-RID release asset (`win`/`osx`/`linux`, `x64`/`arm64`); pin a
version with `mise use -g github:wxxb789/fsion@0.3.0`.

### Verified installer scripts

```bash
# Linux / macOS
curl -fsSL https://raw.githubusercontent.com/wxxb789/fsion/main/scripts/install.sh | sh

# Windows (PowerShell 5.1+)
irm https://raw.githubusercontent.com/wxxb789/fsion/main/scripts/install.ps1 | iex
```

Both scripts download the matching `fsion-<rid>-net10.0` archive and
`SHA256SUMS.txt` from GitHub Releases, verify SHA-256 before extraction, install `fsion`
plus sibling `fsiond` under a per-version directory, and make `fsion` discoverable from
`PATH` (`~/.local/bin` symlink on POSIX; user `PATH` entry on Windows). Override with
`FSION_VERSION`, `FSION_INSTALL_DIR`, `FSION_BIN_DIR` or the PowerShell parameters.

### GitHub Release archives

Download the archive for the platform from
[Releases](https://github.com/wxxb789/fsion/releases), verify it against
`SHA256SUMS.txt`, and extract it; `fsion`/`fsiond` live at the archive root:

| Platform | Asset |
|---|---|
| Windows x64 / arm64 | `fsion-win-x64-net10.0.zip`, `fsion-win-arm64-net10.0.zip` |
| Linux x64 / arm64 | `fsion-linux-x64-net10.0.tar.gz`, `fsion-linux-arm64-net10.0.tar.gz` |
| macOS arm64 | `fsion-osx-arm64-net10.0.tar.gz` |

`fsion` finds `fsiond` next to its real executable path, including when invoked through
a symlink (Homebrew/mise/`~/.local/bin` style). Set `FSIOND_PATH` only to override it.

### GitHub Actions

```yaml
- uses: wxxb789/fsion/.github/actions/setup-fsion@<pinned-sha>
  with:
    version: 0.3.0   # or omit / "latest"
- run: fsion -e 'printfn "hello from CI"'
```

The composite action downloads and verifies `SHA256SUMS.txt`, extracts the bundle, and
appends its directory to `GITHUB_PATH`.

### Agent Skill

[`skills/fsion/SKILL.md`](skills/fsion/SKILL.md) is an installable Agent Skill for coding
agents. It covers when to use `fsion` instead of `dotnet fsi`, `-e` and script-file
execution, `--check [--json]`, stateful `--session <id>`, `batch` NDJSON with
`"replayable": false` / `outcomeUnknown`, `prelude.fsx` + transitive `#load` refresh,
`daemon status --json` / `daemon doctor`, and the cases where `dotnet build`/`dotnet test`
are the right tools instead. Copy or link `skills/fsion` into your agent's skills directory.

## Measured performance

Windows `win-x64` (`net10.0`) Goal 0015 / v0.3.0 development benchmark on 2026-12-18
(`Windows-11-10.0.26300-SP0`, AMD EPYC 7763, salt `b0521a2a`, fsion 144,896 bytes): 30
interleaved rounds per workload after three warmups (`--phase-samples 12`). Every round
generated fresh F# / TS / JS / Python / PowerShell source and verified byte-identical stdout
across all seven runners (`fsion`, `dotnet-fsi`, `bun` 1.4.5, `node` 26.15.0, `python` 3.12.10,
`pwsh` 7.7.1, `powershell` 5.1).

| Workload | `fsion` median | `bun` | `node` | `python` | `powershell` 5.1 | `pwsh` 7.7.1 | `dotnet fsi` | `fsion` speedup |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| `hello` (fresh script) | **43.4 ms** | 61.9 ms | 97.7 ms | 70.4 ms | 371.8 ms | 493.8 ms | 1856.7 ms | **42.8x** vs `fsi`, **0.70x** `bun` |
| `typical` (JSON filter/sort + env) | **57.3 ms** | 62.0 ms | 95.2 ms | 110.8 ms | 572.1 ms | 614.0 ms | 2014.7 ms | **35.2x** vs `fsi`, **0.92x** `bun` |
| `diverse` (4 rotating variants) | **43.1 ms** | 59.2 ms | 97.2 ms | 73.0 ms | 363.9 ms | 507.5 ms | 2006.5 ms | **46.5x** vs `fsi`, **0.73x** `bun` |
| `burst` (12 zero-gap warm `typical`, `--pool-size 12`) | **62.9 ms** (p95/max 85.1 ms) | 64.7 ms | — | — | 580.2 ms | 608.2 ms | — | 0 cold claims, 0 leaked sessions |

Overall AC-07 verdict on this run: **PASS** (`typical` 35.2x faster than `dotnet fsi`, `0.924x`
`bun`'s median). The stricter Goal 0006 speedup thresholds missed on this noisy run (`hello`
42.8x vs 50x, `typical` 35.2x vs 40x); latency and burst thresholds passed. The
[Goal 0015 evidence](docs/evidence/0015-evidence.md) records full medians/p95s, spread, and
caveats; raw data live in the [benchmark report](docs/evidence/0015-benchmark-report.md) and
[results JSON](docs/evidence/0015-benchmark-results.json).

The adaptive-pool burst (daemon started at baseline target 1 with no warmup, `--pool-size 12`)
scaled `warmTarget` 1 → 12 and `warm` 1 → 12 while serving the 12 fresh `typical` scripts:
median **735.4 ms** (p95 878.8 ms), 11 cold claims — sequential zero-gap cold misses still pay
FCS session creation; warm bursts served from a full pool stay at 62.9 ms. `fsion batch`
carried 12 fresh `typical` NDJSON items in **416.4 ms** total (34.7 ms mean wall time per item)
versus 709.8 ms for 12 separate `fsion` CLI invocations (55.0 ms median) and 21,976.1 ms for 12
`dotnet fsi` CLI invocations (1,810.1 ms median); `batch` is buffered NDJSON, not live streaming.

After the build and test gate has finished, run `dotnet fsi bench/run-bench.fsx --phase-samples 12`
(from any directory). BenchmarkDotNet drives the per-runner latency matrix
(`RunStrategy.Monitoring`, one fresh script per iteration); the F# harness adds the burst, batch,
adaptive-pool, and phase modes. It writes `docs/evidence/0015-benchmark-report.md` and
`0015-benchmark-results.json`; exit 0 means the run completed and stdout parity held across all
discovered runners (non-Windows hosts automatically skip Windows PowerShell 5.1). Never run the
benchmark concurrently with the test suite.

## Architecture

```
fsion  (Zero-CRT Zig, ~70-150 KB)          fsiond  (CoreCLR reactor)
  arg parsing, daemon discovery               named pipe (Windows) / Unix socket
  ── ExecuteRequest ───────────────────▶      pre-warmed collectible FSI session pool
  ◀── ExecutionResult / Response ────         AsyncLocal stdout/stderr routing
  raw stream + exit-code passthrough          per-request cwd/env snapshot
  --json structured diagnostics               prelude + NuGet directive cache
```

Design laws live in [`docs/core-design.md`](docs/core-design.md); the converged scope and
black-box testing seam are in
[`docs/specs/2026-11-22-fsion-core-design.md`](docs/specs/2026-11-22-fsion-core-design.md).

- **Zero disk-emitted assemblies on the hot path.** Scripts are compiled and executed in
  memory (`--optimize- --multiemit-`), so Windows Defender never scans a per-run `.dll`.
- **Bounded adaptive collectible pool.** `fsiond` keeps collectible `FSharp.Compiler.Service`
  sessions that already imported core BCL metadata and the `Fsion` prelude. The warm target
  starts at 1, rises on pool misses up to the configured maximum, and decays back to 1 after
  the idle cooldown so excess sessions unload. `--pool-size` / `FSION_POOL_SIZE` (default 4;
  `0` disables) is the hard upper bound: `FSION_WARM_DEPTH` pins a deterministic depth clamped
  to it (including `0`), `FSION_MAX_WARM_DEPTH` caps the adaptive maximum within it, and
  `FSION_WARM_DECAY_MS` sets the cooldown. Post-idle tradeoff: the default baseline of 1 with a
  30 s cooldown means a parallel burst right after an idle pause pays cold session creation;
  set `FSION_WARM_DEPTH=2` (or higher, up to `--pool-size`) for bursty parallel agent loops if
  idle RSS is acceptable.
- **Stateful named sessions.** `--session <id>` persists bindings across calls until
  `--reset` or the idle session TTL; default runs stay isolated and stateless.
- **Fault containment.** `--timeout <ms>` cancels cooperatively first; a wedged
  synchronous loop drains the endpoint and a fresh daemon generation takes over.
- **Agent-friendly output.** Default mode is byte-faithful `stdout`/`stderr`/exit-code
  passthrough; `--json` adds structured diagnostics with file/line/column.

## Usage

```powershell
fsion script.fsx arg1 arg2        # run a script file
fsion script.fsx -- arg1 arg2     # dotnet fsi style: "--" separates script args
fsion -- script.fsx arg1          # dotnet fsi style: "--" before the script path
fsion -e 'printfn "hello"'        # run inline code
'printfn "hi"' | fsion -          # run code from stdin
fsion --check script.fsx          # typecheck only; never executes script code
fsion batch                       # NDJSON streaming batch mode over stdin/stdout
fsion warmup                      # start the daemon and fill the warm pool
fsion daemon start|stop|restart|status|doctor
fsion daemon status --json        # lightweight structured daemon status
fsion daemon doctor --json        # install/runtime/prelude/cache diagnostics
fsion --json script.fsx           # structured result + compiler diagnostics
fsion --session alpha -e 'let x = 41'
fsion --session alpha -e 'printfn "%d" (x + 1)'   # prints 42
fsion --timeout 2000 slow.fsx     # cooperative cancel, exit 124 on timeout
fsion -d:MY_SYM script.fsx        # #if MY_SYM ... (repeatable, dotnet fsi compatible)
FSION_WARM_DEPTH=2 fsion script.fsx   # auto-started daemon only; pin fixed warm depth (0 disables)
```

### CLI reference

| Flag | Meaning |
|---|---|
| `<script.fsx> [args...]` | Run a script file; `args[0]` is the script path (`fsi.CommandLineArgs` parity). A `--` before the path ends option parsing; one `--` after the script is stripped before `fsi.CommandLineArgs` |
| `-e <code> [args...]` | Run inline code; `args[0]` is `eval.fsx` |
| `- [args...]` | Run code read from redirected stdin; `args[0]` is `stdin.fsx` |
| `--check` | Typecheck the script (or `-e` code) without executing it; exit 1 on syntax/type errors |
| `--exec`, `--quiet`, `--nologo` | Accepted for `dotnet fsi` command-line compatibility (`fsion` never prints a banner) |
| `-d:<SYMBOL>`, `--define:<SYMBOL>` | Conditional compilation define (repeatable); applied to execution and `--check` and restored after the run |
| `batch [--no-retry]` | NDJSON streaming batch mode over stdin/stdout (one JSON request per line, one JSON result per line; eliminates per-call process spawn) |
| `--no-retry` | `batch` only: treat every item as non-replayable unless it sets `"replayable": true`. Accepted before or after the `batch` keyword (`fsion --no-retry batch` == `fsion batch --no-retry`); a trailing unknown flag is rejected |
| `warmup` | Start the daemon and wait for the pool to fill (`fsiond ready ... warm=True`) |
| `daemon <start\|stop\|restart\|status\|doctor>` | Explicit daemon lifecycle/introspection management; `status` and `doctor` accept `--json` |
| `--no-daemon` | Run a single-shot daemon with one session (cannot combine with `--session`) |
| `--json` | Emit one buffered JSON document (`stdout`/`stderr` are not streamed live): `exitCode`, `stdout`, `stderr`, `timedOut`, `elapsedMs`, `diagnostics[]` |
| `--session <id>` | Bind the run to a named stateful session (created on first use) |
| `--reset` | Discard the named session before this run (requires `--session`) |
| `--timeout <ms>` | Cancel a run after its execution deadline; cooperative scripts use `fsionFsiState.CancellationToken`; exit 124 |
| `--prelude <path>` | Evaluate this `prelude.fsx` in warm sessions (env: `FSION_PRELUDE`) |
| `--no-prelude` | Skip the built-in `Fsion` module and the user prelude |
| `--pipe <name>` | Daemon endpoint name (env: `FSION_PIPE`, default `fsion-<user>`) |
| `--idle-ttl <minutes>` | Auto-started daemon idle TTL (env: `FSION_IDLE_TTL_MINUTES`, default 30) |
| `--session-ttl <min>` | Named-session idle TTL (env: `FSION_SESSION_TTL_MINUTES`, default 15) |
| `--pool-size <n>` | Hard upper bound for warm depth per retained prelude for the auto-started daemon; `0` disables warm sessions (env: `FSION_POOL_SIZE`, default 4) |
| `-h`, `--help`, `--version` | Help / version |

Other environment variables: `FSIOND_PATH` (daemon binary), `FSION_CONFIG_DIR` (default
prelude directory), `FSION_CACHE_DIR` (NuGet resolution cache), `FSIOND_LOG` (daemon log
file), `FSION_WARM_DEPTH` (pin a fixed warm depth within `--pool-size`, clamped to it; `0`
disables warm pooling), `FSION_MAX_WARM_DEPTH` (cap the adaptive maximum within `--pool-size`,
clamped to it), and `FSION_WARM_DECAY_MS` (idle cooldown before decaying to the baseline; `0`
disables decay). The three warm-pool variables are daemon-start settings: a bare
`FSION_WARM_DEPTH=2 fsion script.fsx` applies them only when that call auto-starts the daemon;
restart a running daemon (or pass them to `daemon start|restart`) to change its policy.

### Honest boundary notes

- **`batch` outcomes are replayable by default.** The protocol guarantees at most one
  terminal response per request, never exactly-once side effects. A default (replayable)
  item whose reused keep-alive connection dies before any response byte is retried once,
  so its side effect may run twice while one result returns. Declare
  `"replayable": false` on a side-effecting item (or pass `--no-retry` for the whole
  stream) to forbid replay: when the frame was fully written and the daemon disappears
  before replying, the item is reported with `"error": "outcomeUnknown"` and never
  retried. `outcomeUnknown` means the item may have taken effect; it is not a promise of
  exactly-once delivery. `.not_delivered` writes leave an incomplete frame, so they are
  reconnected and resent even for non-replayable items.
- **`outcomeUnknown` is never used for a replayable item.** Replayable items retain the
  existing at-least-once retry and report a definite transport failure if that retry also
  fails. Unknown item fields (for example a misspelled `"replayble"`) are rejected with a
  per-item error instead of silently leaving replay enabled.
- **The default lane streams live output.** Plain script runs receive `stdout`/`stderr`
  chunk frames while the script executes, so long commands show progress immediately and
  are not bounded by the 64 MiB single-frame cap. `--json` and `batch` remain fully
  buffered to keep one structured result per invocation. `exit <n>` still truncates at
  the internal marker, and output ordering/bytes on short scripts match `dotnet fsi`.
  `--check` keeps the compiler's full diagnostic path on every OS, and plain vs `--json`
  check stderr is byte-identical.
- **`--timeout` starts at evaluation, not at invocation.** Warm-session acquisition,
  a cold session build, and first-time `#r "nuget:"` restore happen before the timeout
  timer is armed, so a cold start can outlast the script deadline. Warm runs are the
  fast path this budget targets; `fsion warmup` pre-pays cold acquisition.
- **`--no-daemon` is process isolation, not a sandbox.** It starts a private one-shot
  daemon with one session and refuses to join a shared endpoint, but the script still
  runs with the invoking user's privileges and full .NET reach. `fsiond` never sandboxes
  arbitrary .NET code (see the shared-reactor isolation contract in
  [`docs/runtime-invariants.md`](docs/runtime-invariants.md)).
- **`--check` is typecheck-only, not offline.** A leading `#r "nuget:"` reference block is
  restored and loaded so the typecheck sees the real API, so a cold cache can touch the
  network or disk. `--check` rejects `--reset`; with a named session the leading
  `#r "nuget:"` block is committed into that session, while ordinary script code is only
  typechecked.
- **Explicit `--pipe`/`FSION_PIPE` endpoints are same-fingerprint only.** Protocol v8
  bundles the `StreamOutput` flag, chunk frames and the existing `Defines`/`CheckOnly`
  extension, and the default endpoint embeds the build fingerprint. Pointing a v8 client
  at an older daemon by name fails the strict version/trailing-byte check instead of
  negotiating; restart that daemon or omit `--pipe`.

### Non-goals

- **Not a project build or test runner.** Use `dotnet build` / `dotnet test` for
  `.fsproj`/`.slnx` projects, restore, analyzers, and test suites; `fsion` executes short
  `.fsx` scripts and inline F# snippets.
- **Not an interactive REPL, debugger, or language server.** Use `dotnet fsi` or your IDE
  for interactive editing and debugging; `--session <id>` only keeps bindings across
  separate invocations.
- **Not a sandbox or exactly-once batch runner.** Scripts run with the invoking user's
  privileges and .NET reach; `batch` replayable items are at-least-once, and
  `outcomeUnknown` reports uncertainty rather than failure.

### Built-in `Fsion` helpers

Warm sessions preload a small zero-dependency module: `Fsion.cwd ()`, `Fsion.path rel`,
`Fsion.env name`, `Fsion.envOr name fallback`, `Fsion.readText path`,
`Fsion.writeText path content`, and `Fsion.json text` (a parsed `JsonDocument`). Core BCL
namespaces (`System`, `System.IO`, `System.Text`, `System.Text.Json`,
`System.Text.RegularExpressions`, `System.Net.Http`, `System.Linq`) are imported at pool
build time so scripts using them do not pay the first-use import cost.

### User prelude

A `prelude.fsx` evaluated once per warm session (not per run) can define helpers, `open`
namespaces, or reference packages with `#r "nuget: ..."`. Resolution order: `--prelude`
flag → `FSION_PRELUDE` → `<FSION_CONFIG_DIR>/prelude.fsx` → `%APPDATA%/fsion/prelude.fsx`
on Windows (`~/Library/Application Support/fsion/prelude.fsx` on macOS, or
`$XDG_CONFIG_HOME/fsion/prelude.fsx` when rooted else `~/.config/fsion/prelude.fsx` on Linux)
→ built-in prelude only. The daemon retains file-backed sessions with the SHA-256 of
the prelude they evaluated plus every `.fs`/`.fsx` reachable through its transitive
`#load` directives (cycle-safe, canonical paths, only explicitly referenced files).
Editing any file in that graph triggers a refresh without a restart, and the graph hash
also keys the prelude's NuGet resolution entry; a broken prelude fails session creation
instead of silently running without it.

Repeated top-level `#r "nuget: ..."` directives resolve through the official
`FSharp.Compiler.Service` dependency manager once and are then served from a persistent
`(TFM, RID, directives, nuget.config) -> assembly paths` cache under
`%LOCALAPPDATA%/fsion/nuget-cache` (`$XDG_CACHE_HOME/fsion/nuget-cache` elsewhere), with
source line numbers preserved.

## Development

Building from source requires the .NET 11 SDK (plus the .NET 10 runtime when running
`net10.0` tests) and Zig `0.17.1` (for the standalone zero-CRT `fsion` client; no C/C++
toolchain or NativeAOT ILCompiler is needed).

```powershell
git clone <this repository>; cd fsion
dotnet build fsion.slnx -c Release
dotnet fsi build.fsx -- client --output src/fsiond/bin/Release/net10.0   # zero-CRT Zig client
# daemon: dotnet build already produced src/fsiond/bin/Release/net10.0/fsiond(.exe)
```

`fsion` looks for `fsiond` next to its own binary; set `FSIOND_PATH` to override. The
daemon is framework-dependent and needs a .NET 10+ runtime installed.

### Packaging a distribution bundle

```bash
dotnet fsi build.fsx -- package --framework net10.0
```

Builds the zero-CRT Zig client (`build.fsx`) and publishes the framework-dependent ReadyToRun daemon side by side into
`artifacts/package/fsion-<rid>-<tfm>/`, archives it as
`fsion-<rid>-<tfm>.zip|.tar.gz`, and runs the
bundle end to end from a fresh temporary directory (warmup, script file, `Fsion` helpers,
exit-code passthrough, `--check`, `--json` diagnostics, daemon status/doctor, daemon stop).
The smoke test extracts the produced archive and asserts
`"rollForward": "Major"` in `fsiond.runtimeconfig.json`.
`--runtime <win-x64|win-arm64|linux-x64|linux-arm64|osx-arm64>` can add a cross-architecture
archive; it requires `--skip-smoke-test` because the bundle cannot execute on the other
architecture. ReadyToRun applies to the host-architecture bundle only.

### CI

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs one job per OS and TFM:
Windows and Linux each build, publish, and run correctness tests for `net10.0`
and `net11.0` in parallel. On each OS, only the `net10.0` job smoke-tests and uploads
the distribution bundle plus the cross-architecture `win-arm64`/`linux-arm64` archives.
The macOS CI leg is temporarily disabled; macOS release packaging is unchanged.
The `gate` command:

```bash
dotnet fsi build.fsx -- gate
```

builds Release for both TFMs, builds the standalone zero-CRT Zig `fsion` client,
runs the black-box test suite and the `.harness/` self-tests for both TFMs, and verifies LF line
endings. F# projects build with `TreatWarningsAsErrors=true`. Keep tracked text files LF-terminated.

To run the same single-TFM correctness gate as CI:

```bash
dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"
```

Omit `--filter` to include the latency comparison, or use `--filter "Category=Perf"`
to run only that comparison.

## Repository layout

| Path | Purpose |
|---|---|
| `src/Fsion.Protocol` | Wire framing/DTOs and local IPC (named pipe, Unix socket, detached spawn) |
| `src/fsion-client` | Zero-CRT Zig thin CLI: arguments, daemon discovery/auto-start, IPC client, `--json`, `--check`, `batch`, `doctor`, output passthrough |
| `src/fsiond` | Reactor: session pool, `AsyncLocal` console routing, prelude, NuGet cache, drain-and-respawn |
| `scripts/` | Verified end-user installers (`install.sh`, `install.ps1`) |
| `tests/Fsion.Tests` | Black-box tests driving the built `fsion` over real IPC against `dotnet fsi` |
| `tests/Fsion.Harness.Tests` | Unit tests for the build harness plus the real-YAML `ci.yml` parity proof |
| `bench/` | BenchmarkDotNet unseen-script benchmark in F# scripts (`run-bench.fsx`, `data.json`) |
| `skills/fsion/` | Installable Agent Skill for coding agents (`SKILL.md`) |
| `.harness/` | F# harness modules behind the entrypoint (see [`.harness/README.md`](.harness/README.md)) |
| `build.fsx` | Thin dispatcher for `dotnet fsi build.fsx -- gate\|client\|package` |
| `docs/` | Core design, spec, goal contracts, plans, evidence |

## License

Released under the [MIT License](LICENSE).
