# .harness/ — fsion development harness

Development-only F# harness (`IsPackable=false`). Root `build.fsx` (`<=30` LOC) is
the single entrypoint delegating to `.harness/` modules.

```bash
dotnet fsi build.fsx -- gate [--framework all|net10.0|net11.0] [--filter <expr>] [--group <name>] [--json]
dotnet fsi build.fsx -- --list [--json]
dotnet fsi build.fsx -- client --output <dir> [--framework net10.0|net11.0] [--runtime <rid>]
dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>] [--output <dir>] [--skip-smoke-test]
dotnet fsi build.fsx -- formal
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
| `Test.fs`, `Gate.fs` | per-TFM `dotnet test --no-build`, check registry, human & `--json` (`schema_version: 1`) |
| `Formal.fs` | pinned Quint + JDK 25 toolchain check, TLC model check, ITF reachability traces, mutation witnesses, ITF conformance replay |
| `Package.fs`, `Cli.fs` | ReadyToRun bundle + smoke test + `.harness/` exclusion; CLI dispatch |
| `tests/Fsion.Harness.Tests` | xUnit harness tests + YamlDotNet CI-parity and SHA-pinning proofs |

## Groups, Statuses & Exit Codes

- **Groups**: `all` (default), `build`, `tests`, `hygiene`.
- **Statuses**: `PASS`, `FAIL`, `SKIP`, `BOUNDARY`. All checks are required by default
  except `secrets`, which `SKIP`s locally if `gitleaks` is absent and fails in `CI=true`.
  Any non-required `SKIP` emits `GATE: PASS (partial: <ids>)`.
- **Exit codes**: `0` pass / `--help` / `--list`, `1` check failure, `2` invalid flags/group.
- **No waivers**: committed waivers are absent; `Package.fs` rejects `.harness/` in bundles.

## Formal Verification

`dotnet fsi build.fsx -- formal` is the single entry point for [specs/quint/reactor.qnt](../specs/quint/reactor.qnt).
It requires `@informalsystems/quint@0.35.0` (found on `PATH` or via `QUINT_BIN`, which may point at
`dist/src/cli.js` for `node`) and Temurin/OpenJDK 25 LTS (`java -version` must report major 25). The
run fails closed on a version mismatch, a TLC violation, a missing reachability witness, a mutation
that does not violate its property, or a conformance-replay failure.

It executes, in order: toolchain pins, `quint typecheck`, `quint verify --backend=tlc
--invariant=safety --max-steps=18`, nine `quint run --observation=... --out-itf` witnesses, nine
single-line mutants that must produce a counterexample, `dotnet test --filter "Category=Formal"` over
the generated traces, and a repository-hygiene check that the TLC backend's `_apalache-out/` did not
land in the repo. All Quint children run in gitignored `artifacts/formal/work/`; traces land in
`artifacts/formal/traces/` and are handed to the test through `FSION_FORMAL_TRACE_DIR`. This is the
only Node/JVM consumer in the repository and it never participates in the `gate` matrix.

## CI Wiring & Platform Notes

- `.github/workflows/ci.yml` runs `build.fsx -- gate --framework ${{ matrix.tfm }} --filter "Category!=Perf"`
  across 3 OSes x 2 TFMs and `build.fsx -- package --framework net10.0`, with SHA-256-verified
  `gitleaks 8.30.1` installed via `.github/actions/install-gitleaks` and 100% SHA-pinned actions.
- A dedicated `ubuntu-latest` `formal` job installs the pinned Quint and Temurin JDK 25 and runs
  `build.fsx -- formal`; it is intentionally outside the 3-OS x 2-TFM `gate` matrix.
- `CiWorkflowParityTests.fs` parses workflows with `YamlDotNet` to verify CI parity and SHA pins.
- Non-harness scripts: `bench/*.py` are standalone benchmark harnesses (not part of the gate).
- Windows: argv-only spawns, `Kill(true)` process-tree timeout, MSBuild node-reuse guards,
  8.3 short-path canonicalization, and CWD-independent invocation from `$TEMP`.
