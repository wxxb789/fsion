# .harness/ — fsion development harness

Development-only F# harness (`IsPackable=false`); root `build.fsx` (`<=30` LOC) delegates to these modules.

```bash
dotnet fsi build.fsx -- gate [--framework all|net10.0|net11.0] [--filter <expr>] [--group <name>] [--json]
dotnet fsi build.fsx -- --list [--json]
dotnet fsi build.fsx -- client --output <dir> [--framework net10.0|net11.0] [--runtime <rid>]
dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>] [--output <dir>] [--skip-smoke-test]
dotnet fsi build.fsx -- formal
dotnet fsi build.fsx -- bump-version patch|minor|major
```

## Layout

| Path | Role |
| --- | --- |
| `Proc.fs` | argv-only children, async bounded head+tail capture (`1 MiB`), tree-kill timeout |
| `MsBuild.fs` | `-nr:false` / `-p:UseSharedCompilation=false` + node-reuse env guards |
| `Repo.fs` | CWD-independent root resolution from `__SOURCE_DIRECTORY__` + 8.3 expansion |
| `Host.fs` | host RID derivation and cross-OS packaging guard |
| `Client.fs` | Zig discovery, target triples, MVID fingerprint, native client build |
| `LineEndings.fs` | `git ls-files --eol` (`i/lf`, `i/none`) + non-ignored CR-byte scan |
| `Secrets.fs` | `git ls-files -z` staging with symlink/escape guard + `gitleaks dir -v --redact=100` |
| `LockfileHygiene.fs` | rejects corporate feeds, `sha1-`, and non-public registries in lockfiles/NuGet.config |
| `LocGuard.fs` | enforces `<= 1,000 LOC` cap on hand-written source files (skips generated/vendored/binary) |
| `Test.fs`, `Gate.fs` | per-TFM `dotnet test --no-build`, check registry, human & `--json` (`schema_version: 1`) |
| `Formal.fs` | pinned Quint + JDK 25 toolchain check, TLC model check, ITF reachability traces, mutation witnesses, ITF conformance replay |
| `Version.fs` | `VERSION_STR` bump in `common.zig` for `version-bump.yml` |
| `Package.fs`, `Cli.fs` | ReadyToRun host bundle, cross-arch archive legs, extracted-archive smoke test + `.harness/` exclusion; CLI dispatch |
| `tests/Fsion.Harness.Tests` | xUnit harness tests + YamlDotNet CI-parity and SHA-pinning proofs |

## Groups, Statuses & Exit Codes

- **Groups**: `all` (default), `build`, `tests`, `hygiene`.
- **Statuses**: `PASS`, `FAIL`, `SKIP`, `BOUNDARY`. All checks are required by default
  except `secrets`, which `SKIP`s locally if `gitleaks` is absent and fails in `CI=true`.
  Any non-required `SKIP` emits `GATE: PASS (partial: <ids>)`.
- **Exit codes**: `0` pass / `--help` / `--list`, `1` check failure, `2` invalid flags/group.
- **No waivers**: committed waivers are absent; `Package.fs` rejects `.harness/` in bundles.

## Packaging

- `package` publishes the host RID with ReadyToRun and cross-arch RIDs (`win-arm64`, `linux-arm64`) with ReadyToRun off and `--skip-smoke-test`; the host bundle always runs the extracted-archive smoke test. Archives keep the canonical RID
  (`fsion-<rid>-<tfm>.zip|.tar.gz`, `fsion`/`fsiond` at the root), which both mise and the existing v0.2.0 release assets accept.
- The smoke test extracts the produced archive into a fresh temp directory outside the repo and runs from an unrelated `cwd` with `FSIOND_PATH` unset; runtime-only checks are mandatory and the
  cold `#r "nuget:"` check runs only with `FSION_PACKAGE_NUGET_SMOKE=1`. It asserts
  `"rollForward": "Major"` in `fsiond.runtimeconfig.json`.

## Formal Verification

`dotnet fsi build.fsx -- formal` is the single entry point for [specs/quint/reactor.qnt](../specs/quint/reactor.qnt)
and [specs/quint/endpoint.qnt](../specs/quint/endpoint.qnt).
It requires `@informalsystems/quint@0.35.0` (found on `PATH` or via `QUINT_BIN`, which may point at
`dist/src/cli.js` for `node`) and Temurin/OpenJDK 25 LTS (`java -version` must report major 25). The
run fails closed on a version mismatch, a TLC violation, a missing reachability witness, a mutation
that does not violate its property, or a conformance-replay failure.

For each spec it executes, in order: `quint typecheck`, exhaustive `quint verify --backend=tlc
--invariant=safety` (no `--max-steps`), the pinned `quint run --observation=... --out-itf` witnesses,
single-line mutants that must produce a counterexample, and `dotnet test --filter "Category=Formal"`
over the generated traces on both `net10.0` and `net11.0`. It then checks that the TLC backend's
`_apalache-out/` did not land in the repo. All Quint children run in gitignored
`artifacts/formal/work/`; traces land in `artifacts/formal/traces/` and are handed to the tests
through per-spec environment variables. This is the only Node/JVM consumer in the repository and it
never participates in the per-PR `gate` matrix.

## CI Wiring & Platform Notes

- `.github/workflows/ci.yml` runs `build.fsx -- gate --framework ${{ matrix.tfm }} --filter "Category!=Perf"`
  on Windows and Linux for both TFMs and `build.fsx -- package --framework net10.0`, with SHA-256-verified
  `gitleaks 8.30.1` installed via `.github/actions/install-gitleaks` and 100% SHA-pinned actions.
- `.github/workflows/formal.yml` is a manual `workflow_dispatch` / reusable `workflow_call` job on
  `ubuntu-latest`; it installs the pinned Quint and Temurin JDK 25 and runs `build.fsx -- formal`.
  `.github/workflows/release.yml` calls it before publishing. It is intentionally outside the per-PR
  `gate` matrix; fast `Category=Formal` conformance tests still run inside the gate.
- `CiWorkflowParityTests.fs` parses workflows with `YamlDotNet` to verify CI parity and SHA pins.
- `bench/run-bench.fsx` (BenchmarkDotNet) is only typechecked by the gate; `no-python` keeps the repo F#-only.
- Windows: argv-only spawns, `Kill(true)` process-tree timeout, MSBuild node-reuse guards,
  8.3 short-path canonicalization, and CWD-independent invocation from `$TEMP`.
