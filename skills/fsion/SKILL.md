---
name: fsion
description: Run, typecheck, and batch fresh F# scripts with fsion's warm daemon instead of paying dotnet fsi startup per invocation. Use for short .fsx scripts, inline F# snippets, fast syntax/type checks, stateful exploration, and NDJSON batch jobs; use dotnet build/test for real projects.
---

# fsion

`fsion` is a fast `dotnet fsi` replacement for short-lived F# scripts and coding-agent Code Mode
workflows. A warm `fsiond` daemon keeps pre-warmed collectible `FSharp.Compiler.Service` sessions,
so fresh `.fsx` scripts, inline `-e` snippets, `--check`, and `batch` items avoid the multi-second
`dotnet fsi` startup. It runs scripts in memory and never writes per-script `.dll` files.

## Use fsion when

- Running a fresh `.fsx` script or small inline F# snippet more than once.
- Typechecking a script quickly with `--check` (no execution, including `--check --json`).
- Exploring state across several turns with `--session <id>`.
- Running many independent F# items in one process with `batch` NDJSON.
- Automating .NET/BCL tasks such as file, JSON, regex, HTTP, or process work from a script.

## Do not use fsion when

- Building a real `.fsproj`/`.slnx`, running tests, restoring projects, or producing assemblies:
  use `dotnet build` / `dotnet test`.
- You need an interactive REPL editor, debugger, or language server; use `dotnet fsi` or an IDE.
- The task needs a long-lived service, native/library compilation, or project-wide compilation
  settings that live outside a `.fsx` script.

## Quick start

```bash
fsion -e 'printfn "%d" (1 + 1)'
fsion script.fsx arg1 arg2
fsion -- script.fsx --flag-like-arg
```

`fsion` auto-starts `fsiond` on the first call and exits with the script's exit code. Default output
streams `stdout`/`stderr` live (chunked), with `exit <n>` truncating at the first exit.

## Safe workflow

1. **Check before running** when a script may fail to compile:
   ```bash
   fsion --check script.fsx
   fsion --check --json script.fsx
   ```
   Exit `0` means the script typechecks; it does not execute the script. Plain diagnostics go to
   stderr as `file(line,col): severity FSxxxx: message`; `--json` returns `diagnostics[]` with
   `code`, `number`, `severity`, `message`, `file`, and line/column fields. `--check` accepts `-e`
   and `-d:`/`--define:` too. It rejects `--reset`. A leading `#r "nuget: ..."` block is still
   resolved/loaded, so a cold cache may touch disk/network.

2. **Run once per script**:
   ```bash
   fsion -e 'System.Console.Write(Fsion.envOr "HOME" "missing")'
   fsion script.fsx -- arg1 arg2
   fsion -d:MY_SYM script.fsx          # #if MY_SYM ...
   ```
   `Fsion.cwd()`, `Fsion.path`, `Fsion.env`, `Fsion.envOr`, `Fsion.readText`,
   `Fsion.writeText`, and `Fsion.json` are preloaded unless `--no-prelude` is passed.
   `fsi.CommandLineArgs` matches `dotnet fsi` conventions, including `--` handling.
   `--exec`, `--quiet`, and `--nologo` are accepted no-ops for drop-in compatibility.

3. **Use a named session for stateful turns**:
   ```bash
   fsion --session explore -e 'let items = [1; 2; 3]'
   fsion --session explore -e 'printfn "%d" (List.sum items)'
   fsion --session explore --reset -e 'let items = []'
   ```
   Named sessions keep bindings alive across calls until `--reset` or their idle TTL (default 15
   minutes). Stateless runs never leak bindings between invocations.

4. **Batch independent items over NDJSON**:
   ```bash
   printf '%s\n' \
     '{"id":"a","code":"printfn \"hello\""}' \
     '{"id":"b","code":"printfn \"%d\" (20 + 22)"}' | fsion batch
   ```
   One request JSON per line, one result JSON per line. Supported item keys include `id`,
   `code`, `file`, `args`, `cwd`, `session`, `reset`, `timeoutMs`, `noPrelude`, `prelude`, and
   `replayable`. Results are buffered (not live-streamed) objects with `id`, `exitCode`,
   `stdout`, `stderr`, `timedOut`, `elapsedMs`, and `diagnostics`. Unknown keys are rejected.

   Batch items are replayable by default (a reused connection may retry once). For side-effecting
   items set `"replayable": false` or pass `fsion batch --no-retry`. If such an item's request was
   fully written and the daemon dies before its terminal frame, the client does not retry and
   emits a result with `"error":"outcomeUnknown"`, `exitCode: 1` — treat the side effect as
   uncertain, never as definitely failed or done.

5. **Prelude and caching**:
   Put shared helpers in `prelude.fsx` (or pass `--prelude <path>` / set `FSION_PRELUDE`).
   Resolution order is `--prelude` → `FSION_PRELUDE` → `<FSION_CONFIG_DIR>/prelude.fsx` →
   platform user config → built-in prelude. Editing the prelude or any `.fs`/`.fsx` file reachable
   through its transitive `#load` directives refreshes warm sessions automatically on the next
   call; no `daemon restart` is needed. A broken prelude fails the run with the compile error.
   Repeated top-level `#r "nuget: ..."` directives reuse a persistent resolution cache under
   `%LOCALAPPDATA%/fsion/nuget-cache` (or `$XDG_CACHE_HOME/fsion/nuget-cache`).

## Introspection and tuning

```bash
fsion daemon status --json    # running, endpoint, pid, executed, warm, warmTarget, warmMax, ...
fsion daemon doctor --json    # fsion/fsiond paths, runtimeconfig, prelude, cache/config dirs
fsion warmup                  # start daemon and fill the configured pool
fsion daemon stop             # stop this endpoint's daemon
```

`--pool-size <n>` / `FSION_POOL_SIZE` (default 4) is the hard upper bound for the warm pool; `0`
disables warm pooling. The pool adapts between a baseline depth of 1 and that bound (pool misses
raise the target; idle cooldown decays it back). `FSION_WARM_DEPTH=<n>` pins a deterministic fixed
depth (including `0`), `FSION_MAX_WARM_DEPTH=<n>` caps the adaptive maximum, and
`FSION_WARM_DECAY_MS=<ms>` changes the idle cooldown; the two depth overrides are clamped to
`--pool-size`. These warm-pool variables are read when `fsiond` starts, so
`FSION_WARM_DEPTH=2 fsion script.fsx` only applies them if that call auto-starts the daemon;
restart a running daemon to change its policy.

Post-idle tradeoff: the default baseline of 1 with a 30 s cooldown keeps idle RSS low, but a
parallel burst right after an idle pause pays cold session creation for all but the first
session. For bursty parallel agent loops where idle RSS is acceptable, pin `FSION_WARM_DEPTH=2`
(or higher, within `--pool-size`) when starting the daemon.

## Honest boundaries

- **Timeout starts at evaluation.** `--timeout <ms>` begins after session acquisition; a cold
  session, first-time NuGet restore, or prelude refresh can exceed the script deadline. Run
  `fsion warmup` when latency matters.
- **Streaming vs structured output.** Plain runs stream live by default; `--json` and `batch`
  intentionally return one buffered result and do not stream partial output.
- **Not a sandbox.** Scripts run with your user's full privileges and .NET reach. `--no-daemon`
  provides process isolation for one run, not a security boundary.
- **Batch is not exactly-once.** Replayable items are at-least-once; `outcomeUnknown` is
  uncertainty, not proof of failure. Do not rely on batch retries for non-idempotent side effects
  unless `replayable: false`/`--no-retry` and your workflow can handle `outcomeUnknown`.
- **Shared process limits.** `fsiond` isolates bindings, cwd/env epochs, stdin/stdout/stderr,
  culture/trace state, and script-owned process hooks for cooperating scripts, but arbitrary
  native state or unjoined background threads are not rollbackable.
