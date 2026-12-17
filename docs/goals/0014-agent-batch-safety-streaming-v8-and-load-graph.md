# Goal 0014 — Batch outcome safety, Protocol v8 streaming, and transitive `#load` refresh

Status: Active

Prerequisite: `main` @ `7e28cd9` (Goal 0013 merged).

## Purpose

Close the three remaining agent-workflow risks that a warm daemon cannot hide. First, `batch`
must stop promising silent replay for side-effecting items: a non-replayable item whose connection
dies after dispatch returns `outcomeUnknown` instead of executing twice. Second, the default
non-`--json` lane must stream `stdout`/`stderr` while the script runs, so long agent commands such
as `dotnet fsi build.fsx -- gate` show progress live and are not bounded by the 64 MiB single-frame
cap; this is a clean wire-protocol bump to v8 with pooled frame buffers and lazy stdin structures.
Third, editing any file reachable through a transitive `#load` chain from `prelude.fsx` must refresh
the warm pool and NuGet cache automatically, exactly as editing the prelude itself already does.
Alongside them, the FCS reflection handles that power `--json` diagnostics and `--check` gain an
explicit startup canary, and Native Assets in cached NuGet packages gain 3-OS black-box coverage.

Read [Core Design](../../core-design.md), [Runtime Invariants](../../runtime-invariants.md),
[Converged Specification](../../specs/2026-11-22-fsion-core-design.md), and the repository / goal
agent instructions. Preserve the zero-CRT Zig client, 100% F# daemon, private IPC, hot-path latency
budget, public semantics, repository gate, archived contracts, and historical evidence.

## Scope

### 1. Batch outcome safety and linear NDJSON framing

- **Opt-in non-replayable items.** A batch item whose side effects must not be repeated may declare
  `"replayable": false`; `fsion batch --no-retry` (or the equivalent `fsion --no-retry batch`)
  makes that the batch-wide default. Trailing options are parsed, and unknown flags or item keys
  are rejected instead of being silently ignored. Items are replayable by default, preserving every
  existing batch behavior.
- **`outcomeUnknown` category.** When a non-replayable item is dispatched and the connection then
  dies before a terminal response frame (`eof_before_response` on a reused connection, or any
  post-dispatch transport disconnect), the client must not retry it. It emits the ordinary NDJSON
  item document with `exitCode: 1`, a clear `stderr` explanation, and a new top-level
  `"error": "outcomeUnknown"` field that states the outcome is uncertain rather than reporting a
  false success or a definite failure. Replayable items keep the existing one-retry policy.
  Subsequent items continue on a fresh connection and are never stranded.
- **Linear NDJSON scan.** `StdinLineReader` must track an incremental scan cursor and search only
  newly appended bytes, so a line of arbitrary size costs `O(N)` rather than `O(N^2)` across
  8 KiB reads. Framing semantics (LF, CRLF stripping, BOM discard once, final unterminated line)
  stay byte-identical, proven by a `>= 1 MiB` line test.
- **Executable model.** `specs/quint/endpoint.qnt` models the non-replayable policy: a policy flag
  selects no retry, the executed count stays at most one for a non-replayable item, and the
  terminal category is `BATCH_OUTCOME_UNKNOWN`. The existing replayable hard-kill trace keeps
  exposing `batchExecs == 2` so the model still states honestly what replay means. Traces, the
  conformance replay, TLC, and mutation witnesses are updated together.

### 2. Protocol v8 real-time streaming

- **Version bump.** `ProtocolVersion = 8` in `Fsion.Protocol`, the Zig client constant, endpoint
  fingerprint (`p8`), status reporting, seam tests and docs. `Execute` carries a `StreamOutput`
  boolean (always written by v8 clients); responses gain `StdoutChunk` (`18uy`) and
  `StderrChunk` (`19uy`) frames whose payload is raw UTF-8 bytes.
- **Default lane streams live.** For a plain (non-`--json`, non-`batch`) run, `fsiond` emits chunk
  frames as the script writes and then one terminal `Executed` frame carrying only the unstreamed
  remainder (normally empty), exit code, timeout flag and diagnostics. The client prints chunks as
  they arrive. `--json` and `batch` request buffered mode (`StreamOutput = false`) and keep their
  current single-result semantics and schema. `exit <n>` still truncates output at the internal
  marker, and the marker must never be streamed.
- **Byte parity.** Short scripts, `exit <n>`, stderr/stdout ordering and diagnostics must match
  `dotnet fsi`; the Windows diagnostic-header normalization and the synthetic `stdin(0,1)` fix are
  applied to streamed stderr too, not only to the buffered copy. Timeout and disconnect messages
  that are appended after evaluation still reach the client exactly once.
- **Child-process inheritance check.** `.harness/Proc.fs` `runStreaming` redirects child
  stdout/stderr and pumps them into `Console.Out`/`Console.Error` when the daemon has no usable
  inherited console handles (the detached-spawn case), while a real terminal keeps inheritance.
  This makes `dotnet build`/`dotnet test` output from `fsion build.fsx -- gate` visible live under
  `fsiond`, with no inherited write end keeping the client waiting after exit.
- **Pooled buffers and lazy stdin.** Transient protocol frame buffers use
  `System.Buffers.ArrayPool<byte>.Shared` and are returned in `finally` on every path; read and
  write pooling must not retain a reference after return. `PullStdinStream`, its `StreamReader`,
  and the stdin chunk channel are allocated only when a script actually reads `Console.In` or the
  daemon actually issues a `StdinReadRequest`, so stdin-free batch bursts create no per-run stdin
  objects.
- **Model and seam coverage.** `endpoint.qnt` models chunk-frame ordering: zero or more
  stdout/stderr chunks per admitted run, a terminal `Executed` at most once, and a disconnect
  mid-stream that closes without a terminal frame. `FormalEndpointReplayTests`, `SeamCTests` and
  `SeamDTests` cover the v8 frames, disconnect mid-stream and clean exit termination.

### 3. Transitive `#load` dependency hashing

- `Prelude.Tag.File(path, hash)` hashes the prelude plus every `.fs`/`.fsx` reachable through its
  `#load` directives, recursively, with a visited canonical-path set so cycles and diamonds
  terminate. Hash inputs include each file's canonical path and bytes, so two different graphs
  with equal bytes still differ. The same graph hash keys `NugetCache` entries.
- Only paths explicitly referenced by the configured prelude or by files it loads are hashed.
  Never auto-execute or probe unrelated files in the working directory; an unreadable or missing
  `#load` target contributes its literal path and a stable marker rather than aborting the daemon.
- Editing a transitive `.fs`/`.fsx` file refreshes the warm pool and cache on the next invocation
  without `fsion daemon restart`; a cyclic `#load` chain does not hang or crash.
- Security boundary unchanged: the prelude file itself remains the only entry point, and nested
  `#load` resolution is limited to explicitly named paths.

### 4. Runtime guards and NuGet native assets

- `RuntimeGuards` exposes a reflection canary that resolves every private FCS handle it depends
  on (`tcConfigBField`, `interactionProcessorField`, `interactionStateField`,
  `conditionalDefines` property, `typeCheckOnly` property, `implicitIncludeDir` property,
  `tryGetMetadataSnapshot*` fields, `checker` field and `FxResolver.ClearStaticCaches`) and asserts
  non-null plus the expected type/writability. The daemon runs it after options/log parsing at
  startup, writes the exact failing handle names to `--log`/`FSIOND_LOG` (and stderr when attached)
  and exits 1; a detached client can still time out unless that log path is inspected. A dedicated
  unit test runs it on both `net10.0` and `net11.0`.
- `NugetCacheTests` gains a 3-OS black-box integration test that packs a local `.nupkg` containing
  `runtimes/<rid>/native/` assets, restores it cold and warm, and verifies the native asset path
  resolves and loads on Windows (including `System.IO.Compression.Native.dll`), Linux and macOS.
  No network access is required.

### 5. Documentation

`README.md` documents the `batch --no-retry` / `"replayable": false` schema and the honest
`outcomeUnknown` semantics, live streaming in the default lane and its `--json`/`batch` exceptions,
and transitive `#load` refresh. `docs/runtime-invariants.md` records Protocol v8 framing, pooling,
lazy stdin, the non-replayable policy and the dependency graph tag rule. `docs/goals/README.md`
moves `0013` to the archive index and lists `0014` as the active goal.

## Explicitly out of scope

- `SessionPool` burst tuning, `FsiEvaluator` diagnostic single-pass, `GlobalHooks` 13-slot bitmask
  changes, and `bench/run-bench.py` changes (Goal 0015).
- Custom AVX/SIMD hashmaps, trees or bitsets for the tiny `N <= 16` daemon control structures, and
  custom environment hash functions; the standard BCL collections and `SHA256` stay.
- Repeating the reverted `HandleTracker` prefilter/reuse experiment.
- Streaming into `--json` or `batch` result documents, a public HTTP/WebSocket surface, or any
  change to the private IPC trust boundary.
- A tag, release publication, or push; the work lands as reviewable commits on
  `feat/goal-0014-batch-streaming-load-graph`.

## Failure controls

- Do not fake streaming by chunking an already-completed result, and do not weaken exact
  byte-for-byte parity or `exit <n>` semantics to make a test pass.
- Do not retry a non-replayable item, and never label an uncertain outcome as success or as a
  definite transport failure.
- Do not return a rented `ArrayPool` buffer twice, keep one after `finally`, or use it after return.
- Do not hash the working directory or execute anything not explicitly named by a `#load`.
- Do not bump `ProtocolVersion` without updating the Zig decode, seam tests, formal traces and
  status/build fingerprint together.
- Do not touch archived goals, historical benchmark evidence, or Goal 0015 files.

## Done when

- `fsion batch` with an item `{"replayable": false}` whose daemon is killed after dispatch
  (and after the item's side effect ran once) prints one NDJSON document with
  `"error": "outcomeUnknown"`, exits without retrying, the side-effect counter is exactly `1`, and
  the next item succeeds on a fresh daemon. The same crash with a default/replayable item keeps the
  existing one-retry behavior and is documented as at-least-once rather than exactly-once.
- A single NDJSON line of at least 1 MiB is framed exactly once, and a deliberately multi-chunk
  (>16 KiB) line is delivered intact; the reader's scan work is linear by construction.
- `fsion -e 'printfn "line 1"; <wait>; printfn "line 2"'` emits `line 1` to the client's stdout
  before `line 2` is unblocked (real-time proof), `> 1 MiB` output survives without truncation,
  short-script bytes/exit codes match `dotnet fsi`, and `--json`/`batch` still return one complete
  structured result.
- Protocol v8 frames round-trip in `SeamCTests`/`SeamDTests`, including a disconnect after at least
  one chunk but before `Executed` (no terminal frame invented) and a clean exit with marker
  truncation.
- Editing a file loaded transitively by `prelude.fsx` (including a `#load` cycle) refreshes the
  next run's output without restarting the daemon; the cycle terminates.
- The FCS reflection canary passes on `net10.0` and `net11.0`; a Native Assets `.nupkg` resolves on
  cold and warm cache hits on each CI OS with a platform-appropriate `runtimes/<rid>/native/` path.
- `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"` and the `net11.0`
  leg pass; `dotnet fsi build.fsx -- formal` passes if Quint/Node/JDK 25 is available on the host
  (reported honestly either way); `dotnet fsi build.fsx -- package --framework net10.0` passes;
  `git ls-files --eol` is `i/lf`; every hand-written touched file is `<= 1000` LOC; evidence is
  recorded in [0014-evidence.md](../evidence/0014-evidence.md) mapping each clause to its test and
  command output; and the work lands as two commits on the feature branch without a tag or push.

## Evidence plan

Run the real commands and record exit codes plus relevant excerpts:

1. `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`.
2. `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`.
3. `dotnet fsi build.fsx -- formal` (Quint/TLC + ITF regeneration + dual-TFM conformance).
4. `dotnet fsi build.fsx -- package --framework net10.0`.
5. Targeted `dotnet test --filter` runs for batch outcome, streaming, transitive `#load`, the FCS
   canary and Native Assets on both TFMs.
6. `git ls-files --eol`, LOC counts and `git status --short`.

## Merge condition

This goal is mergeable alone: `batch` defaults and the replayable path are unchanged, Protocol v8
is a clean in-repository bump covered by the build-fingerprint endpoint, streaming is additive to
the default lane, transitive `#load` hashing only widens the prelude tag, and the canary/NuGet tests
are additive. It requires no tag, push, or release publication to be accepted.

## Completion

Phase 1 implementation complete. The `net11.0` gate passed 244 product and 162 harness tests;
`net10.0` passed 243/244 product tests with a pre-existing `IsolationTests` handle-reuse flake
whose focused rerun passed. Formal verification passed TLC, 32 endpoint witnesses, 22 endpoint
mutants and dual-TFM conformance; the package smoke passed. PR #46 is open for review and merge.
