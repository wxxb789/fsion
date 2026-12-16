# Goal 0013 Evidence — Zero-friction install and `dotnet fsi` CLI drop-in

Status: Phase 1 implementation plus Stage 3 simplify and Stage 4 review fixes.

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
| Platform resolution | `src/fsion-client/posix.zig` (`getExePath`, passwd-home fallback), `src/fsion-client/win32.zig` (`getExePathUtf8`, `readFileAlloc`) |
| Daemon | `src/fsiond/FsiEvaluator.fs` (execution, interaction splitting, typecheck helper), `src/fsiond/CheckEvaluator.fs` (`evaluateCheck`, diagnostic formatting), `RuntimeGuards.fs` (`withConditionalDefines`), `SessionHost.fs` |
| Roll-forward | `src/fsiond/fsiond.fsproj` `<RollForward>Major</RollForward>` |
| Packaging | `.harness/Package.fs`, `.harness/README.md`, `tests/Fsion.Harness.Tests/InvocationTests.fs` |
| Release assets | `.github/workflows/ci.yml`, `.github/workflows/release.yml`, `scripts/install.sh`, `scripts/install.ps1`, `.github/actions/setup-fsion/action.yml` |
| UX/docs | `README.md`, `docs/runtime-invariants.md`, `docs/goals/README.md` |
| Tests | `tests/Fsion.Tests/DropInTests.fs`, `tests/Fsion.Harness.Tests/CiWorkflowParityTests.fs`, updated `ExecuteRequest` constructors |

Largest touched hand-written files: `src/fsiond/FsiEvaluator.fs` 870 lines,
`src/fsion-client/posix.zig` 851, `json.zig` 650, `tests/Fsion.Tests/DropInTests.fs` 426,
`.harness/Package.fs` 385, `src/fsion-client/doctor.zig` 354, `cli.zig` 320,
`src/fsiond/CheckEvaluator.fs` 114 — all `<= 1000` LOC (checked by the gate `loc-guard`).
`FsiEvaluator.fs` stayed below 950 before the define-splitting fix and `evaluateCheck` moved
into `CheckEvaluator.fs` rather than growing the evaluator past the guard.

## 2. `dotnet fsi` drop-in behavior

Test class `Fsion.Tests.DropInTests.DotnetFsiDropInTests`:

- `fsion -- script.fsx a b` produces `fsi.CommandLineArgs = args.fsx|a|b`.
- `fsion script.fsx -- a b` strips one separator and produces `args.fsx|a|b`; the first `--`
  anywhere in script arguments is stripped, so `fsion args.fsx a -- b` matches
  `dotnet fsi args.fsx a -- b`.
- `double dash placement matches the dotnet fsi oracle` runs both binaries for
  `args.fsx a -- b`, `args.fsx -- x y`, `-- args.fsx a b`, and `args.fsx -- -- z`,
  asserting equal exit codes and equal `fsi.CommandLineArgs` stdout.
- `--exec --quiet --nologo` are accepted and the script runs normally.
- `-d:MY_SYM`, `--define:MY_SYM`, and repeated defines select the expected `#if` branches;
  running without the define afterwards on the same warm daemon returns the other branch
  (no define leak between runs). `-d:1bad` is rejected with
  `invalid conditional compilation symbol`.
- `#if MY_SYM` under `--check` succeeds with the define and fails with `FS0001` without it.
- A `;;` inside a define-activated `#if` block splits exactly as `dotnet fsi` does:
  `define-activated ;; splits interactions like dotnet fsi` compares stdout/exit against the
  `dotnet fsi -d:MY_SYM` oracle, and `code and errors after a define-activated ;; match
  dotnet fsi` asserts that a type error after `#endif` fails with `FS0001` in execution and
  `--check`.
- `request defines hide inactive nuget directives from directive preparation` puts a valid
  local package under `#if !SKIP_TINY_NUGET` and a nonexistent package under
  `#if !SKIP_BAD_NUGET`: the valid-package normal run and the nonexistent-package normal +
  `--check` runs exit `0` with the expected output, no NuGet cache entry, and no package
  directory. With defines ignored during directive preparation (reverted temporarily as a
  probe), the valid-package case fails because the inactive branch was restored.

## 3. `--check`

Same classes, plus the packaged-archive smoke test:

- Clean script: exit `0`, no stdout, and a script that writes a marker file through
  `System.IO.File.WriteAllText` does not create the marker (`--check` never executed it).
- Type error `let value: int = "nope"`: plain stderr contains `broken.fsx(1,18)`, matching
  `dotnet fsi --typecheck-only` (the JSON `startColumn` remains the FCS 0-based `17`);
  `--json` reports `exitCode = 1`, `diagnostics[0].code = "FS0001"`, `startLine = 1`,
  `startColumn = 17`, `endLine = 1`, `severity = "error"`.
- `--check -e 'let x: int = 1'` exits `0`; `--check -e 'let x: int = "s"'` exits `1`;
  `--check warmup` is rejected with `--check requires a script file or -e <code>`;
  `--check --session s --reset` is rejected with
  `--check cannot be combined with --reset`.
- A `--check` pass does not disturb a later execution on the same warm daemon, and a clean
  check does not increment the daemon's `executed` counter (read through `daemon status
  --json` before and after).
- A missing script reports `FS0078` and exits `1`.
- A leading `#r "nuget:"` reference block is still restored and loaded before the typecheck;
  this is documented in README/runtime invariants, and the package smoke deliberately keeps
  NuGet opt-in for the runtime-only proof.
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
  `runtime.rollForward = "Major"`, a resolved `configDir` even when `FSION_CONFIG_DIR` is
  supplied relative (`.fsion-config`), and a cache dir. A sentinel environment variable
  (`FSION_TEST_SECRET`) does not appear in the output.
- `daemon doctor --json` with no sibling/`FSIOND_PATH` daemon exits `1`,
  `fsiond.exists = false`, `source = "missing"`.
- Neither command calls `SessionHost.Metrics()`: the implementation only uses
  `hooks.Status()` (`ExecutedCount`, `IsWarm`) and platform path/env reads. This is a code
  invariant recorded in `docs/runtime-invariants.md`, not a timing claim.
- Doctor path resolution now mirrors `Prelude.fs`: relative `FSION_CONFIG_DIR` resolved to
  a full path, rooted `XDG_CONFIG_HOME` (relative ignored), macOS `Library/Application
  Support`, HOME/passwd fallback, and Windows `APPDATA`/`LOCALAPPDATA`.

## 5. Symlink and roll-forward

- `InstallationTests.symlinked fsion finds sibling fsiond through its real path` (POSIX only):
  copies `fsion` into `web-root/`, symlinks every built daemon file into the same directory,
  creates `link-root/fsion -> web-root/fsion`, runs it with `FSIOND_PATH` unset, and gets
  `symlink-ok` exit `0`. Linux uses `/proc/self/exe`; macOS resolves `_NSGetExecutablePath`
  through `realpath(3)`. Windows skips because symlink creation requires elevation and a
  junction never needed resolution to find a same-directory sibling.
- `InstallationTests.fsiond runtimeconfig requests Major roll-forward` parses
  `src/fsiond/bin/Release/<tfm>/fsiond.runtimeconfig.json` and asserts
  `runtimeOptions.rollForward = "Major"`.
- `InstallationTests.fsiond runs on the test host runtime major` executes
  `printfn "%d" System.Environment.Version.Major` in a real run and asserts it equals the
  test host's major. With .NET 10.0.16 and 11.0.1 installed, the `net10.0` leg therefore
  observes .NET 10; the `net11.0` leg observes .NET 11. `LatestMajor` would have moved the
  `net10.0` leg to 11 and failed this assertion.
- Direct probe on the final `net10.0` binaries (isolated `FSION_PIPE`, sibling daemon):
  `fsion -e 'printfn "runtime=%O" System.Environment.Version'` printed
  `runtime=10.0.16`.
- `.harness/Package.fs` asserts `rollForward = "Major"` in the staged bundle and again in the
  extracted archive (see §7).

## 6. Cross-target client builds

`dotnet fsi build.fsx -- client --output artifacts/publish/fsion-cross/<rid> --runtime <rid> --framework net10.0`
succeeded for:

| RID | Zig client |
|---|---|
| `linux-x64` | 102,152 bytes |
| `linux-arm64` | 95,208 bytes |
| `osx-arm64` | 142,632 bytes |
| `osx-x64` | 104,763 bytes |
| `win-arm64` | 89,088 bytes |
| `win-x64` (host) | 142,848 bytes |

These are compile/link proofs only; none of the non-host binaries was executed here. The macOS
build also compiles the `getpwuid` home fallback used by `doctor`.

## 7. Packaging and archive smoke test

Command: `dotnet fsi build.fsx -- package --framework net10.0` (host `win-x64`).

Observed:

- Stage `artifacts/package/fsion-win-x64-net10.0/` (46.1 MB bundle).
- Archive `artifacts/package/fsion-win-x64-net10.0.zip` (20.5 MB), keeping the canonical RID
  shared with the existing v0.2.0 release assets.
- Smoke ran from an extracted archive in `Q:\.tools\.temp\fsion-package-smoke-<guid>` with
  `FSIOND_PATH` unset and an unrelated `cwd`, and passed: warmup, script (`total=6`,
  `cwd=<temp work>`), exit-code passthrough (`7`), `--json` `FS0001`, `--check` clean (no
  marker) and broken (`FS0001` plain + JSON), `daemon status --json`, `daemon doctor --json`
  (`runtime.rollForward = "Major"`, `fsiond.source = "sibling"`), daemon stop, and a stopped
  status. The cold NuGet phase printed
  `nuget package smoke skipped (set FSION_PACKAGE_NUGET_SMOKE=1 to opt in)`.
- The smoke test canonicalizes the macOS `/var` temp path to `/private/var` before comparing
  the daemon's `Fsion.cwd()` with the smoke work directory, matching `TestInfra.fs`.
- A forced failure after `warmup` (temporary assertion in a probe run) executed the
  `daemon stop (cleanup)` path in `finally` before deleting the smoke root: the error was
  preserved, the endpoint stopped, no `fsiond` process remained, and the temp directory was
  removed.
- The same `package` invocation asserted `"rollForward": "Major"` before archiving.

Cross-architecture archive:

- `dotnet fsi build.fsx -- package --framework net10.0 --runtime win-arm64 --skip-smoke-test`
  produced `artifacts/package/fsion-win-arm64-net10.0.zip` (9.8 MB; 23.5 MB stage) with
  ReadyToRun disabled and `smoke test skipped (--skip-smoke-test; cross-architecture bundle)`.
  It was not executed on this x64 host.
- `linux-arm64` packaging is wired through the same `--runtime linux-arm64 --skip-smoke-test`
  path and CI Linux leg; this Windows host correctly refuses cross-OS packaging
  (`Host.assertHostRuntime`). No Linux package run is claimed here.

Archive layout: `fsion`/`fsiond` (or `.exe`) at the root plus `README.txt`, `LICENSE`, and
the framework-dependent daemon files; canonical RID names
`fsion-<win|linux|osx>-<x64|arm64>-<tfm>.zip|.tar.gz`. `release.yml` stages these under
`SHA256SUMS.txt`.

## 8. Installers and composite action

- `scripts/install.sh`: `sh -n` passes. It requires `tar`, `awk`, `curl`/`wget`, and
  `sha256sum`/`shasum`; it resolves `latest` through the GitHub API, refuses a missing checksum
  entry, verifies before extraction, installs both binaries under
  `~/.local/share/fsion/<version>`, symlinks `fsion` into `~/.local/bin`, and verifies
  `fsion --version`. It now requests the canonical RID asset and rejects macOS Intel (x64)
  with an explicit unsupported-platform message. A locally simulated release
  (`FSION_RELEASE_BASE_URL=file:///.../release` with `fsion-linux-x64-net10.0.tar.gz`) was run
  in WSL Ubuntu 24.04: happy path exit `0`, `fsion --version` printed `fsion 0.2.0`, the
  symlink `/mnt/q/.../fsion-wsl-bin/fsion` resolved to the versioned install, `fsiond` existed
  beside the client, and no separate chmod was needed because the tar preserved executable
  modes. A second WSL run used relative `FSION_INSTALL_DIR=rel-install` and
  `FSION_BIN_DIR=rel-bin`: the created symlink was absolute
  (`<work>/rel-install/0.2.0/fsion`), `-x` passed, and the linked `fsion --version` printed
  `fsion 0.2.0`. With a deliberately wrong `SHA256SUMS.txt` the script exited `1` with
  `SHA-256 mismatch ... expected 000... got b17428...` and created neither the install
  directory nor the link.
- `scripts/install.ps1`: parsed cleanly with the PowerShell parser (0 errors). It accepts
  `FSION_VERSION` and `FSION_INSTALL_DIR` environment overrides, wraps its body in a child
  scope so `$ErrorActionPreference` does not leak under `irm | iex`, and sets
  `$ProgressPreference = 'SilentlyContinue'` locally. Against a local HTTP release server, the
  happy path installed `fsion 0.2.0` (exit `0`, `fsion.exe --version` = `fsion 0.2.0`) and the
  wrong-checksum path exited `1` with `SHA-256 mismatch` and no installed client. An
  `Invoke-Expression` run showed `$ErrorActionPreference` remained `Continue` after the
  installer threw. A PATH-upgrade probe seeded `%USERPROFILE%\fsion-path-marker` and
  `<root>\0.1.0`, then installed `<root>\0.2.0`: the new version became the first entry, the
  old `<root>\0.1.0` entry was removed, the raw `%USERPROFILE%` entry stayed literal, and the
  value kind remained `ExpandString`; the original user PATH was restored afterwards.
  The probe also seeded `<root>\git\bin` and `<root>\tools` (no `fsion.exe`): both survived,
  so a broad `-InstallDir` no longer deletes unrelated entries. After the registry write the
  installer broadcasts `WM_SETTINGCHANGE` via `SendMessageTimeoutW`
  (`HWND_BROADCAST`, `SMTO_ABORTIFHUNG`, 5000 ms); the same P/Invoke returned `1` under
  Windows PowerShell 5.1 and PowerShell 7.7.1.
- `.github/actions/setup-fsion/action.yml`: composite action with a `token` input defaulting
  to `${{ github.token }}` (sent as an `Authorization` header only when `github.server_url`
  is `https://github.com`, so GHES runners fall back to the anonymous public API),
  canonical RID assets, an explicit macOS-Intel rejection before download, and a
  conditional latest-release lookup. `CiWorkflowParityTests.CompositeActionTests` parses it with
  YamlDotNet, asserts `runs.using = composite`, a `shell` on every run step, and an
  install-directory append to `GITHUB_PATH`.

## 9. Repository gate and hygiene

`dotnet fsi build.fsx -- gate --framework net10.0 --filter "Category!=Perf"`:

build PASS (21.74 s), Zig client PASS (7.33 s, 142,848 bytes), `Fsion.Tests` PASS
203/203 (959.28 s), `Fsion.Harness.Tests` PASS 162/162 (45.01 s), LF PASS (198 tracked and
198 non-ignored files clean), lockfile hygiene PASS, LOC PASS (86 source files <= 1000),
secrets PASS (198 staged files) -> `GATE: PASS`.

`dotnet fsi build.fsx -- gate --framework net11.0 --filter "Category!=Perf"`:

build PASS (20.09 s), Zig client PASS (2.75 s, 142,848 bytes), `Fsion.Tests` PASS 203/203
(798.17 s), `Fsion.Harness.Tests` PASS 162/162 (43.55 s), LF PASS (198 tracked and 198
non-ignored files clean), lockfile hygiene PASS, LOC PASS (86 source files <= 1000), secrets
PASS (198 staged files) -> `GATE: PASS`.

Working tree after the gates: only the intended modified/untracked files; `artifacts/` is
gitignored. `git ls-files --eol` reports `i/lf` for every tracked file (the gate's LF check
covers tracked and non-ignored files).

## 10. Residual gaps

- `win-arm64` and `linux-arm64` archives are built but not executed here; macOS symlink
  resolution, the macOS `/private/var` smoke path, and POSIX installer behavior are verified by
  the CI legs on those OSes, not on this Windows host. The Linux x64 installer happy and
  checksum-mismatch paths did run in WSL Ubuntu 24.04 (see §8).
- The runtimeconfig scanner is a minimal `"key": "value"` reader for the generated
  `fsiond.runtimeconfig.json`; it returns null for escaped or unterminated values and is not a
  general JSON parser.
- `#if` defines affect script evaluation, interaction splitting and `--check` as specified. The
  leading `#r "nuget:"` pre-scan still parses unconditional directives only, so a conditional
  NuGet directive is left to FSI's own resolution at evaluation time.
- Explicit `--pipe`/`FSION_PIPE` endpoints bypass the default build-fingerprint isolation; a
  pre-0013 daemon rejects the new trailing `Execute` bytes instead of negotiating. This is
  documented rather than version-bumped (see README/runtime invariants).
