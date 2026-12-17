#!/usr/bin/env python3
"""Interleaved unseen-script benchmark for fsion against peer runtimes.

Every round renders fresh F#/TS/JS/Python source from a per-run salt and the round
index, so no runner can serve a previously compiled artifact or cached result. All
runners execute the same round's workload interleaved, and a round's timings are
recorded only after every present runner produced byte-identical stdout.

Usage (from the repository root, after `dotnet fsi build.fsx -- gate` has built the binaries):

    python bench/run-bench.py
    python bench/run-bench.py --rounds 30 --warmup 3 --require-ac07
    python bench/run-bench.py --require-goal0006

See bench/data.json for the workload, environment, and runner definitions.
"""

from __future__ import annotations

import argparse
import ctypes
import datetime as _datetime
import hashlib
import json
import os
import secrets
import shutil
import subprocess
import sys
import time
from pathlib import Path

from bench_modes import (
    adaptive_burst,
    batch_measurement,
    format_ms,
    host_environment,
    measure_phases,
    read_metrics,
    report_markdown,
    run_command,
    run_once,
    stats,
    write_script,
    write_text,
)
from workloads import (
    WORKLOAD_DIVERSE,
    WORKLOAD_HELLO,
    WORKLOAD_TYPICAL,
    expected_output as _expected_output,
    nonce as _nonce,
    render_source as _render_workload_source,
    typical_rows as _typical_rows,
)

BENCH_DIR = Path(__file__).resolve().parent
REPO_ROOT = BENCH_DIR.parent
DATA_FILE = BENCH_DIR / "data.json"


def _windows_roaming_appdata() -> Path | None:
    if os.name != "nt":
        return None
    from ctypes import wintypes

    class _GUID(ctypes.Structure):
        _fields_ = [
            ("Data1", wintypes.DWORD),
            ("Data2", wintypes.WORD),
            ("Data3", wintypes.WORD),
            ("Data4", ctypes.c_ubyte * 8),
        ]

    folder_id = _GUID(
        0x3EB685DB,
        0x65F9,
        0x4CF6,
        (ctypes.c_ubyte * 8)(0xA0, 0x3A, 0xE3, 0xEF, 0x65, 0x72, 0x9F, 0x3D),
    )
    out = ctypes.c_wchar_p()
    hr = ctypes.windll.shell32.SHGetKnownFolderPath(ctypes.byref(folder_id), 0, None, ctypes.byref(out))
    try:
        if hr == 0 and out.value:
            return Path(out.value)
    finally:
        if out.value:
            ctypes.windll.ole32.CoTaskMemFree(out)
    fallback = os.environ.get("APPDATA", "")
    return Path(fallback) if fallback else None


def _read_data() -> dict:
    with open(DATA_FILE, "r", encoding="utf-8") as handle:
        return json.load(handle)


def _executable(name: str) -> str | None:
    return shutil.which(name)


def _fsion_binary(tfm: str) -> Path:
    override = os.environ.get("FSION_BINARY")
    if override:
        return Path(override)
    name = "fsion.exe" if os.name == "nt" else "fsion"
    return REPO_ROOT / "artifacts" / "publish" / "fsion" / tfm / name


def _fsiond_binary(tfm: str) -> Path:
    override = os.environ.get("FSIOND_PATH")
    if override:
        return Path(override)
    name = "fsiond.exe" if os.name == "nt" else "fsiond"
    return REPO_ROOT / "src" / "fsiond" / "bin" / "Release" / tfm / name


class Runner:
    def __init__(self, entry: dict, command: list[str]):
        self.id: str = entry["id"]
        self.kind: str = entry["kind"]
        self.ext: str = entry["ext"]
        self.command: list[str] = command


def _discover_runners(data: dict, tfm: str, only: list[str] | None) -> tuple[list[Runner], list[str]]:
    runners: list[Runner] = []
    missing: list[str] = []
    for entry in data["runners"]:
        if not entry.get("enabled", True):
            continue
        if only and entry["id"] not in only:
            continue
        kind = entry["kind"]
        if kind == "fsion":
            binary = _fsion_binary(tfm)
            if not binary.is_file():
                missing.append(f"{entry['id']}: {binary} (build fsion first: dotnet fsi build.fsx -- gate)")
                continue
            runners.append(Runner(entry, [str(binary)]))
        else:
            command = list(entry["command"])
            resolved = _executable(command[0])
            if resolved is None:
                missing.append(f"{entry['id']}: {command[0]} not found on PATH")
                continue
            runners.append(Runner(entry, [resolved] + command[1:]))
    return runners, missing


def _render_source(runner: Runner, workload: str, nonce: str, seed: int, rows: list[dict]) -> str:
    return _render_workload_source(runner.id, runner.kind, runner.ext, workload, nonce, seed, rows)


def _burst(
    runners: list[Runner],
    data: dict,
    work_dir: Path,
    env: dict,
    timeout: float,
    salt: str,
) -> dict:
    plans = []
    for index in range(1, data["burstRuns"] + 1):
        nonce_value, seed = _nonce(salt, index, "burst")
        rows = _typical_rows(data, nonce_value, seed)
        expected = _expected_output(
            WORKLOAD_TYPICAL, nonce_value, seed, data["env"]["BENCH_DOMAIN"], rows
        ).encode()
        scripts = {
            runner.id: write_script(
                work_dir,
                f"burst-{index:02d}.{runner.ext}",
                _render_source(runner, WORKLOAD_TYPICAL, nonce_value, seed, rows),
            )
            for runner in runners
        }
        plans.append((nonce_value, expected, scripts))

    before = read_metrics(env["FSION_PIPE"], env, timeout)
    if not before["poolTarget"] or before["poolWarm"] != before["poolTarget"]:
        raise SystemExit(f"burst requires a full warm pool, got {before}")
    bursts = {}
    for runner in runners:
        values = []
        for nonce_value, expected, scripts in plans:
            result = run_once(runner, scripts[runner.id], work_dir, env, timeout)
            if result["exit"] != 0 or result["stdout"] != expected:
                raise SystemExit(
                    f"burst {runner.id} {nonce_value}: exit={result['exit']}, {result['stderr']!r}"
                )
            values.append(result["ms"])
        bursts[runner.id] = {"individualMs": values, **stats(values)}

    time.sleep(0.75)
    after = read_metrics(env["FSION_PIPE"], env, timeout)
    if after["executed"] - before["executed"] != len(plans):
        raise SystemExit("burst execution count mismatch")
    return {
        "runners": bursts,
        "nonces": [nonce_value for nonce_value, _, _ in plans],
        "outputSha256": [hashlib.sha256(expected).hexdigest() for _, expected, _ in plans],
        "coldClaimsDelta": after["coldClaims"] - before["coldClaims"],
        "before": before,
        "after": after,
    }


def _parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rounds", type=int, default=None, help="measured rounds (default from bench/data.json)")
    parser.add_argument("--warmup", type=int, default=None, help="warmup rounds whose timings are discarded")
    parser.add_argument("--tfm", default=None, help="fsion/fsiond target framework (default net10.0)")
    parser.add_argument("--workloads", default="hello,typical,diverse", help="comma-separated workloads")
    parser.add_argument("--runners", default=None, help="comma-separated runner ids (default: all present)")
    parser.add_argument("--report", default=str(REPO_ROOT / "docs" / "evidence" / "0015-benchmark-report.md"))
    parser.add_argument(
        "--results", default=str(REPO_ROOT / "docs" / "evidence" / "0015-benchmark-results.json")
    )
    parser.add_argument("--timeout", type=float, default=120.0, help="per-run timeout in seconds")
    parser.add_argument(
        "--phase-samples", type=int, default=0, help="separate spaced typical runs with daemon phase logging"
    )
    parser.add_argument("--require-ac07", action="store_true", help="exit 1 when an AC-07 threshold fails")
    parser.add_argument(
        "--require-goal0006", action="store_true", help="exit 1 when a Goal 0006 threshold fails"
    )
    parser.add_argument("--keep", action="store_true", help="keep the generated script directory")
    parser.add_argument(
        "--work-dir",
        default=None,
        help="parent directory for the harness-owned run-<salt> script directory (default bench/.work/ "
        "inside the repository; all runners share the generated scripts so no runtime pays a "
        "path-specific penalty)",
    )
    parser.add_argument("--dry-run", action="store_true", help="render round 1 sources and exit")
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    args = _parse_args(argv)
    data = _read_data()
    tfm = args.tfm or data["defaults"]["tfm"]
    rounds = args.rounds if args.rounds is not None else data["defaults"]["rounds"]
    warmup_rounds = args.warmup if args.warmup is not None else data["defaults"]["warmupRounds"]
    workloads = [item.strip() for item in args.workloads.split(",") if item.strip()]
    only = [item.strip() for item in args.runners.split(",")] if args.runners else None

    if len(set(workloads)) != len(workloads):
        raise SystemExit(f"duplicate workloads are not allowed: {workloads}")
    for workload in workloads:
        if workload not in data["workloads"]:
            raise SystemExit(
                f"unknown workload: {workload} (bench/data.json defines {data['workloads']})"
            )
    if rounds < 1 or warmup_rounds < 0 or args.phase_samples < 0:
        raise SystemExit("--rounds must be >= 1, --warmup and --phase-samples must be >= 0")

    fsion_path = _fsion_binary(tfm)
    fsiond_path = _fsiond_binary(tfm)
    runners, skipped = _discover_runners(data, tfm, only)
    if not runners:
        raise SystemExit("no benchmark runners are available; " + "; ".join(skipped))
    if not any(runner.id == "fsion" for runner in runners):
        raise SystemExit("the fsion runner is required for this benchmark")

    present_ids = {runner.id for runner in runners}
    for enabled, flag, required_workloads, min_rounds in (
        (args.require_ac07, "--require-ac07", (WORKLOAD_TYPICAL,), data["defaults"]["rounds"]),
        (
            args.require_goal0006,
            "--require-goal0006",
            (WORKLOAD_HELLO, WORKLOAD_TYPICAL, WORKLOAD_DIVERSE),
            30,
        ),
    ):
        if not enabled:
            continue
        if args.dry_run:
            raise SystemExit(f"--dry-run cannot satisfy {flag} (no timings or comparisons were measured)")
        missing = [f"workload '{name}' is required" for name in required_workloads if name not in workloads]
        if rounds < min_rounds:
            missing.append(f"--rounds must be >= {min_rounds} (got {rounds})")
        required_runners = (
            ("fsion", "dotnet-fsi", "bun", "node", "python")
            if flag == "--require-goal0006"
            else ("fsion", "dotnet-fsi", "bun")
        )
        for required_runner in required_runners:
            if required_runner not in present_ids:
                missing.append(f"runner '{required_runner}' is missing")
        if flag == "--require-goal0006":
            if warmup_rounds < 1:
                missing.append(
                    f"--warmup must be >= 1 when --require-goal0006 is set (got {warmup_rounds})"
                )
            if args.phase_samples < 1:
                missing.append("--phase-samples must be >= 1 when --require-goal0006 is set")
            if int(data.get("burstRuns", 0)) < 12:
                missing.append(
                    f"data['burstRuns'] must be >= 12 when --require-goal0006 is set (got {data.get('burstRuns')})"
                )
        if missing:
            raise SystemExit(f"{flag} preconditions not met: " + "; ".join(missing))

    if args.dry_run:
        salt = secrets.token_hex(4)
        for runner in runners:
            nonce_value, seed = _nonce(salt, 1, WORKLOAD_TYPICAL)
            rows = _typical_rows(data, nonce_value, seed)
            print(f"===== {runner.id} (round 1, {WORKLOAD_TYPICAL}) =====")
            print(_render_source(runner, WORKLOAD_TYPICAL, nonce_value, seed, rows))
        return 0

    parent_dir = Path(args.work_dir).resolve() if args.work_dir else (BENCH_DIR / ".work")
    parent_dir.mkdir(parents=True, exist_ok=True)
    salt = ""
    work_dir = parent_dir
    for _ in range(16):
        candidate_salt = secrets.token_hex(4)
        candidate_dir = parent_dir / f"run-{candidate_salt}"
        try:
            candidate_dir.mkdir(parents=False, exist_ok=False)
            salt = candidate_salt
            work_dir = candidate_dir
            break
        except FileExistsError:
            continue
    if not salt:
        raise SystemExit(f"could not allocate a fresh run-<salt> directory under {parent_dir}")

    if os.name == "nt":
        roaming_dir = _windows_roaming_appdata()
        default_prelude = roaming_dir / "fsion" / "prelude.fsx" if roaming_dir else None
        if default_prelude and default_prelude.exists():
            raise SystemExit(
                f"default user prelude {default_prelude} exists; move it aside before running the default-path benchmark"
            )
    base_env = dict(os.environ)
    base_env.pop("FSION_PRELUDE", None)
    base_env.pop("FSION_POOL_SIZE", None)
    base_env.pop("FSIOND_LOG", None)
    base_env.update(data["env"])
    base_env["FSION_PIPE"] = f"fsion-bench-{salt}"
    base_env["FSIOND_PATH"] = str(fsiond_path)
    base_env.pop("FSION_CONFIG_DIR", None)
    if os.name != "nt":
        config_dir = work_dir / ".fsion-config"
        config_dir.mkdir(parents=True, exist_ok=True)
        base_env["XDG_CONFIG_HOME"] = str(config_dir)
        if sys.platform == "darwin":
            mac_home = work_dir / ".fsion-mac-home"
            mac_home.mkdir(parents=True, exist_ok=True)
            base_env["HOME"] = str(mac_home)
    present = [runner.id for runner in runners]
    print(f"benchmark salt {salt}; runners: {', '.join(present)}")
    if skipped:
        print("skipped: " + "; ".join(skipped))

    started_at = _datetime.datetime.now().astimezone().isoformat(timespec="seconds")
    fsion_runner = next(runner for runner in runners if runner.id == "fsion")

    rounds_detail: list[dict] = []
    totals: dict[str, dict[str, list[float]]] = {
        workload: {runner_id: [] for runner_id in present} for workload in workloads
    }
    fsion_per_round: dict[str, list[float]] = {workload: [] for workload in workloads}
    measured = 0
    burst = None
    adaptive_burst_result = None
    batch = None
    phases = None

    try:
        warmup = run_command(
            [fsion_runner.command[0], "--pool-size", str(data["burstRuns"]), "warmup"],
            work_dir,
            base_env,
            args.timeout,
        )
        warmup_out = warmup["stdout"].decode("utf-8", "replace").strip()
        if warmup["exit"] != 0 or "warm=True" not in warmup_out:
            write_text(
                work_dir / "warmup.err",
                warmup["stderr"].decode("utf-8", "replace") + "\n" + warmup_out,
            )
            raise SystemExit(f"fsion warmup did not fill a warm pool (exit={warmup['exit']}, out={warmup_out!r})")
        print("fsion warmup: " + warmup_out)

        for round_index in range(0, warmup_rounds + rounds):
            measured_round = round_index >= warmup_rounds
            round_number = round_index - warmup_rounds + 1
            order = runners[round_index % len(runners):] + runners[:round_index % len(runners)]
            round_entry = {"round": round_number, "workloads": {}} if measured_round else None
            for workload in workloads:
                nonce_value, seed = _nonce(salt, round_index + 1, workload)
                rows = _typical_rows(data, nonce_value, seed)
                expected = _expected_output(
                    workload, nonce_value, seed, data["env"]["BENCH_DOMAIN"], rows
                )
                outputs: dict[str, bytes] = {}
                timings: dict[str, float] = {}
                fsion_source_hash = ""
                for runner in order:
                    source = _render_source(runner, workload, nonce_value, seed, rows)
                    script = write_script(
                        work_dir,
                        f"round{round_index + 1:03d}-{workload}-{runner.id}.{runner.ext}",
                        source,
                    )
                    if measured_round and runner.id == "fsion":
                        fsion_source_hash = hashlib.sha256(source.encode("utf-8")).hexdigest()
                    result = run_once(runner, script, work_dir, base_env, args.timeout)
                    if result["exit"] != 0:
                        raise SystemExit(
                            f"round {round_number} {workload} {runner.id} exited with {result['exit']}: "
                            f"{result['stderr'].decode('utf-8', 'replace')[:2000]}"
                        )
                    outputs[runner.id] = result["stdout"]
                    timings[runner.id] = result["ms"]
                expected_bytes = expected.encode("utf-8")
                mismatched = [
                    runner_id for runner_id, output in outputs.items() if output != expected_bytes
                ]
                if mismatched:
                    for runner_id in mismatched:
                        print(f"----- {runner_id} stdout (round {round_number} {workload}) -----")
                        print(outputs[runner_id].decode("utf-8", "replace"))
                    raise SystemExit(
                        f"round {round_number} {workload}: stdout mismatch in {mismatched}; "
                        f"expected:\n{expected}"
                    )
                if measured_round:
                    for runner_id, value in timings.items():
                        totals[workload][runner_id].append(value)
                    fsion_per_round[workload].append(timings["fsion"])
                    round_entry["workloads"][workload] = {
                        "nonce": nonce_value,
                        "fsharpSourceSha256": fsion_source_hash,
                        "outputSha256": hashlib.sha256(expected_bytes).hexdigest(),
                        "verified": True,
                        "timingsMs": timings,
                    }
            if measured_round:
                measured += 1
                rounds_detail.append(round_entry)
                fsion_ms = (
                    round_entry["workloads"].get(WORKLOAD_TYPICAL, {}).get("timingsMs", {}).get("fsion")
                )
                if fsion_ms is not None:
                    print(
                        f"round {round_number}/{rounds}"
                        f"  fsion={fsion_ms:.1f}ms"
                        + "".join(
                            f"  {runner}={round_entry['workloads'][WORKLOAD_TYPICAL]['timingsMs'][runner]:.1f}ms"
                            for runner in present
                            if runner != "fsion"
                        )
                    )

        burst_runners = [
            runner
            for runner in runners
            if runner.id in ("fsion", "bun", "pwsh", "powershell")
        ]
        if (
            WORKLOAD_TYPICAL in workloads
            and any(r.id == "fsion" for r in burst_runners)
            and any(r.id == "bun" for r in burst_runners)
        ):
            burst = _burst(burst_runners, data, work_dir, base_env, args.timeout, salt)
        if WORKLOAD_TYPICAL in workloads:
            batch = batch_measurement(runners, fsion_runner, data, work_dir, base_env, args.timeout, salt)
            adaptive_burst_result = adaptive_burst(
                fsion_runner, data, work_dir, base_env, args.timeout, salt
            )
        if args.phase_samples:
            shutdown = run_command(
                fsion_runner.command + ["daemon", "stop"], work_dir, base_env, args.timeout
            )
            if shutdown["exit"] != 0:
                raise SystemExit(f"benchmark daemon did not stop: {shutdown['stderr']!r}")
            phases = measure_phases(
                fsion_runner, data, work_dir, base_env, args.timeout, salt, args.phase_samples
            )
    finally:
        try:
            subprocess.run(
                [str(fsion_path), "daemon", "stop"],
                cwd=work_dir,
                env=base_env,
                capture_output=True,
                timeout=60,
            )
        except Exception:
            pass
        if not args.keep:
            shutil.rmtree(work_dir, ignore_errors=True)
        else:
            print(f"generated scripts kept in {work_dir}")

    aggregates = {
        workload: {
            runner_id: stats(values) for runner_id, values in totals[workload].items() if values
        }
        for workload in workloads
    }

    fsi_runner_id = "dotnet-fsi" if "dotnet-fsi" in present else None
    verdicts: list[dict] = []
    typical = aggregates.get(WORKLOAD_TYPICAL, {})
    fsion_stats = typical.get("fsion")
    if fsion_stats and fsi_runner_id and typical.get(fsi_runner_id):
        speedup = typical[fsi_runner_id]["median"] / fsion_stats["median"]
        passed = speedup >= data["ac07"]["minSpeedupOverFsi"]
        verdicts.append(
            {
                "label": "fsion >= 20x median speedup over dotnet fsi (typical)",
                "detail": (
                    f"{speedup:.2f}x (fsion {format_ms(fsion_stats['median'])} ms vs fsi "
                    f"{format_ms(typical[fsi_runner_id]['median'])} ms)"
                ),
                "pass": passed,
            }
        )
    if fsion_stats and typical.get("bun"):
        ratio = fsion_stats["median"] / typical["bun"]["median"]
        passed = ratio <= data["ac07"]["maxRatioToBun"]
        verdicts.append(
            {
                "label": "fsion reaches bun-class latency (typical)",
                "detail": (
                    f"fsion is {ratio:.3f}x bun's median (fsion {format_ms(fsion_stats['median'])} ms vs bun "
                    f"{format_ms(typical['bun']['median'])} ms)"
                ),
                "pass": passed,
            }
        )

    thresholds = {}
    baselines = {WORKLOAD_TYPICAL: 84.9, WORKLOAD_DIVERSE: 75.6}
    for name in (WORKLOAD_HELLO, WORKLOAD_TYPICAL, WORKLOAD_DIVERSE):
        stats_for_workload = aggregates.get(name, {})
        if "fsion" not in stats_for_workload:
            continue
        median = stats_for_workload["fsion"]["median"]
        if "dotnet-fsi" in stats_for_workload:
            speedup = stats_for_workload["dotnet-fsi"]["median"] / median
            limit = 50 if name == WORKLOAD_HELLO else 40
            thresholds[f"{name} FSI speedup"] = (speedup, f">= {limit}x", speedup >= limit)
        if name == WORKLOAD_HELLO and "bun" in stats_for_workload:
            bun = stats_for_workload["bun"]["median"]
            thresholds["hello fsion minus bun ms"] = (
                median - bun,
                "<= 3 ms or <= 1.05x bun",
                median <= max(bun + 3, 1.05 * bun),
            )
        if name in baselines:
            baseline = baselines[name]
            thresholds[f"{name} fsion median ms"] = (median, f"< {baseline} ms", median < baseline)
    if burst:
        ratio = burst["runners"]["fsion"]["median"] / typical["fsion"]["median"]
        maximum = burst["runners"]["fsion"]["max"]
        alive = burst["after"]["aliveDisposedSessions"]
        thresholds["burst median vs spaced typical"] = (ratio, "<= 1.25x", ratio <= 1.25)
        thresholds["burst max ms"] = (maximum, "< 750 ms", maximum < 750)
        thresholds["burst alive disposed"] = (alive, "zero", alive == 0)

    results = {
        "schema": 2,
        "burst": burst,
        "adaptiveBurst": adaptive_burst_result,
        "batch": batch,
        "phases": phases,
        "goal0006": thresholds,
        "startedAt": started_at,
        "finishedAt": _datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
        "salt": salt,
        "rounds": measured,
        "warmupRounds": warmup_rounds,
        "workloads": workloads,
        "presentRunners": present,
        "skipped": skipped,
        "fsiRunnerId": fsi_runner_id,
        "environment": host_environment(tfm, fsion_path, fsiond_path),
        "aggregates": aggregates,
        "fsionPerRound": fsion_per_round,
        "roundsDetail": rounds_detail,
        "ac07": {
            "minSpeedupOverFsi": data["ac07"]["minSpeedupOverFsi"],
            "maxRatioToBun": data["ac07"]["maxRatioToBun"],
            "verdicts": verdicts,
        },
        "resultsPath": args.results,
    }

    report = report_markdown(results)
    write_text(Path(args.report), report)
    write_text(Path(args.results), json.dumps(results, indent=2) + "\n")
    print(report)

    failed = [verdict for verdict in verdicts if not verdict["pass"]]
    if args.require_ac07 and (failed or not verdicts):
        return 1
    if args.require_goal0006 and (
        not thresholds or not all(passed for _, _, passed in thresholds.values())
    ):
        return 1
    return 0


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main(sys.argv[1:]))
