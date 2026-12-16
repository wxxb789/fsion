# Goal 0013 Evidence — Zero-friction install and `dotnet fsi` CLI drop-in

Status: Phase 1 implementation evidence (contract, code, tests, packaging).

This record maps every Goal 0013 clause to the artifact or command that proves it. It reports
only what ran on this host (`win-x64`, .NET SDK 11.0.101 with 10.0.16/11.0.1 runtimes, Zig
0.17.1). Cross-architecture archives were built but not executed; POSIX runtime behavior is
proven by cross-compilation and by the POSIX-only test leg that CI will run.

## 1. Code and layout

| Area | Files |
|---|---|
| Contract | `docs/goals/0013-zero-friction-install-and-fsi-cli-dropin.md` |
| Protocol extension | `src/Fsion.Protocol/Protocol.fs` (`Defines`, `CheckOnly` trailing `Execute` extension) |
| Client CLI | `src/fsion-client/cli.zig`, `main.zig`, `json.zig`, `doctor.zig`, `batch.zig` |
| Platform resolution | `src/fsion-client/posix.zig` (`getExePath`), `src/fsion-client/win32.zig` (`getExePathUtf8`, `readFileAlloc`) |
| Daemon | `src/fsiond/FsiEvaluator.fs` (`evaluateCheck`, diagnostic formatting), `RuntimeGuards.fs` (`withConditionalDefines`), `SessionHost.fs` |
| Roll-forward | `src/fsiond/fsiond.fsproj` `<RollForward>LatestMajor</RollForward>` |
| Packaging | `.harness/Package.fs`, `.harness/README.md`, `tests/Fsion.Harness.Tests/InvocationTests.fs` |
| Release assets | `.github/workflows/ci.yml`, `.github/workflows/release.yml`, `scripts/install.sh`, `scripts/install.ps1`, `.github/actions/setup-fsion/action.yml` |
| UX/docs | `README.md`, `docs/runtime-invariants.md`, `docs/goals/README.md` |
| Tests | `tests/Fsion.Tests/DropInTests.fs`, `tests/Fsion.Harness.Tests/CiWorkflowParityTests.fs`, updated `ExecuteRequest` constructors |

Largest touched hand-written files: `src/fsiond/FsiEvaluator.fs` 969 lines,
`src/fsion-client/posix.zig` 825, `win32.zig` 811, `.harness/Package.fs` 381,
`tests/Fsion.Tests/DropInTests.fs` 323 — all `<= 1000` LOC (checked by the gate `loc-guard`).

## 2. `dotnet fsi` drop-in behavior

Test class `Fsion.Tests.DropInTests.DotnetFsiDropInTests`:

- `fsion -- script.fsx a b` produces `fsi.CommandLineArgs = args.fsx|a|b`.
- `fsion script.fsx -- a b` strips exactly one separator and produces `args.fsx|a|b`.
- `--exec --quiet --nologo` are accepted and the script runs normally.
- `-d:MY_SYM`, `--define:MY_SYM`, and repeated defines select the expected `#if` branches;
  running without the define afterwards on the same warm daemon returns the other branch
  (no define leak between runs).
- `#if MY_SYM` under `--check` succeeds with the define and fails with `FS0001` without it.

## 3. `--check`

Same class (`CheckCommandTests`), plus the packaged-archive smoke test:

- Clean script: exit `0`, no stdout, and a script that writes a marker file through
  `System.IO.File.WriteAllText` does not create the marker (`--check` never executed it).
- Type error `let value: int = "nope"`: plain stderr contains `broken.fsx(1,` and
  `error FS0001`; `--json` reports `exitCode = 1`, `diagnostics[0].code = "FS0001"`,
  `startLine = 1`, `endLine = 1`, `severity = "error"`.
- `--check -e 'let x: int = 1'` exits `0`; `--check -e 'let x: int = "s"'` exits `1`;
  `--check warmup` is rejected with `--check requires a script file or -e <code>`.
- A `--check` pass does not disturb a later execution on the same warm daemon.
- A missing script reports `FS0078` and exits `1`.
- Observed warm `elapsedMs` on `win-x64`/`net10.0` (idle warm daemon, `--check --json`):
  74.6, 13.9, 19.3, 13.6 ms across four consecutive checks.

## 4. Daemon introspection

Test class `DaemonIntrospectionTests`:

- `daemon status --json` on a warmed daemon returns `running = true`, the expected endpoint,
  `protocolVersion = 7`, `warm = true`, a positive pid and a non-empty `generationId`.
  On a stopped daemon it returns `running = false` with exit `0`.
- `daemon doctor --json` from a temp bundle containing only `fsion`, a sibling `fsiond`
  stub and its real `fsiond.runtimeconfig.json` reports `fsiond.source = "sibling"`,
  `exists = true`, the correct endpoint, `daemon.running = false`,
  `runtime.rollForward = "LatestMajor"`, a non-empty prelude `configDir`, and a cache dir.
  A sentinel environment variable (`FSION_TEST_SECRET`) does not appear in the output.
- `daemon doctor --json` with no sibling/`FSIOND_PATH` daemon exits `1`,
  `fsiond.exists = false`, `source = "missing"`.
- Neither command calls `SessionHost.Metrics()`: the implementation only uses
  `hooks.Status()` (`ExecutedCount`, `IsWarm`) and platform path/env reads. This is a code
  invariant recorded in `docs/runtime-invariants.md`, not a timing claim.

## 5. Symlink and roll-forward

- `InstallationTests.symlinked fsion finds sibling fsiond through its real path` (POSIX only):
  copies `fsion` into `web-root/`, symlinks every built daemon file into the same directory,
  creates `link-root/fsion -> web-root/fsion`, runs it with `FSIOND_PATH` unset, and gets
  `symlink-ok` exit `0`. Linux uses `/proc/self/exe`; macOS resolves `_NSGetExecutablePath`
  through `realpath(3)`. Windows skips because symlink creation requires elevation and a
  junction never needed resolution to find a same-directory sibling.
- `InstallationTests.fsiond runtimeconfig requests LatestMajor roll-forward` parses
  `src/fsiond/bin/Release/<tfm>/fsiond.runtimeconfig.json` and asserts
  `runtimeOptions.rollForward = "LatestMajor"`.
- `.harness/Package.fs` asserts the same property in the staged bundle and again in the
  extracted archive (see §7).

## 6. Cross-target client builds

`dotnet fsi build.fsx -- client --output artifacts/publish/fsion-cross/<rid> --runtime <rid> --framework net10.0`
succeeded for:

| RID | Zig client |
|---|---|
| `linux-x64` | 108,880 bytes |
| `linux-arm64` | 96,816 bytes |
| `osx-arm64` | 142,344 bytes |
| `osx-x64` | 112,857 bytes |
| `win-arm64` | 93,184 bytes |
| `win-x64` (host) | 150,528 bytes |

These are compile/link proofs only; none of the non-host binaries was executed here.

## 7. Packaging and archive smoke test

Command: `dotnet fsi build.fsx -- package --framework net10.0` (host `win-x64`).

Observed:

- Stage `artifacts/package/fsion-win-x64-net10.0/` (46.1 MB bundle).
- Archive `artifacts/package/fsion-windows-x64-net10.0.zip` (20.5 MB).
- Smoke ran from an extracted archive in `Q:\.tools\.temp\fsion-package-smoke-<guid>` with
  `FSIOND_PATH` unset and an unrelated `cwd`, and passed: warmup, script (`total=6`,
  `cwd=<temp work>`), exit-code passthrough (`7`), `--json` `FS0001`, `--check` clean (no
  marker) and broken (`FS0001` plain + JSON), `daemon status --json`, `daemon doctor --json`
  (`runtime.rollForward = LatestMajor`, `fsiond.source = "sibling"`), daemon stop, and a
  stopped status. The cold NuGet phase printed
  `nuget package smoke skipped (set FSION_PACKAGE_NUGET_SMOKE=1 to opt in)`.
- The same `package` invocation asserted `"rollForward": "LatestMajor"` before archiving.

Cross-architecture archive:

- `dotnet fsi build.fsx -- package --framework net10.0 --runtime win-arm64 --skip-smoke-test`
  produced `artifacts/package/fsion-windows-arm64-net10.0.zip` (9.8 MB; 23.5 MB stage) with
  ReadyToRun disabled and `smoke test skipped (--skip-smoke-test; cross-architecture bundle)`.
  It was not executed on this x64 host.
- `linux-arm64` packaging is wired through the same `--runtime linux-arm64 --skip-smoke-test`
  path and CI Linux leg; this Windows host correctly refuses cross-OS packaging
  (`Host.assertHostRuntime`). No Linux run is claimed here.

Archive layout: `fsion`/`fsiond` (or `.exe`) at the root plus `README.txt`, `LICENSE`, and
the framework-dependent daemon files; mise-compatible names
`fsion-<windows|linux|macos>-<x64|arm64>-<tfm>.zip|.tar.gz`. `release.yml` stages these under
`SHA256SUMS.txt`.

## 8. Installers and composite action

- `scripts/install.sh`: `sh -n` passes. It requires `tar`, `awk`, `curl`/`wget`, and
  `sha256sum`/`shasum`; it resolves `latest` through the GitHub API, refuses a missing checksum
  entry, verifies before extraction, installs both binaries under
  `~/.local/share/fsion/<version>`, symlinks `fsion` into `~/.local/bin`, and verifies
  `fsion --version`. A locally simulated release (`FSION_RELEASE_BASE_URL=file:///.../release`,
  Linux x64 bundle assembled from a `linux-x64` publish plus the cross-built Zig client) was
  run in WSL Ubuntu 24.04: happy path exit `0`, `fsion --version` printed `fsion 0.2.0`,
  `fsiond` existed beside the client, and the `~/.cache` symlink was created; with a
  deliberately wrong `SHA256SUMS.txt` the script exited `1` with
  `SHA-256 mismatch ... expected 000... got cfb687...` and installed nothing.
- `scripts/install.ps1`: parsed cleanly with the PowerShell 5.1/7 language parser
  (`Parser::ParseFile`, 0 errors). Against a local HTTP release server, the happy path installed
  `fsion 0.2.0` (exit `0`, `fsion.exe --version` = `fsion 0.2.0`) and the wrong-checksum path
  exited `1` with `SHA-256 mismatch` and no installed client. It verifies `Get-FileHash`,
  extracts with `Expand-Archive`, updates the user PATH idempotently unless `-NoPathUpdate`,
  and verifies `fsion.exe --version`.
- `.github/actions/setup-fsion/action.yml`: composite action; `CiWorkflowParityTests.CompositeActionTests`
  parses it with YamlDotNet, asserts `runs.using = composite`, a `shell` on every run step,
  and an install-directory append to `GITHUB_PATH`.

## 9. Repository gate and hygiene

`dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`:

build PASS (19.11 s), Zig client PASS (2.84 s, 150,528 bytes), `Fsion.Tests` PASS
195/195 (809.96 s), `Fsion.Harness.Tests` PASS 162/162 (64.35 s), LF PASS (190 tracked and
197 non-ignored files clean), lockfile hygiene PASS, LOC PASS (85 source files <= 1000),
secrets PASS (197 staged files) -> `GATE: PASS`.

`dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`:

build PASS (20.52 s), Zig client PASS (3.37 s), `Fsion.Tests` PASS 195/195 (784.74 s),
`Fsion.Harness.Tests` PASS 162/162 (47.64 s), LF PASS (190 tracked and 197 non-ignored
files clean), lockfile hygiene PASS, LOC PASS (85 source files <= 1000), secrets PASS
(197 staged files) -> `GATE: PASS`.

Working tree after the gates: only the intended modified/untracked files; `artifacts/` is
gitignored. `git ls-files --eol` reports `i/lf` for every tracked file (the gate's LF check
covers tracked and non-ignored files).

## 10. Residual gaps

- `win-arm64` and `linux-arm64` archives are built but not executed here; macOS symlink
  resolution and POSIX installer behavior are verified by the CI legs on those OSes, not on
  this Windows host. The Linux x64 installer happy path did run in WSL Ubuntu 24.04 (see §8).
- The runtimeconfig scanner is a minimal `"key": "value"` reader for the generated
  `fsiond.runtimeconfig.json`; it is not a general JSON parser.
- `#if` defines affect the script and `#check` as specified. The leading `#r "nuget:"`
  pre-scan still parses unconditional directives only, so a conditional NuGet directive is
  left to FSI's own resolution at evaluation time.
