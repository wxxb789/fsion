# fsion

**The fast execution engine for F# scripts, .NET automation, and coding agents.**

`fsion` runs short, freshly generated F# scripts at native-tool latency. It is a fast
`dotnet fsi` replacement built for coding-agent Code Mode workflows and everyday `.fsx`
scripting — especially on Windows, where `dotnet fsi` pays roughly 2.6 seconds of
startup per invocation on loading `FSharp.Compiler.Service`, scanning SDK reference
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
version with `mise use -g github:wxxb789/fsion@0.2.0`.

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
    version: 0.2.0   # or omit / "latest"
- run: fsion -e 'printfn "hello from CI"'
```

The composite action downloads and verifies `SHA256SUMS.txt`, extracts the bundle, and
appends its directory to `GITHUB_PATH`.

## Measured performance

Latest Windows `win-x64` (`net10.0`) benchmark on `win-x64-dev` (post-PR #16 unified zero-CRT Zig client, 115 KB): 30 interleaved rounds
per workload after three warmups (`--phase-samples 12`, salt `a37cb21f`).
Every round generated fresh F# / TS / JS / Python / PowerShell source and verified byte-identical stdout across all
seven runners (`fsion`, `dotnet-fsi`, `bun`, `node`, `python`, `pwsh` 7.6 `-NoProfile`, `powershell` 5.1 `-NoProfile`), followed by a 12-script zero-gap burst.

| Workload | `fsion` median | `bun` median | `node` median | `python` median | `powershell` 5.1 | `pwsh` 7.6 | `dotnet fsi` | `fsion` speedup |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| `hello` (fresh script) | **41.5 ms** | 63.0 ms | 87.6 ms | 52.6 ms | 381.0 ms | 551.8 ms | 3289.5 ms | **79.2x** vs `fsi`, **1.52x** vs `bun`, **1.27x** vs `python` |
| `typical` (JSON filter/sort + env) | **56.8 ms** | 63.0 ms | 88.9 ms | 82.8 ms | 705.1 ms | 700.2 ms | 3564.5 ms | **62.7x** vs `fsi`, **1.11x** vs `bun`, **1.46x** vs `python` |
| `diverse` (4 rotating variants) | **44.3 ms** | 63.9 ms | 89.6 ms | 53.9 ms | 375.2 ms | 542.1 ms | 3429.6 ms | **77.3x** vs `fsi`, **1.44x** vs `bun`, **1.22x** vs `python` |
| `burst` (12 zero-gap `typical`) | **82.2 ms** (max 768.0 ms) | 63.3 ms (max 80.0 ms) | — | — | 581.6 ms (max 828.1 ms) | 622.8 ms (max 678.7 ms) | — | **7.1x** vs PS 5.1, **7.6x** vs `pwsh`; 0 cold claims, 0 leaked sessions |

Overall AC-07 verdict: **PASS** (`typical` 62.7x faster than `dotnet fsi`, `0.903x` `bun`'s median).
See the [unified Zig client benchmark report](docs/evidence/0010-benchmark-report.md) for full distributions,
[performance experiments](docs/evidence/0010-perf-experiments.md), and the
[Goal 0009 benchmark report](docs/evidence/0009-benchmark-report.md) for the pre-Zig NativeAOT baseline (`hello` 67.2 ms / `typical` 90.2 ms / `diverse` 67.9 ms).

After the build and test gate has finished, run `python bench/run-bench.py` from the repository
root. By default, exit 0 means the run completed and output parity held across all discovered runners
(non-Windows hosts automatically skip Windows PowerShell 5.1). Never run the benchmark concurrently with
the test suite.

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
- **Collectible pool with background replenishment.** `fsiond` defaults to 4 warm sessions per retained prelude
  (`--pool-size`, `FSION_POOL_SIZE`) that already imported core BCL metadata and the
  `Fsion` prelude; the pool refills in the background while the agent does other work.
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
| `--pool-size <n>` | Warm session target per retained prelude for the auto-started daemon; `0` disables warm sessions (env: `FSION_POOL_SIZE`, default 4) |
| `-h`, `--help`, `--version` | Help / version |

Other environment variables: `FSIOND_PATH` (daemon binary), `FSION_CONFIG_DIR` (default
prelude directory), `FSION_CACHE_DIR` (NuGet resolution cache), `FSIOND_LOG` (daemon log
file).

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

### 3-OS CI

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs one job per OS and TFM:
Windows, macOS, and Linux each build, publish, and run correctness tests for `net10.0`
and `net11.0` in parallel. On each OS, only the `net10.0` job smoke-tests and uploads
the distribution bundle plus the cross-architecture `win-arm64`/`linux-arm64` archives.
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
| `bench/` | Interleaved unseen-script benchmark (`run-bench.py`, `data.json`) |
| `.harness/` | F# harness modules behind the entrypoint (see [`.harness/README.md`](.harness/README.md)) |
| `build.fsx` | Thin dispatcher for `dotnet fsi build.fsx -- gate\|client\|package` |
| `docs/` | Core design, spec, goal contracts, plans, evidence |

## License

Released under the [MIT License](LICENSE).
