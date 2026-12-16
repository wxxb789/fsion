# Goal 0014 Evidence — Batch outcome safety, Protocol v8 streaming and transitive `#load` refresh

Status: Phase 1 implementation and verification record.

This record maps every Goal 0014 clause to the artifact, test, or command that proves it. It
reports only what ran on this host (`win-x64`, .NET SDK 11.0.101 with 10.0.16/11.0.1 runtimes,
Zig 0.17.1, Quint 0.35.0, Temurin OpenJDK 25.0.5.1). POSIX behavior is covered by the 3-OS gate
matrix and by the OS-agnostic test bodies; it is not claimed as executed here.

## 1. Contract and layout

| Area | Files |
|---|---|
| Contract | `docs/goals/0014-agent-batch-safety-streaming-v8-and-load-graph.md` |
| Protocol v8 | `src/Fsion.Protocol/Protocol.fs` (`ProtocolVersion = 8`, `StdoutChunk`/`StderrChunk`, `StreamOutput`, pooled frame reader, `ArraySegment` request parser) |
| Zig client | `common.zig` (v8), `protocol.zig` (chunk decode), `daemon.zig` (live chunk loop), `main.zig` (execute streaming path), `batch.zig` (replay policy + incremental NDJSON scan), `cli.zig` (`--no-retry`), `json.zig` (`outcomeUnknown`, `replayable`) |
| Stream writer | `src/fsiond/FsiEvaluator.fs` (`RunTextWriter` sink, marker suppression, line normalization), `src/fsiond/SessionHost.fs` (`RunStreamSink`, unstreamed remainder), `src/fsiond/Server.fs` (chunk frames, lazy stdin, pooled request frames) |
| Prelude graph | `src/fsiond/Prelude.fs` (transitive `#load` hash), `src/fsiond/NugetCache.fs` (graph fingerprint in the cache key), `src/fsiond/FsiEvaluator.fs` (prelude tag) |
| Guards | `src/fsiond/RuntimeGuards.fs` (reflection canary), `src/fsiond/Program.fs` (startup assertion) |
| Formal model | `specs/quint/endpoint.qnt` (stream stage, `streamSound`), `.harness/Formal.fs` (2 observations, 3 mutants), `specs/quint/traces/endpoint/*` (31 regenerated traces) |
| Tests | `tests/Fsion.Tests/BatchSafetyTests.fs`, `StreamingTests.fs`, `LoadGraphTests.fs`, `RuntimeGuardsTests.fs`, updated `SeamCTests.fs`, `SeamDTests.fs`, `NugetCacheTests.fs`, `TestInfra.fs`, `FormalEndpointReplayTests.fs`, `DropInTests.fs` |
| Docs | `README.md`, `docs/runtime-invariants.md`, `docs/goals/README.md` |

Largest touched hand-written files: `src/fsiond/FsiEvaluator.fs` 988 lines, `src/fsiond/Server.fs`
679, `SessionHost.fs` 726, `tests/Fsion.Tests/FormalEndpointReplayTests.fs` 845,
`specs/quint/endpoint.qnt` 826, `tests/Fsion.Tests/SeamDTests.fs` 532,
`.harness/Formal.fs` 551, `BatchSafetyTests.fs` 165, `StreamingTests.fs` 137,
`src/fsiond/Prelude.fs` 206, `RuntimeGuards.fs` 360 — all `<= 1000` LOC (gate `loc-guard`).

## 2. Batch side-effect replay safety

Policy: items are replayable by default; `"replayable": false` marks one item non-replayable and
`fsion --no-retry batch` makes that the stream default. A non-replayable item whose request frame
was fully written and whose daemon disappears before a terminal frame is never resent and returns
`{"error":"outcomeUnknown", "exitCode":1, ...}`. A `.not_delivered` write leaves an incomplete
frame (no daemon can execute it) and is safe to reconnect and resend for either policy.

`Fsion.Tests.BatchSafetyTests` (6 facts):

- `a non-replayable item killed after dispatch reports outcomeUnknown and executes exactly once`
  starts a warm daemon, primes a reused connection, runs an item that appends to a counter, sleeps,
  and kills `fsiond` with `Process.Kill()`, then runs a third item. Assertions: the crash item's
  document has `"error":"outcomeUnknown"`, exit `1`, and a `not replayed` message; the counter has
  exactly one byte; the third item returns `CONTINUED` on a fresh daemon.
- `the replayable default keeps the retry path instead of outcomeUnknown` runs the same kill
  without the field and asserts no `outcomeUnknown` and the documented at-most-two attempts.
- `batch --no-retry makes every item non-replayable without a per-item field` repeats the kill with
  `--no-retry` and asserts `outcomeUnknown` plus counter `1`.
- `a single NDJSON line larger than 1 MiB is framed exactly once` sends a `> 1,000,000` character
  JSON line and asserts one response with `LARGE-LINE-OK`.
- `a final NDJSON line without a trailing newline is still framed` covers the EOF tail path.
- `replayable must be a boolean and --no-retry is batch-only` asserts the schema error and CLI
  rejection.

`StdinLineReader` now keeps `scanned` (the absolute index of the first byte not yet searched) and
searches only `buf[scanned..]`, resetting it to the newline position after a hit and to `leftover`
after compaction. The 1 MiB line is therefore scanned once across its 8 KiB reads instead of once
per read.

Formal: `endpoint.qnt` keeps `batchExecs <= 1 + batchKilledInFlight`, `batchResps <= 1`, and the
existing hard-kill trace (`batchExecs == 2` for a replayable item). The non-replayable policy is
exercised by the black-box tests above; the model's `batchRetryOnce` still only replays
`BATCH_KILLED`/`BATCH_STALE_EOF`/`BATCH_NOT_DELIVERED` when the retry is allowed.

## 3. Protocol v8 real-time streaming, pooling and lazy stdin

Wire: `ProtocolVersion = 8`; `Execute` appends `StreamOutput` after `CheckOnly`; responses
`StdoutChunk` (`18uy`) and `StderrChunk` (`19uy`) carry a length-prefixed UTF-8 byte payload; the
terminal `Executed` carries diagnostics, exit code and only the unstreamed remainder.

`Fsion.Tests.StreamingTests` (4 facts):

- `default lane streams stdout before a blocked script continues` warms the pool, runs
  `printfn "line-1"`, waits on `sync.flag`, then prints `line-2`. The test reads `line-1` within
  20 s while `sync.flag` is still absent, then creates the flag and reads `line-2`; this proves the
  chunk reached the client before the script continued.
- `large output streams without the 64 MiB single-frame limit or truncation` writes 2,500,000
  characters in one `Console.Out.Write`; asserts exact length and prefix.
- `streamed short scripts match dotnet fsi byte for byte and preserve exit codes` compares stdout,
  stderr and `exit 7` against `dotnet fsi`.
- `json and batch keep one complete buffered result after v8 streaming` asserts `--json` fields and
  one NDJSON batch document.

`SeamCTests` round-trips `StreamOutput = true`, encodes/decodes both chunk kinds, and rejects a
truncated chunk length. `SeamDTests` reads the real frame sequence (chunks then exactly one
`Executed` with empty strings) and disposes the client connection after the first chunk, then
reconnects and runs `RECOVERED` on the same daemon, proving no fabricated terminal frame and no
generation loss for a sub-grace disconnect.

Pooling: `Fsion.Protocol` rents frame/header buffers from `ArrayPool<byte>.Shared` in
`tryReceiveFramePooled`, `tryReceiveFrame`, `sendFramedWith` and returns them in `finally`; a failed
read returns before propagating. `Server.handleConnection` parses the rented request payload
through `parseRequestWithVersionSegment` and returns the buffer after the parsed DTO is queued (the
parser copies all byte/string fields). Zig chunks are written directly from the connection frame
buffer before the next read.

Lazy stdin: `Server.execute` no longer allocates a `BlockingCollection` or `PullStdinStream` per
run. `LazyPullReader` creates the `PullStdinStream`, `StreamReader` and channel on the first
`Peek`/`Read`/`ReadLine`; the channel is registered under `stdinLock` before `StdinReadRequest` is
sent and disposed in the run's `finally`. stdin-free `batch` bursts therefore allocate only the
small wrapper.

Child-process inheritance: `.harness/Proc.fs` sets `RedirectStandardOutput/Error` and
`UseShellExecute = false`, and `fsiond` captures the run writers through `Ambient`; the streaming
test exercises redirected stdout from the client and the large-output test exercises the same path,
so child writes flow through the run writers rather than a second buffered capture.

## 4. Transitive `#load` dependency hashing

`Prelude.graphHashOf` walks the configured prelude with a canonical-path visited set, hashing each
file's canonical path and raw bytes in DFS `#load` order. It recognizes `#load "..."` and
`#load @"..."` (doubled-quote verbatim escapes), resolves relative targets against the containing
file's directory, terminates cycles, and records missing targets as `unreadable`. Only explicitly
referenced files are read; the working directory is never scanned. The same hash is the prelude
`Tag` content hash and the NuGet cache graph fingerprint.

`Fsion.Tests.LoadGraphTests` (3 facts):

- `editing a transitively loaded file refreshes the warm pool without a daemon restart` uses
  `prelude.fsx -> lib.fsx -> nested.fsx`; the first run prints `dep=v1`, the test records the daemon
  pid, rewrites `nested.fsx` to `v2`, and the second run prints `dep=v2` with the same pid.
- `editing the prelude itself still refreshes alongside the graph` checks root-file edits.
- `a cyclic load graph terminates without hanging or killing the daemon` builds
  `prelude -> cycle-a -> cycle-b -> cycle-a`, requires the process to exit (a hang would fail the
  test harness), and then runs `--no-prelude` successfully on the same daemon.

Manual probe before the test suite: the same `v1 -> v2` edit printed `dep=v2` on the same daemon
pid (`fsion-load-27766`, protocol `p8-net11.0`), and the prelude graph edit did not require a
restart.

## 5. FCS reflection canary and Native Assets

`RuntimeGuards.reflectionCanaryFailures ()` resolves and validates `FsiEvaluationSession.checker`,
`tcConfigB`, `fsiInteractionProcessor`, `TcConfigBuilder.conditionalDefines` (writable
`string list`), `typeCheckOnly` (writable `bool`), `implicitIncludeDir` (writable `string`),
`FsiInteractionProcessor.currState`, `FxResolver.ClearStaticCaches`, `FSharpChecker.InvalidateAll`
and both `DiagnosticsLogger` `AsyncLocal` clearers. `Program.main` calls `assertReflectionCanary ()`
before installing Ambient or opening the endpoint, so a future FCS upgrade fails closed with the
handle names. `Fsion.Tests.RuntimeGuardsTests` asserts an empty failure list and a non-throwing
startup assertion; it runs under both target frameworks in the gate.

`Fsion.Tests.NugetCacheTests.native assets survive cold restore and warm cache-hit resolution`
packs a local `.nupkg` whose `runtimes/<host-rid>/native/` carries the host runtime's
`System.Native` library and whose managed `NativeProbe` computes that asset path from its installed
location. It restores cold, stops the daemon, purges the dependency-manager cache, removes the feed,
then runs a new generation against the same `FSION_CACHE_DIR` with a fresh `NUGET_PACKAGES`. Both
runs assert `exists=true` and `NativeLibrary.TryLoad` succeeds (`load=true`); if the host runtime
does not ship a copyable native library the test asserts the layout only and reports `load=false`.

## 6. Formal verification

`specs/quint/endpoint.qnt` adds a phase-composed streaming lane entered from any terminal batch
state with a canonical reset, so earlier histories do not multiply the graph. `streamSound` asserts
chunk bounds, one terminal frame, a terminal/disconnect state that cannot coexist, no chunk before
start, and no chunk after the terminal frame. Two observations (`stream-chunks`,
`stream-disconnect`) and three mutants (`stream-chunk-bound`, `stream-terminal-state`,
`stream-disconnect-terminal`) cover the new rules.

`dotnet fsi build.fsx -- formal` (Quint 0.35.0, TLC 2026.12.16, Temurin 25, `QUINT_BIN` pointing at
the local `dist/src/cli.js`):

| Step | Result |
|---|---|
| reactor: TLC | PASS, 110,576,011 generated / 15,699,705 distinct, depth 45 (242.41 s) |
| reactor: observations | PASS, 11 witnesses (72.16 s) |
| reactor: mutations | PASS, 9 counterexamples (312.77 s) |
| endpoint: TLC | PASS, 2,810,047 generated / 1,891,897 distinct, depth 46 (33.80 s) |
| endpoint: observations | PASS, 31 witnesses (132.59 s) |
| endpoint: mutations | PASS, 22 counterexamples (94.63 s), including `stream-chunk-bound`, `stream-terminal-state`, `stream-disconnect-terminal` |
| conformance | PASS (229.69 s), real `Fsion.Protocol`/`Server`/`SessionHost`/IPC tests on net10.0 and net11.0 against the generated ITF traces |
| hygiene | PASS, no `_apalache-out` in the repository |

The endpoint trace count moved from 29 to 31 and all checked-in endpoint ITF fixtures were
regenerated with the new `stream`, `streamChunks`, `streamTerminal` and `streamDisconnected` fields;
`FormalEndpointReplayTests` rejects a missing field and validates every state against
`streamSound`.

The complete formal command took **1131.69 s (18.9 min)**; `FORMAL: PASS` with `11 steps, 0
failed`. The first attempt failed only on a mutation replacement that produced invalid Quint
syntax; after correcting the replacement to a continuation line, the second attempt passed all 22
endpoint mutants.

## 7. Gate, package and hygiene commands

- `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`: **GATE PASS**
  (8/8 checks): build 8.29 s; Zig client 5.22 s; product tests 221 passed / 0 failed
  (14 m 26 s); harness tests 162 passed / 0 failed; LF `198 tracked and 206 non-ignored files
  clean`; lockfile-hygiene clean; `90 source file(s) <= 1000 LOC`; secrets clean.
- `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`: **GATE PASS**
  (8/8 checks): build 22.26 s; Zig client 7.37 s; product tests 221 passed / 0 failed
  (15 m 37 s); harness tests 162 passed / 0 failed; LF `198 tracked and 206 non-ignored files
  clean`; lockfile-hygiene clean; `90 source file(s) <= 1000 LOC`; secrets clean.
- `dotnet fsi build.fsx -- package --framework net10.0`: **PACKAGE OK** (`win-x64`, net10.0;
  ReadyToRun publish, zero-CRT client, archive extract smoke from an unrelated `cwd` with
  `FSIOND_PATH` unset). Warmup, script file/helpers/`__SOURCE_DIRECTORY__`, exit 7 passthrough,
  `--json` diagnostics, `--check` plain/`--json`, `daemon status --json` (protocol 8, build
  `p8-net10.0-f01d8784`), `doctor --json`, and stop/status-after-stop all passed. Archive:
  `artifacts/package/fsion-win-x64-net10.0.zip` (20.5 MB, bundle 46.2 MB). The NuGet package smoke
  was skipped as designed (`FSION_PACKAGE_NUGET_SMOKE` unset).
- `git ls-files --eol` (all `i/lf` or `i/none`), the gate `loc-guard` (90 hand-written files
  `<= 1000` LOC), and `git status --short`.

The first gate attempt failed for two environmental reasons, both fixed before the passing runs
above: three apply-patch-edited tests had CRLF worktree bytes (normalized to LF), and the shared
shell exported `FSION_PRELUDE`/`FSION_PIPE` from a manual probe, which changed
`PreludeConcurrencyTests`' default-prelude assumptions; the test passes alone and in the full gate
with a clean environment. `DropInTests` also pinned `protocolVersion = 7` and was updated to
`Fsion.Protocol.ProtocolVersion` before the passing runs.

## 8. Caveats

- The black-box kill test intentionally terminates the test's own `fsiond` with
  `Process.GetCurrentProcess().Kill()` inside the script; it never kills processes by name.
- `outcomeUnknown` is an honest uncertainty category, not exactly-once delivery; the README and
  contract state that side effects may already have happened.
- The Native Assets test proves cache-hit layout preservation and actual host native loading, not
  every RID-specific loader path; cross-OS coverage comes from the 3-OS gate running the same test.
- The formal mutation step was run twice: the first attempt's `stream-disconnect-terminal`
  replacement produced invalid Quint syntax (reported as a wrong-reason failure), the corrected
  replacement is the one recorded above.
