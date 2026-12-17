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
| Stream writer | `src/fsiond/RunTextWriter.fs` (`RunTextWriter` sink, marker suppression, line normalization), `src/fsiond/FsiEvaluator.fs` (evaluation) and `SessionHost.fs` (explicit unstreamed suffix, sink lifetime), `src/fsiond/Server.fs` (chunk frames, lazy stdin, request frames) |
| Prelude graph | `src/fsiond/Prelude.fs` (transitive `#load` hash), `src/fsiond/NugetCache.fs` (graph fingerprint in the cache key), `src/fsiond/FsiEvaluator.fs` (prelude tag) |
| Guards | `src/fsiond/RuntimeGuards.fs` (reflection canary), `src/fsiond/Program.fs` (startup assertion) |
| Formal model | `specs/quint/endpoint.qnt` (stream lane, non-replayable policy, `batchOutcomeSound`, `streamSound`), `.harness/Formal.fs` (32 observations, 22 mutants), `specs/quint/traces/endpoint/*` (32 regenerated traces) |
| Tests | `tests/Fsion.Tests/BatchSafetyTests.fs`, `StreamingTests.fs`, `LoadGraphTests.fs`, `RuntimeGuardsTests.fs`, updated `SeamCTests.fs`, `SeamDTests.fs`, `NugetCacheTests.fs`, `TestInfra.fs`, `FormalEndpointReplayTests.fs`, `DropInTests.fs` |
| Docs | `README.md`, `docs/runtime-invariants.md`, `docs/goals/README.md` |

Largest touched hand-written files: `tests/Fsion.Tests/FormalEndpointReplayTests.fs` 863 lines,
`specs/quint/endpoint.qnt` 850, `src/fsiond/FsiEvaluator.fs` 808, `SessionHost.fs` 739,
`Server.fs` 697, `src/Fsion.Protocol/Protocol.fs` 641, `tests/Fsion.Tests/SeamDTests.fs` 572,
`.harness/Formal.fs` 552, `src/fsion-client/batch.zig` 410, `src/fsiond/RuntimeGuards.fs` 372,
`src/fsiond/RunTextWriter.fs` 192 — all `<= 1000` LOC (gate `loc-guard`).

## 2. Batch side-effect replay safety

Policy: items are replayable by default; `"replayable": false` marks one item non-replayable and
`fsion --no-retry batch` / `fsion batch --no-retry` makes that the stream default. A non-replayable item whose request frame
was fully written and whose daemon disappears before a terminal frame is never resent and returns
`{"error":"outcomeUnknown", "exitCode":1, ...}`. A `.not_delivered` write leaves an incomplete
frame (no daemon can execute it) and is safe to reconnect and resend for either policy.

`Fsion.Tests.BatchSafetyTests` (8 facts):

- `a non-replayable item killed after dispatch reports outcomeUnknown and executes exactly once`
  starts a warm daemon, primes a reused connection, runs an item that appends to a counter, sleeps,
  and kills `fsiond` with `Process.Kill()`, then runs a third item. Assertions: the crash item's
  document has `"error":"outcomeUnknown"`, exit `1`, and a `not replayed` message; the counter has
  exactly one byte; the third item returns `CONTINUED` on a fresh daemon.
- `the replayable default keeps the retry path instead of outcomeUnknown` runs the same kill
  without the field, asserts no `outcomeUnknown`, observes `REPLAYED`, and requires exactly two
  executions so the retry is proven rather than merely allowed.
- `batch --no-retry makes every item non-replayable without a per-item field` repeats the kill with
  `--no-retry` and asserts `outcomeUnknown` plus counter `1`.
- `a single NDJSON line larger than 1 MiB is framed exactly once` sends a `> 1,000,000` character
  JSON line and asserts one response with `LARGE-LINE-OK`.
- `a final NDJSON line without a trailing newline is still framed` covers the EOF tail path.
- `replayable must be a boolean and --no-retry is batch-only` asserts the schema error and CLI
  rejection.
- `batch accepts --no-retry after the subcommand` repeats the kill with `batch --no-retry` and
  asserts `outcomeUnknown` plus counter `1`.
- `batch rejects unknown trailing flags and item fields` proves `batch --bogus` exits 1 and a
  misspelled `"replayble"` key produces a per-item `unknown batch field` error.

`StdinLineReader` now keeps `scanned` (the absolute index of the first byte not yet searched) and
searches only `buf[scanned..]`, resetting it to the newline position after a hit and to `leftover`
after compaction. The 1 MiB line is therefore scanned once across its 8 KiB reads instead of once
per read.

Formal: `endpoint.qnt` now models the policy flag explicitly. `BATCH_POLICY_NON_REPLAYABLE`
forbids retrying `BATCH_KILLED`/`BATCH_STALE_EOF`/`BATCH_NO_RESPONSE` and ends in the terminal
`BATCH_OUTCOME_UNKNOWN`; `batchOutcomeSound` asserts `batchExecs <= 1` for that policy and forbids
`outcomeUnknown` for replayable items. Incomplete `.not_delivered` writes still reconnect under
either policy. The existing hard-kill replay trace keeps `batchExecs == 2` for a replayable item,
and the new `batch-outcome-unknown` trace reaches `BATCH_OUTCOME_UNKNOWN` with `batchExecs == 1`,
`batchRetries == 0` and `batchResps == 0`.

## 3. Protocol v8 real-time streaming, pooling and lazy stdin

Wire: `ProtocolVersion = 8`; `Execute` appends `StreamOutput` after `CheckOnly`; responses
`StdoutChunk` (`18uy`) and `StderrChunk` (`19uy`) carry a length-prefixed UTF-8 byte payload; the
terminal `Executed` carries diagnostics, exit code and only the unstreamed remainder.

`Fsion.Tests.StreamingTests` (9 facts):

- `default lane streams stdout before a blocked script continues` warms the pool, runs
  `printfn "line-1"`, waits on `sync.flag`, then prints `line-2`. The test reads `line-1` within
  20 s while `sync.flag` is still absent, then creates the flag and reads `line-2`; this proves the
  chunk reached the client before the script continued.
- `large output streams without the 64 MiB single-frame limit or truncation` writes 2,500,000
  characters in one `Console.Out.Write`; asserts exact length and prefix.
- `streamed short scripts match dotnet fsi byte for byte and preserve exit codes` compares stdout,
  stderr and `exit 7` against `dotnet fsi`.
- `streamed partial stderr before exit matches dotnet fsi and json` runs `eprintf "bye"; exit 2`
  and requires the streamed stderr bytes (`bye`) and exit code to match both `dotnet fsi` and
  `--json`.
- `json and batch keep one complete buffered result after v8 streaming` asserts `--json` fields and
  one NDJSON batch document.
- `streaming timeout prints the timeout message exactly once` runs a runaway stderr loop with
  `--timeout 1500` after a partial line (`working...`), requires exactly one
  `fsion: script timed out after 1500 ms` line, and compares the bytes to the `--json` stderr.
- `streamed check stderr matches the buffered json stderr including the full path` compares plain
  `--check` stderr to the `--check --json` document's `stderr` and requires the full script path.
- `stdout and stderr stay interleaved in program order` reads two timed stdout lines and the
  intervening stderr line from the live client.
- `streaming preserves a surrogate pair split across writes` writes a high surrogate followed by a
  low surrogate through two `Console.Out.Write` calls and requires both the streamed lane and
  `--json` to emit the same `😀` bytes as `dotnet fsi`.

`SeamCTests` round-trips `StreamOutput = true`, encodes/decodes both chunk kinds, and rejects a
truncated chunk length. `SeamDTests` reads the real frame sequence (chunks then exactly one
`Executed` with empty strings) and disposes the client connection after the first chunk, then
reconnects and runs `RECOVERED` on the same daemon, proving no fabricated terminal frame and no
generation loss for a sub-grace disconnect. A second disconnect test uses an infinite stderr loop
with a 500 ms timeout, closes the connection after the first `StderrChunk`, and requires the old
generation to be retired and replaced before the next run succeeds. The stream sink catches
`IOException`/`ObjectDisposedException`, returns `false`, and detaches permanently, so transport
failure cannot throw into user/FCS code and skip retirement. `StreamSender` coalesces small writes
at line boundaries, encodes into a bounded queue (16,384 chunks / 32 MiB, 16 KiB text slices) and
writes on one background task; `RunTextWriter` keeps at most 8 MiB of diagnostic copy once
streaming starts. `SeamDTests.a stalled stream consumer cannot block timeout retirement or
replacement` opens raw IPC, never reads the streamed response, and requires the timed-out
generation to be replaced and a subsequent run to print `RECOVERED`.

Pooling: `Fsion.Protocol` rents received frame buffers from `ArrayPool<byte>.Shared` in
`tryReceiveFramePooled` and returns them in `finally`; a failed read returns before propagating.
`tryReceiveFrame` reads directly into an exact-size array. The 4-byte reader header uses a
thread-local scratch buffer, and chunk frames are written as a 13-byte header plus the payload
without a `MemoryStream` or extra full-frame copy. `Server.handleConnection` parses the rented
request payload through `parseRequestWithVersionSegment` and returns the buffer after the parsed DTO
is queued (the parser copies all byte/string fields). `StreamSender` returns encoded buffers to the
pool after the background writer consumes them; persistent encoders preserve split surrogate pairs.
Zig chunks are written directly from the connection frame buffer before the next read.

Lazy stdin: `Server.execute` no longer allocates a `BlockingCollection` or `PullStdinStream` per
run. `LazyPullReader` creates the `PullStdinStream`, `StreamReader` and channel on the first
`Peek`/`Read`/`ReadLine`; the channel is registered under `stdinLock` before `StdinReadRequest` is
sent and disposed in the run's `finally`. stdin-free `batch` bursts therefore allocate only the
small wrapper.

Child-process inheritance: `.harness/Proc.fs` `runStreaming` keeps OS std-handle inheritance on a
real console, but when `Console.Out`/`Console.Error` is redirected (the detached `fsiond` case) it
sets `RedirectStandardOutput/Error`, pumps both pipes into those writers, and waits for the pumps
after exit. `Ambient` maps those writers to the run's stream sink, so child output reaches the
client live. The observed `fsion build.fsx -- gate` run in §7 includes child `dotnet build`/`test`
lines in client stdout rather than discarding them.

## 4. Transitive `#load` dependency hashing

`Prelude.graphHashOf` walks the configured prelude with a canonical-path visited set, hashing each
file's canonical path and raw bytes in DFS `#load` order. It recognizes `#load "..."`,
`#load @"..."` (doubled-quote verbatim escapes), `#load """..."""`, and multiple literals on one
`#load "a.fsx" "b.fsx"` line; it resolves relative targets against the containing file's directory,
terminates cycles, and records missing targets as `unreadable`. Only explicitly referenced files
are read; the working directory is never scanned. The same hash is the prelude `Tag` content hash
and the NuGet cache graph fingerprint.

`Fsion.Tests.LoadGraphTests` (4 facts):

- `editing a transitively loaded file refreshes the warm pool without a daemon restart` uses
  `prelude.fsx -> lib.fsx -> nested.fsx`; the first run prints `dep=v1`, the test records the daemon
  pid, rewrites `nested.fsx` to `v2`, and the second run prints `dep=v2` with the same pid.
- `editing the prelude itself still refreshes alongside the graph` checks root-file edits.
- `a cyclic load graph terminates without hanging or killing the daemon` builds
  `prelude -> cycle-a -> cycle-b -> cycle-a`, requires the process to exit (a hang would fail the
  test harness), and then runs `--no-prelude` successfully on the same daemon.
- `triple-quoted and multi-file load directives stay in the dependency graph` loads
  `forms-a` via `"""..."""` and `forms-b`/`forms-c` via one multi-literal directive, then rewrites
  `forms-c` and requires the next run to observe `c2` without a restart.

Manual probe before the test suite: the same `v1 -> v2` edit printed `dep=v2` on the same daemon
pid (`fsion-load-27766`, protocol `p8-net11.0`), and the prelude graph edit did not require a
restart.

## 5. FCS reflection canary and Native Assets

`RuntimeGuards.reflectionCanaryFailures ()` resolves and validates `FsiEvaluationSession.checker`,
`tcConfigB`, `fsiInteractionProcessor`, `TcConfigBuilder.conditionalDefines` (writable
`string list`), `typeCheckOnly` (writable `bool`), `implicitIncludeDir` (writable `string`),
the writable `TcConfigBuilder.tryGetMetadataSnapshot*` fields, `FsiInteractionProcessor.currState`,
`FxResolver.ClearStaticCaches`, `FSharpChecker.InvalidateAll` and both `DiagnosticsLogger`
`AsyncLocal` clearers. `Program.main` parses options first, then calls
`assertReflectionCanary ()` before installing Ambient or opening the endpoint; a failure is written
through the configured `--log`/`FSIOND_LOG` path (or stderr) with the handle names and exits 1, so
the named failure is visible when that log is inspected or stderr is attached. A detached client
still waits for the endpoint and can report the opaque start timeout when no log path is checked.
`Fsion.Tests.RuntimeGuardsTests` asserts an empty failure list and a non-throwing startup
assertion; it runs under both target frameworks in the gate.

`Fsion.Tests.NugetCacheTests.native assets survive cold restore and warm cache-hit resolution`
packs a local `.nupkg` whose `runtimes/<host-rid>/native/` carries the host runtime's native
library (`libSystem.Native.so`, `libSystem.Native.dylib`, or `System.Native.dll`; on Windows the
candidate list also includes `System.IO.Compression.Native.dll`, which this host actually loads)
and whose managed `NativeProbe` computes that asset path from its installed location. It restores
cold, stops the daemon, purges the dependency-manager cache, removes the feed, then runs a new
generation against the same `FSION_CACHE_DIR` with a fresh `NUGET_PACKAGES`. Both runs assert
`exists=true` and `NativeLibrary.TryLoad` succeeds (`load=true`). The focused
`NugetCacheTests` execution on this host passed in 31 s with `load=true` on both runs; if a host
runtime ships no copyable native library the test falls back to layout-only `load=false`.

## 6. Formal verification

`specs/quint/endpoint.qnt` adds a phase-composed streaming lane entered from any terminal batch
state with a canonical reset, so earlier histories do not multiply the graph. `streamSound` asserts
chunk bounds, one terminal frame, a terminal/disconnect state that cannot coexist, no chunk before
start, and no chunk after the terminal frame. The same model carries the batch policy flag and the
`BATCH_OUTCOME_UNKNOWN` terminal. `batchOutcomeSound` asserts at most one execution for a
non-replayable item, forbids `outcomeUnknown` for replayable items, and requires zero retries for
an unknown outcome. `batchRetryOnce` is replayable-only; `batchRetryNotDelivered` reconnects an
incomplete write under either policy.

`dotnet fsi build.fsx -- formal` (Quint 0.35.0, TLC 2026.12.16, Temurin 25, `QUINT_BIN` pointing at
the local `dist/src/cli.js`):

| Step | Result |
|---|---|
| reactor: TLC | PASS, 110,576,011 generated / 15,699,705 distinct, depth 45 (253.36 s) |
| reactor: observations | PASS, 11 witnesses (70.09 s) |
| reactor: mutations | PASS, 9 counterexamples (285.80 s) |
| endpoint: TLC | PASS, 2,810,145 generated / 1,891,959 distinct, depth 46 (28.78 s) |
| endpoint: observations | PASS, 32 witnesses (122.01 s) |
| endpoint: mutations | PASS, 22 counterexamples (80.79 s), including `batch-non-replayable-retry`, `stream-chunk-bound` and `stream-terminal-state` |
| conformance | PASS (218.39 s), real `Fsion.Protocol`/`Server`/`SessionHost`/IPC tests on net10.0 and net11.0 against the generated ITF traces |
| hygiene | PASS, no `_apalache-out` in the repository |

The endpoint trace count moved from 31 to 32 and all checked-in endpoint ITF fixtures were
regenerated with `batchPolicy` plus the streaming fields. `FormalEndpointReplayTests` rejects a
missing field, validates every state against `batchOutcomeSound`/`streamSound`, and requires the
`batch-outcome-unknown` witness in both TFMs.

The complete formal command took **1073.61 s (17.9 min)**; `FORMAL: PASS` with `11 steps, 0
failed`. An earlier run hit the per-mutation 180 s timeout in the unchanged reactor model while a
killed verification process's JVM was still competing for CPU; after the process tree was clean,
the recorded run passed all 9 reactor and 22 endpoint mutants. That earlier run also exposed a
missing `BATCH_OUTCOME_UNKNOWN` condition in the F# replay checker, which was corrected before the
recorded pass.

## 7. Gate, package and hygiene commands

- `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`: **GATE PASS**
  (8/8 checks): build 33.37 s; Zig client 4.92 s; product tests **244 passed / 0 failed**
  (25 m 21 s); harness tests **162 passed / 0 failed** (72 s); LF `209 tracked and 209
  non-ignored files clean`; lockfile-hygiene clean; `92 source file(s) <= 1000 LOC`; secrets clean.
- `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`: **GATE FAIL**
  (7/8 checks): build 23.86 s; Zig client 3.63 s; product tests **243 passed / 1 failed**
  (18 m 4 s); harness tests **162 passed / 0 failed** (45 s); LF and LOC checks passed. The
  failure is the pre-existing `IsolationTests` numeric-handle-reuse assertion (`false:77`); the
  same test passes focused, as do the other flaky tests from earlier attempts.
- `dotnet fsi build.fsx -- package --framework net10.0`: **PACKAGE OK** (`win-x64`, net10.0;
  ReadyToRun publish, zero-CRT client, archive extract smoke from an unrelated `cwd` with
  `FSIOND_PATH` unset). Warmup, script file/helpers/`__SOURCE_DIRECTORY__`, exit 7 passthrough,
  `--json` diagnostics, `--check` plain/`--json`, `daemon status --json` (protocol 8, build
  `p8-net10.0-025567a9`), `doctor --json`, and stop/status-after-stop all passed. Archive:
  `artifacts/package/fsion-win-x64-net10.0.zip` (20.6 MB, bundle 46.2 MB). The NuGet package smoke
  was skipped as designed (`FSION_PACKAGE_NUGET_SMOKE` unset).
- `fsion build.fsx -- gate --framework net10.0 --filter "FullyQualifiedName~StreamingTests"`:
  **GATE PASS** (8/8 checks; 12 streaming product tests, 162 harness tests). The outer `fsion`
  and `fsiond` were copied outside the repository so the nested gate could replace its build
  outputs. Client stdout showed the child `dotnet build` restore/compile lines live (`Fsion.Protocol
  -> ...`, `Fsion.Tests -> ...`, `Build succeeded`) before the nested gate printed its PASS lines,
  proving `.harness/Proc.runStreaming` redirects and pumps child output through `fsiond`.
- `git ls-files --eol` (all `i/lf` or `i/none`), the gate `loc-guard` (92 hand-written files
  `<= 1000` LOC), and `git status --short`.

## 8. Stage 3/4 review disposition

| Finding | Resolution / proof |
|---|---|
| P1-1 trailing batch options | `cli.zig` continues parsing after `batch`; both flag orders work and unknown/disallowed trailing flags exit 1. `BatchSafetyTests` covers both orders and `batch --bogus`. |
| P1-2 sink transport failure | `Server` chunk sink catches `IOException`/`ObjectDisposedException`, returns `false`, and `RunTextWriter` detaches permanently; the SeamD disconnect+timeout test proves retirement still happens. |
| P1-3 exactly-once timeout text | `SessionHost` tracks the explicit unstreamed suffix and a streamed-line boundary; the streaming timeout test counts exactly one message. |
| P1-4 Quint non-replayable model | Policy flag, `BATCH_OUTCOME_UNKNOWN`, `batchOutcomeSound`, 32nd witness, a non-replayable-retry mutant, TLC/observations/mutations/conformance PASS. |
| P1-5 child-process streaming | `.harness/Proc.runStreaming` redirects and pumps child pipes when console handles are unavailable; the scoped `fsion build.fsx -- gate` proof shows live child build output. |
| P2-4 `--check` Windows path | `PreparedSource.StderrNormalizer` is shared by buffered and streamed paths and skips the Windows header rewrite for `CheckOnly`; streamed-vs-JSON check stderr equality is tested. |
| P2-6 stdin run identity | lazy registration compares the active `disconnects` CTS by reference before publishing the channel. |
| P2-7 replayable semantics | README/runtime invariants/contract state that `outcomeUnknown` is non-replayable-only and replayable items stay at-least-once. |
| P2-8 unknown batch keys | `json.zig` rejects unknown item keys; `replayble` is covered by a black-box test. |
| P2-9 `#load` forms | `"""..."""` and multi-literal directives join the graph; the 4th LoadGraph test edits the transitively loaded file and observes the refresh. |
| P2-10 canary visibility | metadata-snapshot fields are required; startup runs the canary after `--log` parsing and logs a named failure. |
| P2-11 Native Assets | Windows candidate list includes `System.IO.Compression.Native.dll`; the focused test passed with `load=true` cold and warm. |
| P2-13 weak tests | replayable path asserts `REPLAYED` and exactly two executions; streaming timeout/check-parity/interleaving and disconnect-retirement tests were added. |
| S1-S14 | implemented in the simplify commit: direct frame writes/reads, unified chunk codec, pooled UTF-8 encoding, extracted `RunTextWriter.fs`, single normalizer policy, explicit suffix, unified retry condition, `new LazyPullReader`, daemon options struct, model reset helper and duplicate assertion removal. |
| R2-1 partial stderr before exit | a marker hit flushes the normalized pre-marker pending text, so `eprintf "bye"; exit 2` streams `bye`; parity with `dotnet fsi` and `--json` is tested. |
| R2-2 Windows timeout boundary | `SessionHost` stores the bare terminal message and `boundary` alone inserts one `Environment.NewLine`; the partial-line timeout test compares streamed bytes to `--json`. |
| R2-3 canary visibility | evidence/contract now state that the named failure is visible in `--log`/`FSIOND_LOG` or attached stderr, while a detached client can still observe the endpoint start timeout. |
| R2-4 unknown-key leak | `parseBatchLine` returns an owned `Buf` for the dynamic unknown-key error; `batch.zig` frees it after emitting the per-item error. |

## 9. PR #46 review fixes (R3)

- **Streaming backpressure**: `StreamSender` (new `src/fsiond/StreamSink.fs`) coalesces writes at
  line boundaries, stores frames in a bounded queue (16,384 chunks / 32 MiB), and performs all
  transport writes on one background task. `RunTextWriter` locks only for enqueue and bounded
  diagnostic copy (8 MiB once streaming starts); `SafeText`/`CompleteStreaming` no longer wait for a
  stalled pipe. The terminal `Executed` is sent only after the queue drains or is aborted, so no
  chunk can follow it. `SeamDTests` now covers a raw client that never reads a large runaway
  stream and requires timeout retirement plus a `RECOVERED` replacement run.
- **Surrogate pairs**: `StreamSender` keeps one persistent `Encoder` per stream, uses
  `flush=false` per write and `flush=true` at completion, and returns pooled buffers only after
  the background writer consumes them. The new streaming test writes `'\uD83D'` and `'\uDE00'`
  separately and requires `😀` from `dotnet fsi`, the streamed lane, and `--json`.
- **`#load` escapes**: `Prelude.graphDirectives` decodes regular-string escapes (`\"`, `\\`, `\'`,
  `\n`, `\r`, `\t`, `\b`, `\a`, `\f`, `\v`, `\uXXXX`, `\UXXXXXXXX`, `\xXX`, decimal `\ddd`)
  before resolving paths, while keeping verbatim and triple-quoted forms unchanged. The new
  LoadGraph test uses `#load "\u006cib.fsx"` and requires the edited `lib.fsx` to refresh in the
  same daemon.
- **macOS batch reconnect**: after the crash item, the next item could establish a socket while the
  old generation was still tearing down. A fresh-connection EOF was treated as terminal for a
  replayable item, and under `--no-retry` a non-replayable item could be written into that dying
  endpoint, producing an empty stdout row. The fix retries one fresh replayable EOF and, for
  non-replayable reconnects, probes the new connection with an in-band `GetStatus` before sending
  the user frame; `BatchSafetyTests` now asserts the third item has no `error` and prints
  `CONTINUED`.
- `BatchSafetyTests` also surfaces the raw per-item error on failure instead of only reporting an
  empty stdout, so the next macOS regression is diagnostic.

## 10. PR #46 review fixes (R4)

- **Prompt before stdin**: `StreamSender.Flush()` flushes staged partial output and enqueues a queue
  barrier that waits for the transport to drain; `RunTextWriter.Flush()` forwards to it. The lazy
  stdin reader flushes before its first `StdinReadRequest`, so a newline-free prompt is visible
  before the client is asked for input. A black-box test reads `PROMPT:` without a newline, supplies
  stdin, and requires `GOT:hello`.
- **Sink lifetime**: `RunStreamSink.Abort()` is idempotent with `Complete()`, closes the queue, and
  bounds the sender wait before disposing the connection. `Server.execute` calls it from `finally`,
  covering `CanceledBeforeExecution` and exceptions as well as normal terminal output.
- **Bounded stderr normalization**: `RunTextWriter` now checks the incoming slice for `\n` before
  touching `pending`, caps a pending normalized line at 4096 chars, and switches the remainder of
  that line to direct passthrough until the newline. A streaming test writes 100 KiB in 100-char
  chunks with no newline and requires exact bytes.
- **Verification**: net10.0 and net11.0 each passed 234 product and 162 harness tests; the scoped
  streaming gate passed 11 product tests. An initial full net11.0 run hit a transient
  `DropInTests` teardown `daemon status` timeout; the focused `CheckCommandTests` run and a fresh
  full net11.0 run then passed, so the failure is recorded as a flake rather than a regression.

## 11. PR #46 review fixes (R5)

- **`#I` in the load graph**: `Prelude.graphDirectives` now preserves directive order and parses
  `#I` with the same regular, verbatim, and triple-quoted literal handling as `#load`. The graph
  walker resolves each `#I` relative to its declaring file, searches the declaring directory first
  and then active include directories in order, and passes the accumulated list into nested loads.
  The new LoadGraph test uses `#I "lib"` plus `#load "dep.fsx"` and proves editing `lib/dep.fsx`
  refreshes the same warm daemon.
- **Explicit stderr flush**: `RunTextWriter.Flush()` drains the normalized `pending` line under the
  writer gate, marks the rest of that line for passthrough, then invokes the sink flush outside the
  gate. A streaming test reads `ERR-PROMPT:` before releasing the script from its wait.
- **Large stream hardening**: queue insertion now waits up to 5 s for capacity instead of failing
  immediately, the queue holds 65,536 chunks, and completion waits while queued bytes drain,
  aborting after 10 s without byte progress. `ParityTests` reports the actual fsion stderr and
  stdout preview on an exit-code mismatch. The Windows CI `large output passes through unchanged`
  failure was not reproducible in 8 focused net11.0 runs or either full local gate; the previous abort path was the
  queue-full immediate failure / 2 s no-progress cutoff, so those bounds and diagnostics are now
  hardened.
- **Verification**: net10.0 and net11.0 each passed 236 product and 162 harness tests; the scoped
  LoadGraph/Streaming/Parity/SeamD gate passed 21 product tests.

## 12. PR #46 review fixes (R6)

- **stdin detach independence**: `PullStdinStream` now owns a dedicated state lock and a
  `CancellationTokenSource` linked to the run token. `Detach()` marks the stream detached and
  cancels a pending chunk read without taking `sendGate`; the `StdinReadRequest` path checks
  detached before and after acquiring `sendGate`. Tests hold `sendGate` while `Detach()` runs and
  exercise a stalled streaming client that reads stdin before producing output; the daemon retires
  and recovers instead of deadlocking.
- **Prelude concurrency timing**: the `A2|1` failure was a test-side global side-effect race, not a
  prelude/load-graph regression. The A2 prelude's `.count` file is shared by every background
  refill; on a slow runner a bare-pool request started before the claimant registered could evict
  the warm A2 slot, or a refill could append after the claim, producing `A2|2`. The test now starts
  the bare request after `session-claim waiting`, and the prelude captures its own evaluation index
  instead of reading the global count later. A cold-created second session still reports index 2.
  Focused net11.0 repeats passed 5/5 and both full gates passed.
- **Verification**: net10.0 and net11.0 each passed 238 product and 162 harness tests; the focused
  PullStdinStream tests passed 4/4 and the PreludeConcurrency background test passed.

## 13. PR #46 review fixes (R7)

- **Byte-budget backpressure**: `StreamSender` now reserves queued bytes through a condition lock
  instead of failing when `queuedBytes + len > maxQueuedBytes`. The sender releases bytes and
  pulses waiters after every dequeued chunk; reserve waits up to the 5 s backpressure timeout,
  extends the deadline while the sender makes byte progress, and stops immediately on `Abort`,
  `Complete`, sender failure, or run-token cancellation. The completed path ignores the
  post-execution token cancellation while flushing final encoder bytes. A single chunk larger
  than the budget is allowed when the queue is empty. Focused unit tests cover a 64 KiB budget
  with a slow consumer delivering 300,000 bytes plus a terminal callback, and cancellation while
  waiting.
- **Verification**: net10.0 and net11.0 each passed 240 product and 162 harness tests; the focused
  PullStdinStream tests passed 4/4 and the PreludeConcurrency background test passed.

## 14. PR #46 review fixes (R8)

- **Directive lexical fidelity**: `Prelude.graphDirectives` now parses each prelude/load file with
  `FSharpChecker.ParseFile` and reads active `SynModuleDecl.HashDirective` entries, replacing the
  line-based scanner and its hand-written string decoder. Comments (including nested block
  comments), string literals, inactive `#if` branches, and escape decoding are handled by FCS, so
  only directives FSI would execute participate in the graph. Load and include values retain their
  source order, empty values stay ignored, and `#r` remains NuGetCache's responsibility.
- **Regression coverage**: `LoadGraphTests` covers a multiline block-commented `#I "decoy"` before
  active `#I "actual"` and `#load "dep.fsx"` (editing `actual/dep.fsx` refreshes; `decoy/dep.fsx`
  is ignored), plus nested-block and multiline triple-quoted decoys. Both focused suites passed
  8/8 on net10.0 and net11.0.
- **Verification**: net10.0 and net11.0 each passed 242 product and 162 harness tests; the read of
  `IsolationTests`' single-producer test found no Goal 0014 dependency: its 60 s `awaitCondition`
  waits on a pre-existing replenishment scheduling race, and the changed prelude hashing adds only
  a parse of the prelude graph.

## 15. PR #46 review fixes (R9)

- **Progress-based completion drain**: `StreamSender.Complete` no longer enforces a fixed 60 s
  wall-clock cap. It polls the sender in short slices and resets `lastProgress` whenever
  `queuedBytes` changes; completion aborts only after `noProgressTimeoutMs` without progress
  (default 10 s), or when the sender faults/exits, and still runs the terminal callback after the
  queue drains. `noProgressTimeoutMs` is injectable for focused tests.
- **Regression coverage**: `StreamingTests` adds a 300,000-byte slow-consumer case (50 ms per
  chunk, 150 ms no-progress window, >400 ms total drain) that receives every byte and the terminal
  callback, and a stalled-consumer case that aborts in 211 ms with no terminal callback.
- **Verification**: net11.0 gate passed 244 product and 162 harness tests. net10.0 product tests
  passed 242/244, 243/244, and 243/244 across three attempts; failures were the unrelated
  `IsolationTests` LOH handle-reuse and `SeamDTests` batch-log timing flakes (focused reruns
  passed), while both new completion tests passed. No Goal 0014 code path is involved.

## 16. PR #46 review fixes (R10)

- **Sibling include accumulation**: `Prelude.graphHashOf` now keeps one ordered include list for
  the whole DFS. Every active `#I` is resolved relative to its declaring file, deduplicated by
  canonical path, and appended immediately, so a later sibling `#load` resolves against include
  directories declared by an earlier loaded file, matching FSI's `ScriptClosure` order.
- **Regression coverage**: `LoadGraphTests` adds a prelude that loads `setup.fsx` (`#I "lib"`)
  followed by `consumer.fsx` (`#load "dep.fsx"`), where `dep.fsx` exists only under `lib`; editing
  `lib/dep.fsx` refreshes the warm pool without replacing the daemon.
- **Verification**: net11.0 gate passed 8/8 with 245 product and 162 harness tests; focused
  net10.0 `LoadGraphTests` plus `StreamingTests` passed 25/25.

## 17. Caveats

- The black-box kill test intentionally terminates the test's own `fsiond` with
  `Process.GetCurrentProcess().Kill()` inside the script; it never kills processes by name.
- `outcomeUnknown` is an honest uncertainty category, not exactly-once delivery; the README and
  contract state that side effects may already have happened.
- The Native Assets test proves cache-hit layout preservation and actual host native loading, not
  every RID-specific loader path; cross-OS coverage comes from the 3-OS gate running the same test.
