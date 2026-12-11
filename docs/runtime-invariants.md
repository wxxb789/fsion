# Fsion Runtime Invariants

Subsystem-level protocol, daemon, pool, prelude, NuGet cache, timeout, stdin, and benchmark invariants. Load this file before modifying `src/Fsion.Protocol`, `src/fsion-client`, `src/fsiond`, `bench/`, or `tests/Fsion.Tests`.

For physical constraints and explicit non-goals, see [docs/core-design.md](core-design.md). For historical goal contracts and measured evidence, see [docs/goals/README.md](goals/README.md) and [docs/evidence/](evidence/).

## 1. Wire Protocol & IPC Trust Boundary

- **Protocol version (`src/Fsion.Protocol/Protocol.fs`)**: current `ProtocolVersion = 7` (`fsion-client` injects `p7-<tfm>-<mvid8>` via `build.fsx`).
  - `defaultEndpointName ()` embeds TFM + `buildFingerprint` so `net10.0` / `net11.0` and upgraded binaries isolate cleanly.
  - Control frames (`GetStatus`, `Shutdown`, `Status`, `ShuttingDown`, `Failure`) decode regardless of wire version so `daemon status`/`stop`/`restart` work across version skew.
  - Key fields: `ExecuteRequest` carries `Mode`, `Source`, `WorkingDirectory`, `Args`, `Environment` (full client snapshot), `IncludeDiagnostics`, `SessionId`, `Reset`, `TimeoutMs`, `PreludePath`, `NoPrelude`; `ExecutionResult` carries `TimedOut`; `MetricsInfo` carries `NamedSessions`, `PoolTarget` (per retained tag), and `PoolWarm` (aggregate).
  - Pull-on-read `stdin` framing: `Response.StdinReadRequest(maxBytes)` (`17uy`) and `Request.StdinChunk(data, eof)` (`6uy`).
- **Endpoint naming & ownership (`src/Fsion.Protocol/Ipc.fs`, `src/fsion-client/main.zig`, `src/fsiond/Program.fs`)**:
  - Windows Named Pipe names (`--pipe` / `FSION_PIPE`) must be single-segment names without `\` or `/`; both `resolveEndpoint` (client) and `validateEndpointName` (protocol) enforce this at connect/listen time.
  - Windows named pipes enforce `PipeOptions.CurrentUserOnly`. Endpoint ownership uses a named `Semaphore` (`Local\fsion-endpoint-<name>`, count `1`, acquired via `WaitOne` and released in `Server.stop`), not a `Mutex`, because `daemon stop`/`restart` and wedged-drain release ownership from the connection-handler thread before the exiting process tears down; `WaitOne` timeout means another daemon owns the endpoint.
  - POSIX sockets use `0700` per-uid directories, `0600` sockets, `flock` ownership lockfiles, and `setsid()` session detachment.
- **Detached daemon spawn (`Ipc.spawnDetached`, `src/fsion-client/win32.zig`)**:
  - Windows spawns `fsiond` via Win32 `CreateProcessW` with `bInheritHandles=false` and `CREATE_NO_WINDOW | DETACHED_PROCESS` (shared across auto-start and wedged drain-and-respawn). Do not use `Process.Start` on Windows: it sets `bInheritHandles=TRUE`, leaking redirected `stdout`/`stderr` pipe write ends so caller `ReadToEnd`/`capture_output` blocks until `fsiond` exits.
- **Client CLI & `--json`**:
  - Default mode is raw stream and exit-code passthrough. `--json` emits one `Utf8JsonWriter`-compatible JSON document (`exitCode`, `stdout`, `stderr`, `timedOut`, `elapsedMs`, `diagnostics[]`).
  - `--no-daemon` is a strict process-isolation lane: it always spawns a private one-shot `fsiond` on a fresh random endpoint, rejects an explicit `--pipe`, and refuses to start when the chosen one-shot endpoint is already served (env `FSION_PIPE` is ignored for one-shots; `FSION_ONESHOT_PIPE` is the test-only endpoint override). A rejected one-shot starts no daemon and never joins the shared daemon.
  - Client `--pool-size <n>` (env `FSION_POOL_SIZE`, default `4`; `0` disables warm sessions so every run claims cold) resolves like `--idle-ttl`/`--session-ttl` and passes through to auto-start, `daemon start|restart`, `--no-daemon`, and drain-and-respawn.

## 2. Session Pool, Evaluation & Process-State Isolation

- **Console routing (`src/fsiond/Ambient.fs`)**:
  - Install `AsyncLocal`-routed `Console.Out`/`Console.Error`/`Console.In` once at daemon startup; each run binds per-run `StringWriter`s in the ambient context. Never call `Console.SetOut`/`SetError` per run on a shared session.
- **Daemon log isolation (`src/fsiond/Log.fs`)**:
  - `Log` binds `Console.OpenStandardError()` once (`Log.initialize ()`, before `Ambient.install ()`) and never reads `Console.Error`, so daemon `[info]`/`[error]` records can never reach a run's captured `stderr`.
  - `--log` / `FSIOND_LOG` plumbing routes NuGet cache and resolution diagnostics to that file; a detached daemon without a log writes to the OS stderr handle (NUL).
- **ProcessStateGate (`src/fsiond/ProcessStateGate.fs`)**:
  - Same-cwd, same-environment turns share a `ProcessStateGate` epoch. Different epochs serialize with fair FIFO turn ordering, honoring disconnect cancellation and `--timeout`.
  - Reconciles changed environment keys at the next epoch instead of restoring the baseline on every reply; the final turn restores daemon cwd before replying.
  - Detects nested same-daemon conflicting-epoch calls via `FSION_ACTIVE_ENDPOINT` / `FSION_ACTIVE_RUN_ID`.
- **Shared-reactor isolation contract (`src/fsiond/GlobalHooks.fs`, `RuntimeGuards.fs`, `HandleTracker.fs`)**:
  - The trusted fast lane runs same-user, cooperating scripts in one `fsiond` process. It isolates FSI bindings, per-run ambient streams, cwd/env epochs, culture/trace state and observable process-wide handler registrations; it is not a sandbox for arbitrary .NET code.
  - Not rollbackable in-process: assemblies loaded into the non-collectible default `AssemblyLoadContext` (including script `#r`/`Assembly.LoadFrom` user DLLs), native libraries and P/Invoke static state, unjoined background `Thread`/`Timer`/`ThreadPool` work, and process-wide service mutations. Package and prelude code shares these limits.
  - Every session records the process-wide delegates added between session creation and prelude completion (`SessionHandlers`, 13 sites: `AppContext` first-chance/unhandled, `AppDomain` process-exit/domain-unload, `TaskScheduler` unobserved, `Console` cancel, static `AssemblyLoadContext` load/type/resource/assembly-resolve, `Default` resolving/resolving-unmanaged/unloading). Add/remove go through the public `EventInfo` accessors (AppDomain/ALC/TaskScheduler/Console) so BCL event locks and `Console.CancelKeyPress` signal registrations stay synchronized; only invocation-list reads use the private backing fields.
  - Turns detach delegates whose **method or target chain** belongs to one of the session's collectible `FSI-ASSEMBLY` dynamic assemblies (module-version-id identity, because FSI's `DynamicAssemblies` wrappers are not reference-identical), walking wrapped delegate targets up to four levels so `Delegate.CreateDelegate`/curried closures cannot bypass ownership. Recorded session handlers are exempt, and duplicate subscriptions are treated as a multiset, never a set.
  - Concurrent turns and warm replenishment stay safe: every session registers its live dynamic assemblies and handler set, so a sibling turn's owned hooks are expected rather than drift. Named sessions with attached script handlers run under an exclusive hook-isolation lock; handler-free named turns and stateless turns share the read side, preserving same-epoch concurrency.
  - After detachment the reactor checks for foreign delegate additions (excluding registrations whose every owning assembly is a trusted runtime/compiler host assembly) and for removal of host/FCS handlers. Detected drift, an untrusted non-collectible assembly loaded during evaluation (any ALC, including individual `Assembly.Load(byte[])` contexts; fsion-resolved NuGet/prelude paths and the NuGet package/cache roots are exempt per turn), or a wedged evaluation retires the generation: the real run outcome is preserved, admission stops, a fresh generation respawns, and named sessions report generation loss until `--reset`.
- **File-mode evaluation (`src/fsiond/FsiEvaluator.fs`)**:
  - Reads UTF-8 source directly and evaluates through `EvalInteraction(chunk, sourcePath)` using FCS `FSharpSourceTokenizer` to split top-level `;;` interactions with exact line/column preservation and Windows `file.fsx(line,col): ` diagnostic-header normalization (avoiding `EvalScript`'s ~25–30 ms synthetic `#load` wrapper).
  - User source is never rewritten: no synthetic `()` suffix, no compiler-directive pre-pass. A trailing `exit <n>` typechecks because the prelude `exit` unifies with `Microsoft.FSharp.Core.Operators.exit` (`DefaultsTo(0, obj)`).
  - `--json` diagnostics come from one typecheck-only `EvalInteractionNonThrowing` pass over the failing chunk: no code generation or user code runs, `#load`/`#I`/`#cd` are processed and loaded bindings resolve against the same committed state, and the interaction state and directory are restored afterwards (FS0971, the IL-generation artifact of skipping codegen, is dropped). A chunk that typechecks cleanly failed at runtime and reports no diagnostics, so compile failures keep FCS's own `FS0078`/`FS0001` codes unchanged and missing top-level files and `#load` targets report `FS0078` exactly once.
  - `Settings` disables `ShowDeclarationValues`, `ShowIEnumerable`, and `ShowProperties` (skipping per-binding reflection formatting).
  - `CompilerDirectory` skips redundant `#cd` interactions (invalidated on `#cd`/`#silentCd`/`#load`).
- **Warm pool replenishment & oneshot (`src/fsiond/SessionPool.fs`, `src/fsiond/SessionHost.fs`)**:
  - Default watermark is `DefaultPoolSize = 4` per retained prelude; `0` disables warm pooling.
  - Marks `slot.Publishing = true` under `creationGate` before releasing the gate for live tag hashing and enqueueing; empty-pool claimants recheck `slot.Warm.Count > 0 || slot.Publishing` after acquiring `creationGate`.
  - Oneshot (`--no-daemon`) bypasses the replenisher and creates only its requested session.
  - Background refill requires 250 ms quiet and no waiting claimant, except explicit warmup (`WarmupWaiters > 0` bypasses the 250 ms quiet window and gets priority).
- **Retained prelude pools**:
  - `SessionHost` retains two recent prelude specs, protecting any pool with active foreground or background `Claimers > 0` from eviction and preferring non-`desiredSpec` candidates when trimming.
  - Re-verifies pool retention atomically when incrementing `Claimers` in `replenish`; keeps all `tagOfSpec` file hashing outside `creationGate`; refreshes `slot.Tag` atomically under `creationGate` to `warm.Prelude` on replenishment so concurrent edits still hand off to queued claimants.
  - `EnsureWarm`'s `waitForWarm` requires `slot.Tag = expectedTag` and fails fast if the file changes again mid-warmup so a stale in-flight build neither reports false success nor stalls for 60 s.
  - Re-hashes non-full, failed, and `WarmupWaiters > 0` retained pools outside `creationGate` (auto-recovering fixed preludes in the background), then rechecks the 250 ms quiet window.
  - File-prelude creation serializes exclusively through `ProcessStateGate` (`activeRuns = 0 && activeFilePreludes = 0`; `TryEnterFilePrelude` on background refill; cold claims release `creationGate` before `EnterFilePreludeBlocking`; restores `daemonDirectory` + `daemonBaseline` before every file prelude and verifies live `Directory.GetCurrentDirectory()` in `Enter`).
  - `--pool-size 0` `warmup` probes and failed prelude creations in `claimSession`, `replenish`, and `EnsureWarm` release both `creationGate` and `ExitFilePrelude` before calling `releaseSession` / `enqueueCleanupAndDrainIfCapped`. Creation failures bind to the exact evaluated `Tag` (`PreludeEvaluationFailure`).

## 3. Handle Release, Cleanup & Memory Hygiene

- **Stateless turn cleanup (`src/fsiond/HandleTracker.fs`, `src/fsiond/RuntimeGuards.fs`, `src/fsiond/SessionLifecycle.fs`, `src/fsiond/SessionHost.fs`)**:
  - Stateless runs exit `ProcessStateGate` in an inner `finally` before `SessionCleaner.ReleaseAfterRun`/`Release` runs in the outermost `finally` (covering `Enter` failures and completing before replying).
  - Turn end detaches the session's script-owned process-wide delegates (`FsiEvaluator.removeOwnedHandlers`) before release, so handlers can never fire in a later run or pin the collectible `FSI-ASSEMBLY`. `SessionCleaner` removes the session's recorded FCS/prelude handlers and unregisters them atomically with drift detection.
  - Clears script statics and waits for transient finalizers before replying: disposes direct top-level reference `IDisposable` bindings and resets all non-`initonly` static reference and value-type fields (`RuntimeHelpers.GetUninitializedObject` / `null` in `clearScriptStatics`, never invoking custom struct parameterless constructors) so `IDisposable` handles nested inside `[<Struct>]` records/tuples/arrays finalize and unlock deterministically without traversing shared BCL value-type internals.
  - Sweeps through the oldest generation the script could have reached, escalating on racing collections and escalating to Gen-2 whenever an exact newly opened regular disk file handle survives the Gen-0/Gen-1 sweep:
    - Windows: `NtQueryInformationProcess(ProcessHandleInformation)` + `(HandleValue, dwVolumeSerialNumber, FileIndex)` via `GetFileInformationByHandle`, escalating conservatively when any pre-existing regular file handle is absent from the exact runtime baseline (captured at startup, builtin warmup, and `AppDomain.CurrentDomain.AssemblyLoad`) or when multiple handles target the same `(dwVolumeSerialNumber, FileIndex)`. Never rely on net `GetProcessHandleCount` or NT `GrantedAccess`/`PointerCount` fields.
    - POSIX: `/proc/self/fd` or `/dev/fd` with conservative escalation on unresolved non-stdio FDs.
- **Deferred unload & backpressure**:
  - FCS detachment is serialized by `creationGate`; full collectible unload (`GC.Collect(2)`) defers onto `pendingCleanups`, draining after 500 ms quiet with no waiting claimant or when 16 sessions are pending. Background creation failures and expired named sessions use the same deferred cleanup path.
  - `releasedSessions` holds a `WeakReference` to each disposed `FsiEvaluationSession` and to every `IsCollectible` assembly in its `DynamicAssemblies`. Do not use `AssemblyLoadContext.GetLoadContext` for this probe: FSI's collectible dynamic assembly reports the default context, only `Assembly.IsCollectible` and the module version id are meaningful.
  - `prepareCleanupWork` (`clearScriptStatics` + `IDisposable.Dispose()`) runs outside `cleanupBackpressureGate` so a slow script `Dispose()` never blocks unrelated turns.
  - Holds `cleanupBackpressureGate` across the `creationGate` drain when `pendingCleanups.Count >= 15` so `pendingCleanups.Count` never exceeds `16`, while running two-phase quiet-gated `completeUnloadSweep` (`GC.Collect(2)` + `WaitForPendingFinalizers()`, re-checking `IsQuiet 500L` before the second `GC.Collect(2)` + `releasedGate`-locked `drainReleasedSessions ()`) outside both `ProcessStateGate` and `creationGate` (unless forced by the 16-item cap or `Metrics`).
  - `GetMetrics` is the explicit collection barrier and black-box pool/unload probe.
- **Idle memory trimming (`fsiond.fsproj`, `src/fsiond/SessionLifecycle.fs`)**:
  - `fsiond.fsproj` sets `System.GC.ConserveMemory = 5` and `GarbageCollectionAdaptationMode = 1`.
  - Windows compacts LOH (`CompactOnce`) and trims idle working set via `EmptyWorkingSet` after `FSION_TRIM_IDLE_MINUTES` (default `5` min, `0` disables), avoiding LOH compaction stalls during short 500 ms quiet windows.

## 4. Named Sessions, Timeouts & Fault Containment

- **Named sessions (`--session <id>`, `src/fsiond/SessionLifecycle.fs`, `src/fsiond/SessionHost.fs`, `src/fsiond/Server.fs`)**:
  - Stored in `Dictionary<string, NamedSessionEntry>` under one lock; each entry has its own `SemaphoreSlim(1,1)` gate and prelude state. Resolve/claim named-session pools after acquiring `entry.Gate` so queued `--reset` turns never use an evicted pool.
  - Named turns skip `SessionCleaner.Release` on normal return so bindings persist; `--reset` disposes synchronously via `SessionCleaner.Release`; background TTL sweeper enqueues onto `SessionCleaner.EnqueueAndDrainIfCapped`.
  - Script-added process-wide delegates are suspended into `entry.SavedHandlers` when a named turn ends and re-attached only while that session's own turn is admitted, so they persist across its turns but never fire in an unrelated stateless or named run. `--reset`, TTL eviction and session replacement drop the saved set.
  - Idle TTL: `--session-ttl <minutes>` / `FSION_SESSION_TTL_MINUTES` (default `15` min; sweep interval `max(250, min(5000, ttl/4))` ms). `--no-daemon` cannot be combined with `--session`.
  - Generation tombstones persist across daemon restarts so restarted daemons report explicit session-lost errors until `--reset`. They live under `Ipc.runtimeStateDirectory ()` (`<0700 uid runtime dir>/sessions/<endpointHash>` on POSIX, `%LOCALAPPDATA%\fsion\sessions\<SID>\<endpointHash>` on Windows); the endpoint hash lowercases Windows pipe identities, the directory is created lazily on the first write, and POSIX directories are re-verified with `statx`/`lstat` (`uid == geteuid`, no symlink, mode `0700`) before use. `.gen` files older than `max(session TTL, 24 h)` are pruned at endpoint startup; explicit `Shutdown` (`daemon stop`) deletes the endpoint's tombstones, while wedged/tainted respawns preserve them so the replacement generation reports the loss. Tombstone I/O failures are logged to daemon stderr instead of being swallowed.
- **Cooperative cancellation & timeout (`SessionHost.Execute`, `Server.fs`)**:
  - Every run gets a per-invocation `CancellationTokenSource` exposed as `fsionFsiState.CancellationToken` and passed to `EvalInteraction(..., cancellationToken = ...)` (FCS has no token overload on `EvalScript`). Never swap or cancel process-global `Async.DefaultCancellationToken`; cooperative scripts pass `fsionFsiState.CancellationToken` explicitly.
  - Session acquisition (cold claim or named entry first claim) happens before arming the `--timeout` timer (started immediately before `evaluate`); a busy named session's gate wait is bounded by the remaining deadline (`124`/`TimedOut`/`Wedged = false`); `creationGate.Wait(disconnectToken)` / gate waits abort disconnected acquisitions in place.
  - Evaluation runs on a dedicated `LongRunning` task and waits `1500 ms` past cancellation for cooperative return (`exitCode = 124`, `TimedOut = true`, stderr `fsion: script timed out after <ms> ms`, daemon stays alive).
  - Client `receive.Wait` is only a last-resort net (`timeoutMs + 30000` ms cushion); if `fsiond` closes the connection without a frame (`daemon stop` / crash), `NoResponse` surfaces as exit `1` (`fsiond closed the connection without a response`), never masked as a timeout.
- **Wedged drain-and-respawn (`Server.handleConnection`)**:
  - Only a run that entered evaluation (`evaluationStarted` set before `evaluate`, reset in `finally`) and still runs after the 1500 ms grace window is wedged.
  - `Server.fs` uses atomic `Interlocked`/`Volatile` counters and non-collateral draining for both wedged and tainted reports (`ExecutionReport.Wedged`/`.Tainted`): stops the listener, releases endpoint ownership immediately, sends the preserved run outcome, spawns a replacement generation via `Ipc.spawnDetached` (skipped for `--no-daemon`, passing `--pool-size` and resolved prelude), and lets healthy sibling turns finish up to 60 s before hard `Process.Kill` backstop. Taint sources are the shared-reactor drift/ALC detectors above; a cooperative timeout is not taint.

## 5. Prelude & Cached NuGet Directives

- **Prelude resolution (`src/Fsion.Protocol/Prelude.fs`, `src/fsiond/Prelude.fs`)**:
  - Shared `FSION_PRELUDE` / `FSION_CONFIG_DIR` / `FSION_CACHE_DIR` helpers live in `Fsion.Protocol/Prelude.fs`; `fsiond/Prelude.fs` owns `Spec` (`Bare | Builtin | File path`) and `Tag` (`Bare | Builtin | File(path, SHA-256)`). Normalize every path with `Path.GetFullPath` at the spec/tag boundary (`Spec`/`Tag` equality is string equality).
  - Daemon-backed runs without explicit `--prelude`/`FSION_PRELUDE`: `fsion` resolves explicit `FSION_CONFIG_DIR` locally (matching `warmup` including Windows per-drive state, passing `--builtin-prelude` on auto-start if no caller-side file resolved) and otherwise sends `PreludePath = None` so `fsiond` resolves any implicit user `prelude.fsx` from `request.Environment` + startup-cached OS home (`~/Library/Application Support/fsion/prelude.fsx` on macOS, rooted `XDG_CONFIG_HOME` else `~/.config/fsion/prelude.fsx` on Linux when the resolved base config dir exists—never falling back to `./fsion/prelude.fsx` in `cwd`—and `SpecialFolder.ApplicationData` on Windows). `warmup` resolves client-side so `Ping(None, false)` always targets `Spec.Builtin`.
  - Client flags `--prelude <path>` and `--no-prelude` are mutually exclusive. Daemon accepts `--prelude <path>`, `--no-prelude`, `--builtin-prelude` (used by wedged-respawn when `DesiredSpec = Spec.Builtin` so startup `FSION_PRELUDE` does not override it), plus `FSION_PRELUDE` fallback.
- **Prelude evaluation**:
  - Default sessions evaluate one combined interaction: infrastructure prelude (`fsionFsiState`, `exit` shadowing) + built-in `module Fsion` (`cwd`, `path`, `env`, `envOr`, `readText`, `writeText`, `json`), keeping one `FSI-ASSEMBLY` per default session.
  - `--no-prelude` evaluates only the infrastructure prelude.
  - A user `prelude.fsx` is evaluated as an interaction from its own directory after the built-in module (FSI `EvalScript` bindings do not survive into later interactions).
- **NuGet directive cache (`src/fsiond/NugetCache.fs`)**:
  - Extracts active top-level `#r "nuget: ..."` directives (case-sensitive `#r`, anonymous module only) from the official FCS syntax tree (`FSharpChecker.ParseFile` with `INTERACTIVE` defines) and only rewrites a leading, unconditional run of them; every other case is left to FSI's own resolution rather than a private scanner.
  - Keys a JSON cache under `FSION_CACHE_DIR` (default `%LOCALAPPDATA%/fsion/nuget-cache`, `$XDG_CACHE_HOME/fsion/nuget-cache` elsewhere) by `(TFM, RID, normalized directives, nuget.config fingerprint)`.
  - Resolves misses via `FSharp.Compiler.DependencyManager.DependencyProvider`; feeds hits as `#r`/`#I` lines and blanks each matched directive range in place with spaces (newlines and columns preserved). User preludes go through the same path during session creation.
  - Known limit: native library probing on cache hits is registered as `#I` directories; a package with native assets is code-reviewed, not black-box tested.

## 6. Piped Stdin, Caught-Exit & Global State Guards

- **Pull-on-read `stdin` (`src/fsiond/Server.fs`, `src/fsion-client/`)**:
  - `PullStdinStream` on the daemon pulls chunks on demand via `StdinReadRequest`/`StdinChunk` in `file` and `-e` modes. Scripts that do not read `stdin` pay zero extra IPC round-trips and never block on unclosed pipes.
- **Caught-`exit` parity (`src/fsiond/FsiEvaluator.fs`, `src/fsiond/SessionHost.fs`)**:
  - Shadowed `exit` records the first exit code and writes an internal `exitMarker` to both `Out` and `Error`; `evaluate` truncates both streams at the marker and returns the first exit code on both normal return and `FsiCompilationException` (zero marker leakage). Note: unlike hard OS `exit`, managed `finally`/`use` blocks may still run during unwind.
- **Post-run global state guards (`src/fsiond/Ambient.fs`, `src/fsiond/RuntimeGuards.fs`, `src/fsiond/GlobalHooks.fs`)**:
  - `Ambient.ensureInstalled ()` restores `Console.Out`/`Error`/`In`; `captureGlobalState`/`restoreGlobalState` restore `CultureInfo` and `Trace.Listeners` only.
  - Never diff whole event sets against a fixed baseline or overwrite an event field wholesale: FCS registers per-session `ProcessExit`/`ResolvingUnmanagedDll` handlers that live sessions still need, and concurrent turns register their own delegates. Ownership is per session (`SessionHandlers`), attribution is by collectible assembly/MVID, and anything unowned is reported as drift and retires the generation instead of being silently removed.

## 7. Benchmark & Packaging Conventions

- **Benchmark harness (`bench/run-bench.py`, `bench/workloads.py`, `bench/data.json`)**:
  - Renders fresh F#/TS/JS/Python source per round from a per-invocation salt + round index, runs runners interleaved with per-round rotation, and records timings only when every runner exits 0 with byte-identical stdout.
  - Exercises default config resolution: unsets `FSION_CONFIG_DIR` and `FSION_PRELUDE`, sets empty `XDG_CONFIG_HOME` on POSIX, verifies via `SHGetKnownFolderPath(FOLDERID_RoamingAppData)` that no `Roaming\fsion\prelude.fsx` exists on Windows, and assigns a unique `FSION_PIPE`.
  - Default binaries are the gate-published client and built daemon; set `FSION_BINARY` and `FSIOND_PATH` to packaged executables to measure a bundle. Keep the repo-local `bench/.work/run-<salt>` carrier (`%TEMP%` on this host makes `bun` ~2x slower).
  - Flags: `--require-ac07` exits 1 on AC-07 threshold failure; `--require-goal0006` exits 1 on any Goal 0006 threshold failure (requires `hello`, `typical`, `diverse`, >= 30 rounds, and `fsion`, `dotnet-fsi`, `bun`). Keep default-config, diverse, and zero-gap burst measurements separate from logged phase probes.
  - Historical baseline (`docs/evidence/0005-benchmark-report.md`, `0005-benchmark-results.json`, `0006-evidence.md`): keep historical `0005` records unchanged (except owner-authorized privacy/security redaction preserving benchmark numbers verbatim).
- **CI (`.github/workflows/ci.yml`)**:
  - Runs 3-OS (`windows-latest`, `macos-latest`, `ubuntu-latest`) x 2-TFM (`net10.0`, `net11.0`) gate (`--filter "Category!=Perf"`) + `net10.0` host packaging + artifact upload, installing `10.0.x` + `11.0.x` .NET SDKs and Zig `0.17.1`.
