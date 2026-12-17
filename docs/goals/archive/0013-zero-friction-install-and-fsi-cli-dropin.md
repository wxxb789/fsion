# Goal 0013 — Zero-friction install and `dotnet fsi` CLI drop-in

Status: Active

Prerequisite: `main` @ `7188199` (Goal 0012 merged).

## Purpose

Make a freshly downloaded `fsion` usable without a source checkout, a repository-relative
`cwd`, or an environment variable: the host bundle must run from its own archive directory,
follow POSIX symlinks to its real install location, roll forward to newer installed .NET
majors, and be installable through `mise`, release archives, verified installer scripts, and a
pinned composite GitHub Action. At the same time, close the two largest day-to-day CLI gaps
for agent and human use: accept `dotnet fsi` scripting conventions (`--`, `--exec`, `--quiet`,
`--nologo`, `-d:`/`--define:` with `#if` parity) and add a non-executing `fsion --check
[--json]` typecheck lane plus lightweight `daemon status --json` / `daemon doctor`
introspection that never triggers pool refill or a forced GC.

Read [Core Design](../../core-design.md), [Runtime Invariants](../../runtime-invariants.md),
[Converged Specification](../../specs/2026-11-22-fsion-core-design.md), and the repository /
goal agent instructions. Preserve the zero-CRT Zig client, 100% F# daemon, private IPC,
hot-path latency budget, existing public semantics, repository gate, archived contracts and
historical evidence. This goal is implementation work, not a protocol or formal-model goal.

## Scope

### 1. Installation, symlink resolution, runtime roll-forward and packaging

- **POSIX sibling daemon discovery through symlinks**: `src/fsion-client/posix.zig` must resolve
  the real executable path before looking for sibling `fsiond`. Linux keeps `/proc/self/exe`,
  whose kernel-provided target is already the real file, and falls back to failing closed when
  `/proc` is unavailable. macOS resolves `_NSGetExecutablePath` through `realpath(3)` (the client
  links libc on macOS). A symlinked `fsion` in a separate directory must find `fsiond` next to
  its real target and run a script cleanly. Windows behavior is unchanged; the black-box symlink
  test is POSIX-only because creating Windows symlinks requires elevation, and a junction never
  needed path resolution to find a sibling in the same directory.
- **Runtime roll-forward**: `src/fsiond/fsiond.fsproj` sets
  `<RollForward>Major</RollForward>`, so a `net10.0` release bundle uses .NET 10 when that major
  is installed and otherwise rolls forward to the next installed major (including a host that
  installed only .NET 11). The packaged `fsiond.runtimeconfig.json` must contain
  `"rollForward": "Major"`, and the `net10.0` gate leg must observe a daemon on the test host's
  target major rather than an unconditional jump to the newest major.
- **Real-archive smoke test**: `.harness/Package.fs` extracts the archive it actually produced
  (`.zip` on Windows, `.tar.gz` elsewhere) into a fresh temporary directory outside the
  repository and runs `fsion` from an unrelated working directory with no `FSIOND_PATH`, no
  repository path dependency, and no Zig toolchain dependency. Runtime-only BCL execution checks
  (warmup, script file, `Fsion` helpers, exit-code passthrough, `--json` diagnostics, daemon
  stop/status, `--check`) are mandatory and never depend on network access. The cold
  `#r "nuget: ..."` package path runs as a separate, explicitly opted-in smoke phase
  (`FSION_PACKAGE_NUGET_SMOKE=1`) so an offline host cannot fail the runtime-only proof.
- **Release assets**: `.harness/Package.fs`, `.harness/Client.fs`, `.github/workflows/release.yml`
  and `.github/workflows/ci.yml` support `win-arm64` and `linux-arm64` in addition to the host
  RIDs. The Zig client cross-compiles to `aarch64-windows` / `aarch64-linux`; `dotnet publish`
  targets the matching RID with ReadyToRun disabled for cross-architecture legs. Cross-arch
  bundles are archived (not executed) on the host; the host bundle keeps the ReadyToRun +
  smoke-test path. All archives land in `artifacts/package/` and flow into
  `SHA256SUMS.txt` and the release upload. Archive names keep the canonical RID
  (`fsion-win-x64-net10.0.zip`, `fsion-linux-arm64-net10.0.tar.gz`,
  `fsion-osx-arm64-net10.0.tar.gz`) with `fsion`/`fsiond` at the archive root. Both mise
  (`win`, `osx`, `linux`, `x64`, `arm64`) and the already-published v0.2.0 assets use these
  names, so `mise use github:wxxb789/fsion` autodetects current and pinned releases.
- **Verified installers and Action**: `scripts/install.sh` (Linux/macOS, `curl`/`wget`) and
  `scripts/install.ps1` (Windows PowerShell) download the matching archive and
  `SHA256SUMS.txt` from the repository's GitHub Releases, verify SHA-256 before extraction,
  install `fsion` plus sibling `fsiond` into a per-version directory, and make `fsion` runnable
  from `PATH` (symlink plus a printed `PATH` line on POSIX; user-`PATH` update on Windows).
  `.github/actions/setup-fsion/action.yml` is a composite action, callable as
  `wxxb789/fsion/.github/actions/setup-fsion@<pinned-sha>`, that resolves the release by tag or
  latest, downloads and verifies `SHA256SUMS.txt`, extracts, and appends the install directory
  to `GITHUB_PATH`. Documentation states the exact `mise use github:wxxb789/fsion` invocation.

### 2. `dotnet fsi` scripting compatibility

- `src/fsion-client/cli.zig` accepts `--` before the script path (`fsion -- script.fsx arg1`)
  and anywhere in the script arguments (`fsion script.fsx a -- b`, whose first `--` is stripped
  so `fsi.CommandLineArgs` matches `dotnet fsi`), plus `--exec`, `--quiet`, and `--nologo` as
  accepted no-ops whose semantics `fsion` already provides (no banner, script mode, quiet
  output).
- `-d:<SYMBOL>` and `--define:<SYMBOL>` are repeatable and forwarded to the daemon. The daemon
  applies them to the warm session's compiler configuration for the duration of the run
  (execution and `--check`), restores the previous defines afterwards, and never lets one run's
  defines leak into another run on the same daemon. `#if SYMBOL` branches must match
  `dotnet fsi -d:SYMBOL` for both a stateless pool session and a named session.

### 3. `fsion --check` and daemon introspection

- `fsion --check [--json] <script.fsx>` (also `-e`) performs a pure typecheck through the
  existing `RuntimeGuards.tryRunTypecheckOnly` seam: no top-level user code executes, no user
  stdout/stderr is emitted, and the warm session's committed interaction state and compiler
  directory are restored. Exit `0` on a clean typecheck; exit `1` on syntax/type errors with
  `file(line,col): error FSxxxx: message` diagnostics on plain stderr and the existing
  `diagnostics[]` JSON schema under `--json` (`code`, `number`, `severity`, `message`, `file`,
  `startLine`, `startColumn`, `endLine`, `endColumn`). `-d:` defines affect `#if` in `--check`.
  `--check` rejects `--reset`; a leading `#r "nuget:"` reference block is still restored and
  loaded so the typecheck sees the real API (a cold cache may touch network/disk), and a clean
  check does not increment the daemon's `executed` counter.
- `fsion daemon status --json` emits one document with `running`, `endpoint`, `pid`,
  `uptimeMs`, `idleMs`, `executed`, `warm`, `protocolVersion`, `targetFramework`,
  `buildFingerprint`, `poolSize`, `idleTtlMinutes`, `sessionTtlMinutes`, `generationId`
  (`{"running":false,"endpoint":...}` when absent).
- `fsion daemon doctor [--json]` reports the `fsion` real path, the resolved sibling `fsiond`
  path and its existence plus whether it came from `FSIOND_PATH` or the sibling rule, the
  resolved endpoint, daemon reachability and live status, the daemon's
  `fsiond.runtimeconfig.json` `tfm` / framework version / `rollForward`, the resolved prelude
  path and its existence, and the cache/config directory paths. It must never print arbitrary
  environment values; only `FSION_PIPE` (endpoint), `FSION_PRELUDE`/`FSION_CONFIG_DIR`/
  `FSION_CACHE_DIR` (paths) and booleans are exposed. Exit `0` when an `fsiond` binary resolves,
  `1` when the install is broken; a stopped daemon is reported, not treated as an error.
- Both commands are lightweight: they read `hooks.Status` / atomic counters only. They must
  never call `SessionHost.Metrics()` (`AwaitAllPoolsWarm`, `DrainBlocking`, forced GC).

### 4. Documentation

`README.md` leads with its positioning line, verified prebuilt installation methods, and a
three-line quick start; source builds move lower. It states honestly that (a) `batch` can
report an uncertain outcome if a reused keep-alive connection dies mid-frame, with full opt-in
non-replay policy deferred to Goal 0014, (b) `--timeout` starts after session acquisition, so a
cold claim and `#r "nuget:"` preparation can exceed the script deadline, and (c) `--no-daemon`
is process isolation, not a security sandbox. CLI reference rows cover `--`, `--check`,
`--exec`, `--quiet`, `--nologo`, `-d:`/`--define:`, `daemon status --json` and `daemon doctor`.

## Explicitly out of scope

- Any wire-protocol streaming redesign or version bump (Goal 0014), batch non-replay policy
  (Goal 0014), transitive `#load` content hashing (Goal 0015), `SessionPool` burst tuning
  (Goal 0015).
- New daemon-side caching or per-script disk artifacts; the hot path stays in-memory.
- Windows symlink/junction resolution work or elevated test setup.
- Code signing, notarization, package-manager formulas beyond the documented `mise`
  invocation, Docker images, or CI/CD changes outside the packaging/release workflows.
- A `.NET` runtime installer; bundles remain framework-dependent and `RollForward` only widens
  which installed major can host them.

## Failure controls

- Do not weaken the zero-CRT Zig client, private IPC, `<= 1000` LOC cap, LF hygiene, or
  `TreatWarningsAsErrors`.
- Do not change `ProtocolVersion` or the meaning of existing frames. The new `Defines` /
  `CheckOnly` fields are a strict optional trailing extension of the `Execute` frame: absent
  bytes decode as `[||]` / `false`, and clients always write them. An explicit
  `--pipe`/`FSION_PIPE` endpoint bypasses the build-fingerprint isolation of the default
  endpoint; a pre-0013 v7 daemon rejects the trailing bytes in `ensureConsumed` rather than
  negotiating. README and runtime invariants must state this, and the fix is to restart the
  named daemon or omit `--pipe`, never to version-bump.
- Do not make `daemon status`/`doctor` call `Metrics()`, `AwaitAllPoolsWarm`, or
  `GC.Collect`.
- Do not claim that cross-arch archives were executed or that offline NuGet was verified. Say
  exactly which leg ran which check.
- Do not touch archived goals or historical benchmark evidence.

## Done when

- A POSIX black-box test creates `real/fsion` and `real/fsiond`, symlinks `link/fsion ->
  real/fsion`, runs `link/fsion` with no `FSIOND_PATH`, and gets the script's stdout and exit
  `0`; Linux and macOS legs run it, Windows skips with a stated reason.
- The packaged `fsiond.runtimeconfig.json` contains `"rollForward": "Major"`, asserted by
  `.harness/Package.fs`; the package command extracts the produced archive into a fresh temp
  directory outside the repository, runs every runtime-only smoke check from an unrelated
  `cwd` with `FSIOND_PATH` unset, and never reads the repository or Zig to do so. The NuGet
  smoke is separately reported and never silently conflated with the runtime-only result.
- `dotnet fsi build.fsx -- package --framework net10.0 --runtime win-arm64` and the matching
  `linux-arm64` invocation produce archives plus an asserted `SHA256SUMS`-ready layout on the
  corresponding host, without requiring an ARM runner. `release.yml` uploads them and generates
  `SHA256SUMS.txt`; `ci.yml` produces and uploads the arm64 archives on the `net10.0` leg
  without changing the 3-OS x 2-TFM gate matrix.
- `scripts/install.sh` and `scripts/install.ps1` verify `SHA256SUMS.txt` before extraction, and
  a locally simulated release (file:// substitute or an extracted archive) proves the
  checksum-mismatch path fails closed and the happy path installs a runnable `fsion`.
- `action.yml` is a valid composite action with `using: composite`, resolves `version: latest`
  through the GitHub API, verifies the checksum file, and appends the install directory to
  `GITHUB_PATH`; YAML parses under the existing harness tests' pinned-action rules.
- `fsion -- script.fsx a`, `fsion script.fsx -- a`, `fsion --exec --quiet --nologo script.fsx`
  and both define spellings produce `fsi.CommandLineArgs`/`#if` behavior identical to
  `dotnet fsi` for the covered cases (black-box tests use `dotnet fsi` as the oracle,
  including a `--` in the middle of script arguments and a `;;` inside a define-activated
  `#if` block with code/errors after `#endif`).
- `fsion --check` on a clean script exits `0`, writes no marker file, and emits no script
  stdout; on a type error it exits non-zero with the exact continuation-line diagnostic in
  plain and `--json` modes; `-d:MY_SYM` changes both execution and `--check` `#if` results.
- `fsion daemon status --json` and `fsion daemon doctor [--json]` return the documented
  fields, doctor reports real paths/runtimeconfig/prelude/cache/config without leaking an
  arbitrary sentinel environment value, and neither command invokes `SessionHost.Metrics()`.
- `README.md` starts with the positioning line, prebuilt install methods, and a three-line
  quick start, and carries the three honest boundary notes above.
- `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"` and the
  `net11.0` leg pass; `git ls-files --eol` is `i/lf` for every tracked file; every hand-written
  touched file is `<= 1000` LOC; `git status` is clean of untracked junk. Evidence is recorded
  in [0013-evidence.md](../../evidence/0013-evidence.md), mapping each clause to its test and
  command output, and the work lands as one reviewable commit/PR without touching Goals
  0014/0015 material or cutting a tag.

## Evidence plan

Run the real commands and record exit codes plus relevant excerpts:

1. `dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`.
2. `dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`.
3. `dotnet fsi build.fsx -- package --framework net10.0` (host archive + extracted smoke).
4. `dotnet fsi build.fsx -- package --framework net10.0 --runtime win-arm64 --skip-smoke-test`
   (and `linux-arm64` on Linux) with the produced archive names and sizes.
5. Targeted `dotnet test --filter` runs for the new black-box tests on both TFMs.
6. `git ls-files --eol`, LOC counts, `git status --short`, and the new archive checksum check.

Do not claim a leg that did not run on this host (`win-arm64`/`linux-arm64` archives are not
executed here). Do not report a skip as a pass.

## Merge condition

This goal is mergeable alone: the protocol extension is backward-compatible inside one build
fingerprint, the new commands are additive, packaging/release changes are additive, and no
Goal 0014/0015 file or behavior is modified. It does not require a tag, push, or release
publication to be accepted.

## Completion

Pending.
