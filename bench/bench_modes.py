#!/usr/bin/env python3
"""Secondary measurement modes and reporting helpers for run-bench.py."""

from __future__ import annotations

import hashlib
import json
import math
import os
import platform
import re
import shutil
import socket
import statistics
import struct
import subprocess
import sys
import time
from pathlib import Path

from workloads import (
    WORKLOAD_TYPICAL,
    expected_output,
    fsharp_source,
    nonce,
    typical_rows,
)

ENV_SCRUB_KEYS = (
    "FSION_PRELUDE",
    "FSION_WARM_DEPTH",
    "FSION_MAX_WARM_DEPTH",
    "FSION_WARM_DECAY_MS",
    "FSION_POOL_SIZE",
)


def scrub_env(env: dict) -> dict:
    cleaned = dict(env)
    for key in ENV_SCRUB_KEYS:
        cleaned.pop(key, None)
    return cleaned


def run_command(
    command: list[str],
    work_dir: Path,
    env: dict,
    timeout: float,
    stdin_bytes: bytes | None = None,
) -> dict:
    started = time.perf_counter()
    try:
        completed = subprocess.run(
            command,
            cwd=work_dir,
            env=env,
            capture_output=True,
            input=stdin_bytes,
            timeout=timeout,
        )
        elapsed_ms = (time.perf_counter() - started) * 1000.0
        return {
            "ms": elapsed_ms,
            "exit": completed.returncode,
            "stdout": completed.stdout,
            "stderr": completed.stderr,
        }
    except subprocess.TimeoutExpired:
        elapsed_ms = (time.perf_counter() - started) * 1000.0
        return {
            "ms": elapsed_ms,
            "exit": None,
            "stdout": b"",
            "stderr": f"timed out after {timeout} s".encode("utf-8"),
        }


def run_once(runner, script: Path, work_dir: Path, env: dict, timeout: float) -> dict:
    return run_command(runner.command + [str(script)], work_dir, env, timeout)


def read_metrics(endpoint: str, env: dict, timeout: float) -> dict:
    protocol_version = 8
    request = struct.pack("<iiB", 5, protocol_version, 5)

    def read_response(stream) -> list[int]:
        def read_exact(size: int) -> bytes:
            data = bytearray()
            while len(data) < size:
                chunk = stream.read(size - len(data))
                if not chunk:
                    raise EOFError("daemon closed the metrics response")
                data.extend(chunk)
            return bytes(data)

        stream.write(request)
        (size,) = struct.unpack("<i", read_exact(4))
        fmt = "<iBiiiiqiii"
        if size != struct.calcsize(fmt):
            raise ValueError(f"unexpected metrics response size: {size}")
        version, kind, *metrics = struct.unpack(fmt, read_exact(size))
        if (version, kind) != (protocol_version, 16):
            raise ValueError(f"unexpected metrics response: {version}/{kind}")
        return metrics

    if os.name == "nt":
        import queue
        import threading

        result_q: queue.Queue = queue.Queue(maxsize=1)

        def _win_pipe_read() -> None:
            deadline = time.perf_counter() + timeout
            while True:
                try:
                    with open(r"\\.\pipe" + "\\" + endpoint, "r+b", buffering=0) as stream:
                        result_q.put((True, read_response(stream)))
                    return
                except OSError as exc:
                    if time.perf_counter() >= deadline:
                        result_q.put((False, exc))
                        return
                    time.sleep(0.05)
                except BaseException as exc:
                    result_q.put((False, exc))
                    return

        worker = threading.Thread(target=_win_pipe_read, daemon=True)
        worker.start()
        try:
            ok, payload = result_q.get(timeout=timeout + 1.0)
        except queue.Empty as exc:
            raise TimeoutError(f"timed out reading metrics from {endpoint} after {timeout}s") from exc
        if not ok:
            raise payload
        metrics = payload
    else:
        with socket.socket(socket.AF_UNIX) as connection:
            connection.settimeout(timeout)
            base = Path(env.get("XDG_RUNTIME_DIR") or env.get("TMPDIR") or "/tmp")
            uid = os.getuid() if hasattr(os, "getuid") else 0
            directory = base / f"fsion-{uid}"
            path = directory / (endpoint + ".sock")
            if len(os.fsencode(path)) > 100:
                if len(os.fsencode(directory / "fsion-0123456789abcdef.sock")) > 100:
                    directory = Path("/tmp") / f"fsion-{uid}"
                name_hash = hashlib.sha256(endpoint.encode()).hexdigest()[:16]
                path = directory / f"fsion-{name_hash}.sock"
            connection.connect(str(path))
            with connection.makefile("rwb", buffering=0) as stream:
                metrics = read_response(stream)

    return dict(
        zip(
            (
                "poolTarget",
                "poolWarm",
                "coldClaims",
                "executed",
                "managedHeapBytes",
                "scriptAssemblies",
                "aliveDisposedSessions",
                "namedSessions",
            ),
            metrics,
        )
    )


def write_script(work_dir: Path, name: str, source: str) -> Path:
    path = work_dir / name
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(source)
    return path


def write_text(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(text)


def percentile(sorted_values: list[float], fraction: float) -> float:
    if not sorted_values:
        return 0.0
    index = max(0, min(len(sorted_values) - 1, math.ceil(len(sorted_values) * fraction) - 1))
    return sorted_values[index]


def stats(values: list[float]) -> dict:
    ordered = sorted(values)
    return {
        "n": len(ordered),
        "median": statistics.median(ordered),
        "mean": statistics.fmean(ordered),
        "stdev": statistics.stdev(ordered) if len(ordered) > 1 else 0.0,
        "min": ordered[0],
        "max": ordered[-1],
        "p95": percentile(ordered, 0.95),
    }


def format_ms(value: float) -> str:
    return f"{value:.1f}"


def command_version(command: list[str]) -> str | None:
    binary = shutil.which(command[0])
    if binary is None:
        return None
    try:
        completed = subprocess.run(command, capture_output=True, timeout=30, text=True)
        return completed.stdout.strip() or completed.stderr.strip()
    except (OSError, subprocess.SubprocessError):
        return None


def host_environment(tfm: str, fsion: Path, fsiond: Path) -> dict:
    return {
        "host": os.environ.get("FSION_BENCH_HOST", f"{platform.system().lower()}-{platform.machine().lower()}"),
        "platform": platform.platform(),
        "processor": os.environ.get("PROCESSOR_IDENTIFIER", platform.processor()),
        "python": sys.version.split()[0],
        "dotnet": command_version(["dotnet", "--version"]),
        "bun": command_version(["bun", "--version"]),
        "node": command_version(["node", "--version"]),
        "pwsh": command_version(["pwsh", "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()"]),
        "powershell": command_version(
            ["powershell", "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()"]
        ),
        "fsionTfm": tfm,
        "fsionBinary": str(fsion),
        "fsiondBinary": str(fsiond),
        "fsionSizeBytes": fsion.stat().st_size if fsion.is_file() else None,
    }


def adaptive_burst(fsion_runner, data: dict, work_dir: Path, env: dict, timeout: float, salt: str) -> dict:
    count = data["burstRuns"]
    adaptive_env = scrub_env(env)
    adaptive_env["FSION_PIPE"] = env["FSION_PIPE"] + "-adaptive"
    command = fsion_runner.command
    start = run_command(
        command + ["--pool-size", str(count), "daemon", "start"], work_dir, adaptive_env, timeout
    )
    if start["exit"] != 0:
        stderr = start["stderr"].decode("utf-8", "replace")[:1000]
        raise SystemExit(f"adaptive burst daemon start failed: {stderr}")
    try:
        deadline = time.perf_counter() + timeout
        before = None
        while time.perf_counter() < deadline:
            try:
                metrics = read_metrics(adaptive_env["FSION_PIPE"], adaptive_env, min(timeout, 30.0))
                if metrics["poolWarm"] >= 1:
                    before = metrics
                    break
            except (OSError, TimeoutError, EOFError, ValueError):
                pass
            time.sleep(0.1)
        if before is None:
            raise SystemExit("adaptive burst daemon did not become ready with a baseline warm session")

        values: list[float] = []
        output_hashes: list[str] = []
        for index in range(1, count + 1):
            nonce_value, seed = nonce(salt, index, "adaptive")
            rows = typical_rows(data, nonce_value, seed)
            expected = expected_output(
                WORKLOAD_TYPICAL, nonce_value, seed, data["env"]["BENCH_DOMAIN"], rows
            ).encode()
            script = write_script(
                work_dir,
                f"adaptive-{index:02d}.fsx",
                fsharp_source(WORKLOAD_TYPICAL, nonce_value, seed, rows),
            )
            result = run_once(fsion_runner, script, work_dir, adaptive_env, timeout)
            if result["exit"] != 0 or result["stdout"] != expected:
                raise SystemExit(
                    f"adaptive burst {nonce_value}: exit={result['exit']} stderr={result['stderr']!r}"
                )
            values.append(result["ms"])
            output_hashes.append(hashlib.sha256(expected).hexdigest())

        time.sleep(0.75)
        after = read_metrics(adaptive_env["FSION_PIPE"], adaptive_env, timeout)
        if after["executed"] - before["executed"] != count:
            raise SystemExit("adaptive burst execution count mismatch")
        return {
            "runner": "fsion",
            "individualMs": values,
            **stats(values),
            "before": before,
            "after": after,
            "coldClaimsDelta": after["coldClaims"] - before["coldClaims"],
            "outputSha256": output_hashes,
        }
    finally:
        run_command(command + ["daemon", "stop"], work_dir, adaptive_env, min(timeout, 60.0))


def batch_measurement(
    runners: list,
    fsion_runner,
    data: dict,
    work_dir: Path,
    env: dict,
    timeout: float,
    salt: str,
) -> dict:
    count = data["burstRuns"]
    env = scrub_env(env)

    def warm_pool() -> None:
        warm = run_command(
            fsion_runner.command + ["--pool-size", str(count), "warmup"], work_dir, env, timeout
        )
        if warm["exit"] != 0 or "warm=True" not in warm["stdout"].decode("utf-8", "replace"):
            raise SystemExit(f"batch warmup failed: exit={warm['exit']} {warm['stderr'][:500]!r}")

    plans = []
    lines = []
    for index in range(1, count + 1):
        item_id = f"batch-{index:03d}"
        nonce_value, seed = nonce(salt, index, "batch")
        rows = typical_rows(data, nonce_value, seed)
        expected = expected_output(
            WORKLOAD_TYPICAL, nonce_value, seed, data["env"]["BENCH_DOMAIN"], rows
        ).encode()
        source = fsharp_source(WORKLOAD_TYPICAL, nonce_value, seed, rows)
        script = write_script(work_dir, f"batch-{index:02d}.fsx", source)
        lines.append(json.dumps({"id": item_id, "code": source}, separators=(",", ":")))
        plans.append((item_id, nonce_value, expected, script))

    warm_pool()
    batch_result = run_command(
        fsion_runner.command + ["batch"],
        work_dir,
        env,
        timeout,
        stdin_bytes=("\n".join(lines) + "\n").encode("utf-8"),
    )
    if batch_result["exit"] != 0:
        stderr = batch_result["stderr"].decode("utf-8", "replace")[:2000]
        raise SystemExit(f"fsion batch benchmark failed: {stderr}")

    documents = [
        line for line in batch_result["stdout"].decode("utf-8", "replace").splitlines() if line.strip()
    ]
    if len(documents) != count:
        raise SystemExit(f"fsion batch returned {len(documents)} NDJSON documents, expected {count}")
    for line, (item_id, nonce_value, expected, _) in zip(documents, plans):
        document = json.loads(line)
        if (
            document.get("id") != item_id
            or document.get("exitCode") != 0
            or document.get("stdout", "").encode("utf-8") != expected
        ):
            raise SystemExit(f"fsion batch item {item_id} failed for {nonce_value}: {line[:1000]}")

    def run_cli(runner):
        values = []
        for _, nonce_value, expected, script in plans:
            run = run_once(runner, script, work_dir, env, timeout)
            if run["exit"] != 0 or run["stdout"] != expected:
                return None, f"{runner.id} CLI failed for {nonce_value}: exit={run['exit']}"
            values.append(run["ms"])
        return values, None

    warm_pool()
    fsion_values, _ = run_cli(fsion_runner)
    if fsion_values is None:
        raise SystemExit("fsion batch-comparison CLI failed")

    fsi_runner = next((runner for runner in runners if runner.id == "dotnet-fsi"), None)
    fsi_values, fsi_error = run_cli(fsi_runner) if fsi_runner is not None else (None, None)
    output_hashes = [hashlib.sha256(expected).hexdigest() for _, _, expected, _ in plans]

    return {
        "items": count,
        "fsionBatch": {
            "totalMs": batch_result["ms"],
            "perItemMs": batch_result["ms"] / count,
            "outputsVerified": True,
            "outputSha256": output_hashes,
        },
        "fsionCli": {
            "individualMs": fsion_values,
            "totalMs": sum(fsion_values),
            **stats(fsion_values),
        },
        "dotnetFsiCli": (
            {
                "individualMs": fsi_values,
                "totalMs": sum(fsi_values),
                **stats(fsi_values),
            }
            if fsi_values
            else None
        ),
        "dotnetFsiError": fsi_error,
    }


def measure_phases(
    runner,
    data: dict,
    directory: Path,
    env: dict,
    timeout: float,
    salt: str,
    samples: int,
) -> dict:
    log = directory / "phases.log"
    env = scrub_env(env)
    env = dict(env, FSIOND_LOG=str(log), FSION_PIPE=env["FSION_PIPE"] + "-phases")
    command = runner.command
    details = []
    try:
        warmup = run_command(command + ["warmup"], directory, env, timeout)
        if warmup["exit"] != 0 or b"warm=True" not in warmup["stdout"]:
            raise SystemExit(f"phase warmup failed: {warmup['stderr']!r}")
        for index in range(1, samples + 1):
            nonce_value, seed = nonce(salt, index, "phases")
            rows = typical_rows(data, nonce_value, seed)
            script = write_script(
                directory,
                f"phases-{index:02}.fsx",
                fsharp_source(WORKLOAD_TYPICAL, nonce_value, seed, rows),
            )
            result = run_once(runner, script, directory, env, timeout)
            expected = expected_output(
                WORKLOAD_TYPICAL, nonce_value, seed, data["env"]["BENCH_DOMAIN"], rows
            ).encode()
            if result["exit"] != 0 or result["stdout"] != expected:
                raise SystemExit(f"phase parity failed: {nonce_value} {result['stderr']!r}")
            details.append({"nonce": nonce_value, "wallMs": result["ms"]})
            read_metrics(env["FSION_PIPE"], env, timeout)
            # Server logs `executed` immediately after `sendResponse` (so stderr/log backpressure
            # never stalls client response delivery); wait briefly for this sequential sample's
            # `executed` line to land before starting the next sample so log entries stay 1:1 ordered.
            deadline = time.perf_counter() + 2.0
            observed = False
            while time.perf_counter() < deadline:
                if log.exists():
                    trace_so_far = log.read_text(encoding="utf-8", errors="replace")
                    if len(re.findall(r"executed exit=0 .* daemonMs=([\d.]+)", trace_so_far)) >= index:
                        observed = True
                        break
                time.sleep(0.01)
            if not observed:
                raise SystemExit(f"timed out waiting for phase sample {index} executed log entry")
    finally:
        run_command(command + ["daemon", "stop"], directory, env, timeout)
    trace = log.read_text(encoding="utf-8")
    evaluate = re.findall(r"run-phases evalMs=([\d.]+)", trace)
    daemon = re.findall(r"executed exit=0 .* daemonMs=([\d.]+)", trace)
    if len(evaluate) != samples or len(daemon) != samples:
        raise SystemExit(
            f"expected {samples} phase observations; got {len(evaluate)} eval and {len(daemon)} daemon"
        )
    for row, eval_ms, daemon_ms in zip(details, map(float, evaluate), map(float, daemon)):
        row.update(fcsMs=eval_ms, daemonGateReleaseMs=daemon_ms - eval_ms, clientIpcMs=row["wallMs"] - daemon_ms)
    medians = {
        key: statistics.median(row[key] for row in details)
        for key in ("wallMs", "fcsMs", "daemonGateReleaseMs", "clientIpcMs")
    }
    return {"samples": details, "medians": medians}


def report_markdown(results: dict) -> str:
    lines: list[str] = []
    env = results["environment"]
    lines.append("# Unseen-Script Benchmark Report")
    lines.append("")
    lines.append(
        "Generated by `python bench/run-bench.py` on the Windows development host. "
        "Every round renders fresh F#/TS/JS/Python/PowerShell source from a per-run salt and the round index; "
        "timings are recorded only for rounds whose stdout was byte-identical across every present runner."
    )
    lines.append("")
    lines.append("## Environment")
    lines.append("")
    lines.append("| Item | Value |")
    lines.append("|---|---|")
    lines.append(f"| Host | `{env['host']}` |")
    lines.append(f"| Platform | `{env['platform']}` |")
    lines.append(f"| Processor | `{env['processor']}` |")
    lines.append(f"| Python | {env['python']} |")
    lines.append(f"| .NET SDK | {env['dotnet']} |")
    lines.append(f"| bun | {env['bun']} |")
    lines.append(f"| node | {env['node']} |")
    lines.append(f"| fsion TFM | `{env['fsionTfm']}` |")
    lines.append(f"| fsion binary | `{env['fsionBinary']}` ({env['fsionSizeBytes']} bytes) |")
    lines.append(f"| fsiond binary | `{env['fsiondBinary']}` |")
    lines.append(f"| Harness salt | `{results['salt']}` |")
    lines.append(f"| Measured rounds | {results['rounds']} (+{results['warmupRounds']} warmup, discarded) |")
    lines.append(f"| Workloads | {', '.join(results['workloads'])} |")
    lines.append(f"| Skipped runners | {', '.join(results['skipped']) or 'none'} |")
    lines.append(f"| Started (local) | {results['startedAt']} |")
    lines.append("")
    lines.append("## Verification")
    lines.append("")
    lines.append(
        f"All {results['rounds']} measured rounds passed byte-for-byte stdout parity across "
        f"{len(results['presentRunners'])} runners ({', '.join(results['presentRunners'])}) with exit code 0; "
        "a round's timings are only recorded after its outputs match."
    )
    lines.append("")
    lines.append("| Workload | Round | Nonce | Source SHA-256 (F#) | Output SHA-256 | Verified |")
    lines.append("|---|---|---|---|---|---|")
    for round_result in results["roundsDetail"]:
        for workload, detail in round_result["workloads"].items():
            lines.append(
                f"| {workload} | {round_result['round']} | `{detail['nonce']}` | "
                f"`{detail['fsharpSourceSha256'][:16]}…` | `{detail['outputSha256'][:16]}…` | "
                f"{'yes' if detail['verified'] else 'NO'} |"
            )
    lines.append("")
    lines.append("## Latency (milliseconds, per process invocation)")
    lines.append("")
    for workload in results["workloads"]:
        lines.append(f"### {workload}")
        lines.append("")
        aggregates = results["aggregates"][workload]
        lines.append("| Runner | Median | Mean | Stdev | Min | p95 | Max | n |")
        lines.append("|---|---|---|---|---|---|---|---|")
        for runner_id in results["presentRunners"]:
            stats_value = aggregates.get(runner_id)
            if stats_value is None:
                continue
            lines.append(
                f"| {runner_id} | {format_ms(stats_value['median'])} | {format_ms(stats_value['mean'])} | "
                f"{format_ms(stats_value['stdev'])} | {format_ms(stats_value['min'])} | "
                f"{format_ms(stats_value['p95'])} | {format_ms(stats_value['max'])} | {stats_value['n']} |"
            )
        lines.append("")
        fsion_stats = aggregates.get("fsion")
        if fsion_stats:
            lines.append("| Comparison | Median ratio | Threshold | Verdict |")
            lines.append("|---|---|---|---|")
            fsi_stats = aggregates.get(results.get("fsiRunnerId") or "")
            bun_stats = aggregates.get("bun")
            if fsi_stats:
                speedup = fsi_stats["median"] / fsion_stats["median"]
                verdict = "PASS" if speedup >= results["ac07"]["minSpeedupOverFsi"] else "FAIL"
                lines.append(
                    f"| fsion vs dotnet fsi | {speedup:.2f}x faster | "
                    f">= {results['ac07']['minSpeedupOverFsi']:.0f}x | {verdict} |"
                )
            if bun_stats:
                ratio = fsion_stats["median"] / bun_stats["median"]
                verdict = "PASS" if ratio <= results["ac07"]["maxRatioToBun"] else "FAIL"
                lines.append(
                    f"| fsion vs bun | {ratio:.3f}x bun's median | "
                    f"<= {results['ac07']['maxRatioToBun']:.2f}x | {verdict} |"
                )
            lines.append("")
        if workload == WORKLOAD_TYPICAL:
            per_round = ", ".join(format_ms(value) for value in results["fsionPerRound"][workload])
            lines.append(f"fsion per-round medians ({workload}, ms): {per_round}")
            median = aggregates["fsion"]["median"]
            outliers = [value for value in results["fsionPerRound"][workload] if value > median * 5.0]
            lines.append("")
            lines.append(
                f"Rounds above 5x the fsion median (possible cold claims): {len(outliers)}"
                + (f" — {', '.join(format_ms(value) for value in outliers)}" if outliers else "")
            )
            lines.append("")
    if results["burst"]:
        burst = results["burst"]
        lines.extend(
            [
                "## Zero-gap burst",
                "",
                "| Runner | Individual ms | Median | p95 | Max |",
                "|---|---|---|---|---|",
            ]
        )
        for runner, stats_value in burst["runners"].items():
            samples = ", ".join(map(format_ms, stats_value["individualMs"]))
            lines.append(
                f"| {runner} | {samples} | {stats_value['median']:.1f} | "
                f"{stats_value['p95']:.1f} | {stats_value['max']:.1f} |"
            )
        lines.extend(
            [
                "",
                f"ColdClaims delta: {burst['coldClaimsDelta']}; "
                f"post-idle AliveDisposedSessions: {burst['after']['aliveDisposedSessions']}.",
                "",
            ]
        )
    if results.get("adaptiveBurst"):
        adaptive = results["adaptiveBurst"]
        before = adaptive["before"]
        after = adaptive["after"]
        samples = ", ".join(map(format_ms, adaptive["individualMs"]))
        lines.extend(
            [
                "## Adaptive-pool 12-script burst",
                "",
                "Daemon started without warmup at the baseline warm depth, then ran the same fresh `typical` "
                "scripts sequentially with zero gap; the pool scales on misses up to its configured maximum.",
                "",
                "| Runner | Individual ms | Median | p95 | Max |",
                "|---|---|---|---|---|",
                f"| {adaptive['runner']} | {samples} | {adaptive['median']:.1f} | "
                f"{adaptive['p95']:.1f} | {adaptive['max']:.1f} |",
                "",
                f"Pool target {before['poolTarget']} -> {after['poolTarget']}; warm {before['poolWarm']} -> "
                f"{after['poolWarm']}; ColdClaims delta {adaptive['coldClaimsDelta']}; "
                f"executed delta {after['executed'] - before['executed']}.",
                "",
            ]
        )
    if results.get("batch"):
        batch = results["batch"]
        fsi_batch = batch.get("dotnetFsiCli")
        lines.extend(
            [
                "## Batch mode",
                "",
                f"One `fsion batch` process carried {batch['items']} fresh `typical` NDJSON items; CLI rows are "
                f"{batch['items']} separate process invocations of the same generated scripts. The batch row's "
                "mean / item is whole-process wall time divided by item count; CLI median and p95 are per run.",
                "",
                "| Path | Total ms | Mean / item (wall) ms | Median / run ms | p95 / run ms | Items |",
                "|---|---:|---:|---:|---:|---:|",
                f"| fsion batch (one process) | {format_ms(batch['fsionBatch']['totalMs'])} | "
                f"{format_ms(batch['fsionBatch']['perItemMs'])} | — | — | {batch['items']} |",
                f"| fsion CLI (separate processes) | {format_ms(batch['fsionCli']['totalMs'])} | "
                f"{format_ms(batch['fsionCli']['mean'])} | {format_ms(batch['fsionCli']['median'])} | "
                f"{format_ms(batch['fsionCli']['p95'])} | {batch['items']} |",
            ]
        )
        if fsi_batch:
            lines.append(
                f"| dotnet fsi CLI (separate processes) | {format_ms(fsi_batch['totalMs'])} | "
                f"{format_ms(fsi_batch['mean'])} | {format_ms(fsi_batch['median'])} | "
                f"{format_ms(fsi_batch['p95'])} | {batch['items']} |"
            )
        else:
            reason = batch.get("dotnetFsiError") or "dotnet-fsi runner not present"
            lines.append(f"| dotnet fsi CLI | — | — | — | — | {reason} |")
        lines.extend(
            [
                "",
                "All batch items exited 0 with byte-identical stdout and matching item ids; "
                "batch is a buffered NDJSON lane (not live streaming).",
                "",
            ]
        )
    if results["phases"]:
        phases = results["phases"]
        lines.extend(
            [
                "## Typical phase probe",
                "",
                "Separate spaced runs with daemon logging enabled; not part of the benchmark aggregates.",
                "FCS includes evaluation bookkeeping. Daemon gate/release includes worker scheduling and claim; "
                "client + IPC is the residual from process wall time minus the daemon's execution interval.",
                "",
                "| Wall | Client + IPC | Daemon gate/release | FCS compile + exec | n |",
                "|---|---|---|---|---|",
            ]
        )
        values = " | ".join(
            format_ms(phases["medians"][key])
            for key in ("wallMs", "clientIpcMs", "daemonGateReleaseMs", "fcsMs")
        )
        lines.extend([f"| {values} | {len(phases['samples'])} |", ""])
    if results["goal0006"]:
        lines.extend(["## Goal 0006 thresholds", ""])
        for label, (actual, limit, passed) in results["goal0006"].items():
            lines.append(f"- {label}: {actual:.3f} ({limit}) — {'PASS' if passed else 'FAIL'}")
        lines.append("")
    lines.extend(["## AC-07 Verdict", ""])
    verdicts = results["ac07"]["verdicts"]
    if not verdicts:
        lines.append("No comparison could be evaluated (fsion or dotnet fsi missing).")
    for verdict in verdicts:
        lines.append(
            f"- **{verdict['label']}**: {verdict['detail']} — {'PASS' if verdict['pass'] else 'FAIL'}"
        )
    overall = all(verdict["pass"] for verdict in verdicts) if verdicts else False
    lines.extend(
        [
            "",
            f"Overall AC-07 (on this host, this run): **{'PASS' if overall else 'FAIL'}**",
            "",
            "## Raw Results",
            "",
            f"Raw per-round timings and hashes: `{results['resultsPath']}`.",
            "",
        ]
    )
    return "\n".join(lines)
