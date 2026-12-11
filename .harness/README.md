# .harness/ — fsion development harness

Development-only tooling for fsion. Root `build.fsx` stays at the repository root as the
single entrypoint: it `#load`s these modules and hands every command to `Cli.fs`.

```bash
dotnet fsi build.fsx -- gate [--framework all|net10.0|net11.0] [--filter <xunit-filter>]
dotnet fsi build.fsx -- client --output <dir> [--framework net10.0|net11.0] [--runtime <rid>] [--protocol-assembly <path>]
dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>] [--output <dir>] [--skip-smoke-test]
```

Nothing here ships: `.harness/Fsion.Harness.fsproj` is a non-packable, multi-target library
(`IsPackable=false`, `EnableDefaultCompileItems=false`, explicit `<Compile Include="..." />`).

## Layout

| Path | Role |
| --- | --- |
| `Proc.fs` | argv-only children, streamed or captured output, bounded timeout drain |
| `MsBuild.fs` | `-nr:false` / `-p:UseSharedCompilation=false` switches plus node-reuse and build-server env guards |
| `Repo.fs` | CWD-independent root resolution from `__SOURCE_DIRECTORY__` up to `fsion.slnx` |
| `Host.fs` | host RID derivation and cross-OS packaging rejection |
| `Client.fs` | Zig discovery (PATH, MISE, `LOCALAPPDATA`), target triples, MVID fingerprint, client build |
| `LineEndings.fs` | `git ls-files --eol` guard (`i/lf`, `i/none`) plus CR-byte scan of non-ignored files |
| `Test.fs` | per-TFM `dotnet test` invocation |
| `Gate.fs` | solution build, Zig clients, product and harness tests, LF hygiene |
| `Package.fs` | ReadyToRun publish, bundle assembly, smoke test, archive |
| `Cli.fs` | argument parsing, usage, dispatch, exit codes |
| `tests/Fsion.Harness.Tests` | xUnit unit tests and the real-YAML CI-parity proof |

## Gate and exit codes

`gate` prints each child command after `==>` and `GATE PASSED` on success. Exit codes: `0`
passed or `--help`, `1` a command or check failed (the dispatcher prints `BUILD FAILED:
<reason>`), `2` a missing or invalid invocation, whose usage goes to stderr. `gate` runs the
harness self-tests per TFM, so a broken harness fails CI.

## CI wiring

`.github/workflows/ci.yml` calls `dotnet fsi build.fsx -- gate --framework ${{ matrix.tfm }}
--filter "Category!=Perf"` on the 3-OS × 2-TFM matrix and `dotnet fsi build.fsx -- package
--framework net10.0` on net10.0. The workflow never restates build/test/publish steps;
`tests/Fsion.Harness.Tests/CiWorkflowParityTests.fs` parses it with YamlDotNet and rejects
disabled jobs/steps and `continue-on-error` entries.

## Platform notes

- Windows captured children are argv arrays; MSBuild/Roslyn node reuse and the CLI build server
  are disabled so a leaked node cannot hold captured pipes.
- A timed-out child is killed with its process tree, then the pipes are drained with a 5 s bound.
- `package` cross-packages only when the RID matches the host OS; the CI matrix covers
  `win-*`, `linux-*`, and `osx-*`.
- Windows 8.3 short paths (`RUNNER~1`) are expanded to their long form before path comparisons.
- Harness tests spawn `dotnet fsi <repo>/build.fsx -- --help` from the repository root, a
  subdirectory, and `$TEMP` to prove the entrypoint is CWD-independent.
- No waivers are committed; the bundle check rejects any `.harness/` entry in the packaged stage.
