"""Workload generation and expected-output builders for bench/run-bench.py."""

from __future__ import annotations

import hashlib
import json

WORKLOAD_HELLO = "hello"
WORKLOAD_TYPICAL = "typical"
WORKLOAD_DIVERSE = "diverse"


def nonce(salt: str, round_index: int, workload: str) -> tuple[str, int]:
    digest = hashlib.sha256(f"{salt}:{round_index}:{workload}".encode("utf-8")).hexdigest()
    return f"r{round_index:03d}-{digest[:8]}", (int(digest[:8], 16) % 900000) + 1000


def typical_rows(data: dict, nonce_value: str, seed: int) -> list[dict]:
    spec = data["typical"]
    rows = []
    for index in range(spec["rows"]):
        rows.append(
            {
                "name": f"item-{nonce_value}-{index}",
                "score": (seed * (index + 3)) % spec["scoreModulus"],
                "active": (index % spec["inactiveEvery"]) != 0,
            }
        )
    return rows


def expected_output(workload: str, nonce_value: str, seed: int, domain: str, rows: list[dict]) -> str:
    if workload == WORKLOAD_HELLO:
        return f"hello {nonce_value} {seed * 2 + 7}\n"
    if workload == WORKLOAD_DIVERSE:
        return f"diverse {nonce_value} {seed * 2 + 7}\n"
    ordered = sorted((row for row in rows if row["active"]), key=lambda row: (-row["score"], row["name"]))
    lines = [f"domain={domain}"]
    lines.extend(f"{row['name']}|{row['score']}" for row in ordered)
    lines.append(f"count={len(ordered)}")
    return "\n".join(lines) + "\n"


def _json_literal(rows: list[dict]) -> str:
    return json.dumps(rows, separators=(",", ":"), ensure_ascii=True)


def fsharp_source(workload: str, nonce_value: str, seed: int, rows: list[dict]) -> str:
    if workload == WORKLOAD_HELLO:
        return (
            "let nonce = \"" + nonce_value + "\"\n"
            "let seed = " + str(seed) + "\n"
            "System.Console.Out.Write(\"hello \" + nonce + \" \" + string (seed * 2 + 7) + \"\\n\")\n"
            "System.Console.Out.Flush()\n"
        )
    payload = _json_literal(rows)
    return (
        "open System\n"
        "open System.Text.Json\n"
        "\n"
        "let nonce = \"" + nonce_value + "\"\n"
        "let seed = " + str(seed) + "\n"
        "let raw = \"\"\"" + payload + "\"\"\"\n"
        "let domain =\n"
        "    match Environment.GetEnvironmentVariable \"BENCH_DOMAIN\" with\n"
        "    | null -> \"<missing>\"\n"
        "    | value -> value\n"
        "let ordered =\n"
        "    (JsonDocument.Parse raw).RootElement.EnumerateArray()\n"
        "    |> Seq.filter (fun element -> element.GetProperty(\"active\").GetBoolean())\n"
        "    |> Seq.map (fun element -> element.GetProperty(\"name\").GetString(), element.GetProperty(\"score\").GetInt32())\n"
        "    |> Seq.sortBy (fun (name, score) -> -score, name)\n"
        "    |> Seq.toArray\n"
        "Console.Out.Write(\"domain=\" + domain + \"\\n\")\n"
        "for name, score in ordered do\n"
        "    Console.Out.Write(name + \"|\" + string score + \"\\n\")\n"
        "Console.Out.Write(\"count=\" + string ordered.Length + \"\\n\")\n"
        "Console.Out.Flush()\n"
    )


def _js_source(workload: str, nonce_value: str, seed: int, rows: list[dict], typed: bool) -> str:
    declare_nonce = f"const nonce: string = \"{nonce_value}\";" if typed else f"const nonce = \"{nonce_value}\";"
    declare_seed = f"const seed: number = {seed};" if typed else f"const seed = {seed};"
    if workload == WORKLOAD_HELLO:
        return declare_nonce + "\n" + declare_seed + "\n" + "process.stdout.write(\"hello \" + nonce + \" \" + String(seed * 2 + 7) + \"\\n\");\n"
    payload = _json_literal(rows)
    typed_items = (
        "const items: Array<[string, number, boolean]> = JSON.parse(raw).map("
        "(row: { name: string; score: number; active: boolean }): [string, number, boolean] => "
        "[row.name, row.score, row.active]);"
        if typed
        else "const items = JSON.parse(raw).map((row) => [row.name, row.score, row.active]);"
    )
    header = "type BenchRow = { name: string; score: number; active: boolean };\n" if typed else ""
    return (
        header
        + declare_nonce + "\n"
        + declare_seed + "\n"
        + f"const raw = `{payload}`;\n"
        + "const domain = process.env.BENCH_DOMAIN ?? \"<missing>\";\n"
        + typed_items + "\n"
        + "const ordered = items\n"
        + "  .filter(([, , active]) => active)\n"
        + "  .sort((a, b) => (b[1] - a[1]) || (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0));\n"
        + "let out = \"domain=\" + domain + \"\\n\";\n"
        + "for (const [name, score] of ordered) out += name + \"|\" + score + \"\\n\";\n"
        + "out += \"count=\" + ordered.length + \"\\n\";\n"
        + "process.stdout.write(out);\n"
    )


def _python_source(workload: str, nonce_value: str, seed: int, rows: list[dict]) -> str:
    header = "import sys\n\n"
    if workload == WORKLOAD_HELLO:
        return (
            header
            + "nonce = " + json.dumps(nonce_value) + "\n"
            + "seed = " + str(seed) + "\n"
            + "sys.stdout.buffer.write((\"hello \" + nonce + \" \" + str(seed * 2 + 7) + \"\\n\").encode(\"utf-8\"))\n"
        )
    payload = _json_literal(rows)
    return (
        header
        + "import json\nimport os\n\n"
        + "nonce = " + json.dumps(nonce_value) + "\n"
        + "seed = " + str(seed) + "\n"
        + "raw = " + json.dumps(payload) + "\n"
        + "domain = os.environ.get(\"BENCH_DOMAIN\") or \"<missing>\"\n"
        + "items = [(row[\"name\"], row[\"score\"], row[\"active\"]) for row in json.loads(raw)]\n"
        + "ordered = sorted((row for row in items if row[2]), key=lambda row: (-row[1], row[0]))\n"
        + "out = \"domain=\" + domain + \"\\n\"\n"
        + "out += \"\".join(name + \"|\" + str(score) + \"\\n\" for name, score, _ in ordered)\n"
        + "out += \"count=\" + str(len(ordered)) + \"\\n\"\n"
        + "sys.stdout.buffer.write(out.encode(\"utf-8\"))\n"
    )


def _powershell_source(workload: str, nonce_value: str, seed: int, rows: list[dict]) -> str:
    if workload == WORKLOAD_HELLO:
        return (
            f"$nonce = '{nonce_value}'\n"
            f"$seed = {seed}\n"
            "[Console]::Out.Write(\"hello $nonce $($seed * 2 + 7)`n\")\n"
            "[Console]::Out.Flush()\n"
        )
    payload = _json_literal(rows).replace("'", "''")
    return (
        f"$raw = '{payload}'\n"
        "$domain = if ([string]::IsNullOrEmpty($env:BENCH_DOMAIN)) { '<missing>' } else { $env:BENCH_DOMAIN }\n"
        "$items = @((ConvertFrom-Json $raw) | ForEach-Object { $_ })\n"
        "$ordered = @($items | Where-Object { $_.active } | Sort-Object @{ Expression = { -[int]$_.score } }, @{ Expression = { [string]$_.name } })\n"
        "$sb = [System.Text.StringBuilder]::new()\n"
        "[void]$sb.Append(\"domain=$domain`n\")\n"
        "foreach ($row in $ordered) {\n"
        "    [void]$sb.Append(\"$($row.name)|$($row.score)`n\")\n"
        "}\n"
        "[void]$sb.Append(\"count=$($ordered.Count)`n\")\n"
        "[Console]::Out.Write($sb.ToString())\n"
        "[Console]::Out.Flush()\n"
    )


def _diverse_source(ext: str, nonce_value: str, seed: int) -> str:
    variant = (int(nonce_value.split("-")[0][1:]) - 1) % 4
    if ext == "fsx":
        setup = (
            'type Input = { Value: int }\ntype Operation = | Twice of Input | Identity of int\n'
            'let op = Twice { Value = seed }\n'
            'let value = match op with Twice { Value = n } -> n * 2 + 7 | Identity n -> n',
            'let value = [|seed; seed; 7|] |> Array.map id |> Seq.sum',
            'let value = try if seed > 0 then failwith "positive" else seed with _ -> seed * 2 + 7',
            'let value = System.Text.StringBuilder().Append(seed * 2).Append(" ").Append(7).ToString().Split()\n'
            '            |> Array.sumBy int',
        )[variant]
        return f'let seed = {seed}\n{setup}\nSystem.Console.Out.Write(sprintf "diverse {nonce_value} %d\\n" value)\n'
    if ext == "ps1":
        setup = (
            "$op = @{ kind = 'twice'; input = @{ value = $seed } }\n"
            "$value = if ($op.kind -eq 'twice') { $op.input.value * 2 + 7 } else { $op.input.value }",
            "$value = 0; foreach ($n in @($seed, $seed, 7)) { $value += $n }",
            "try { if ($seed -gt 0) { throw 'positive' }; $value = $seed } catch { $value = $seed * 2 + 7 }",
            "$value = 0; foreach ($p in (\"$($seed * 2) 7\").Split(' ')) { $value += [int]$p }",
        )[variant]
        return f"$seed = {seed}\n{setup}\n[Console]::Out.Write(\"diverse {nonce_value} $value`n\")\n[Console]::Out.Flush()\n"
    if ext == "py":
        setup = (
            'op = ("twice", {"value": seed})\nmatch op:\n    case ("twice", {"value": n}): value = n * 2 + 7\n    case (_, n): value = n',
            'value = sum(map(lambda n: n, [seed, seed, 7]))',
            'try:\n    if seed > 0: raise ValueError("positive")\n    value = seed\nexcept ValueError:\n    value = seed * 2 + 7',
            'value = sum(map(int, " ".join([str(seed * 2), str(7)]).split()))',
        )[variant]
        return f'import sys\nseed = {seed}\n{setup}\nsys.stdout.buffer.write(f"diverse {nonce_value} {{value}}\\n".encode())\n'
    setup = (
        'const op = { kind: "twice", input: { value: seed } };\n'
        'const value = op.kind === "twice" ? op.input.value * 2 + 7 : op.input.value;',
        'const value = [seed, seed, 7].map(n => n).reduce((a, b) => a + b, 0);',
        'let value; try { if (seed > 0) throw new Error("positive"); value = seed; } catch { value = seed * 2 + 7; }',
        'const value = [String(seed * 2), String(7)].join(" ").split(" ").reduce((a, b) => a + Number(b), 0);',
    )[variant]
    return f'const seed = {seed};\n{setup}\nprocess.stdout.write(`diverse {nonce_value} ${{value}}\\n`);\n'


def render_source(runner_id: str, runner_kind: str, ext: str, workload: str, nonce_value: str, seed: int, rows: list[dict]) -> str:
    if workload == WORKLOAD_DIVERSE:
        return _diverse_source(ext, nonce_value, seed)
    if ext == "fsx":
        return fsharp_source(workload, nonce_value, seed, rows)
    if runner_kind == "node":
        return _js_source(workload, nonce_value, seed, rows, typed=ext == "ts")
    if ext == "py":
        return _python_source(workload, nonce_value, seed, rows)
    if ext == "ps1":
        return _powershell_source(workload, nonce_value, seed, rows)
    raise ValueError(f"no source generator for runner {runner_id}")
