module Workloads

open System
open System.Security.Cryptography
open System.Text
open System.Text.Encodings.Web
open System.Text.Json

[<Literal>]
let Hello = "hello"

[<Literal>]
let Typical = "typical"

[<Literal>]
let Diverse = "diverse"

type Row = { Name: string; Score: int; Active: bool }

type TypicalSpec = { Rows: int; ScoreModulus: int; InactiveEvery: int }

let sha256Hex (bytes: byte[]) : string =
    Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

let sha256Text (text: string) : string = sha256Hex (Encoding.UTF8.GetBytes text)

let nonce (salt: string) (roundIndex: int) (workload: string) : string * int =
    let head = (sha256Text $"{salt}:{roundIndex}:{workload}").Substring(0, 8)
    sprintf "r%03d-%s" roundIndex head, int (Convert.ToUInt64(head, 16) % 900000UL) + 1000

let typicalRows (spec: TypicalSpec) (nonceValue: string) (seed: int) : Row list =
    [ for index in 0 .. spec.Rows - 1 ->
          { Name = $"item-{nonceValue}-{index}"
            Score = (seed * (index + 3)) % spec.ScoreModulus
            Active = index % spec.InactiveEvery <> 0 } ]

let expectedOutput (workload: string) (nonceValue: string) (seed: int) (domain: string) (rows: Row list) : string =
    match workload with
    | Hello -> $"hello {nonceValue} {seed * 2 + 7}\n"
    | Diverse -> $"diverse {nonceValue} {seed * 2 + 7}\n"
    | _ ->
        let ordered = rows |> List.filter _.Active |> List.sortBy (fun row -> -row.Score, row.Name)
        let lines =
            [ yield "domain=" + domain
              for row in ordered -> $"{row.Name}|{row.Score}"
              yield $"count={ordered.Length}" ]
        String.Join("\n", lines) + "\n"

let private rowsJson = JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

let private plainJson = JsonSerializerOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let jsonLiteral (rows: Row list) : string = JsonSerializer.Serialize(rows, rowsJson)

let private quoted (text: string) : string = JsonSerializer.Serialize(text, plainJson)

let fsharpSource (workload: string) (nonceValue: string) (seed: int) (rows: Row list) : string =
    if workload = Hello then
        "let nonce = \"" + nonceValue + "\"\n"
        + "let seed = " + string seed + "\n"
        + "System.Console.Out.Write(\"hello \" + nonce + \" \" + string (seed * 2 + 7) + \"\\n\")\n"
        + "System.Console.Out.Flush()\n"
    else
        "open System\n"
        + "open System.Text.Json\n"
        + "\n"
        + "let nonce = \"" + nonceValue + "\"\n"
        + "let seed = " + string seed + "\n"
        + "let raw = \"\"\"" + jsonLiteral rows + "\"\"\"\n"
        + "let domain =\n"
        + "    match Environment.GetEnvironmentVariable \"BENCH_DOMAIN\" with\n"
        + "    | null -> \"<missing>\"\n"
        + "    | value -> value\n"
        + "let ordered =\n"
        + "    (JsonDocument.Parse raw).RootElement.EnumerateArray()\n"
        + "    |> Seq.filter (fun element -> element.GetProperty(\"active\").GetBoolean())\n"
        + "    |> Seq.map (fun element -> element.GetProperty(\"name\").GetString(), element.GetProperty(\"score\").GetInt32())\n"
        + "    |> Seq.sortBy (fun (name, score) -> -score, name)\n"
        + "    |> Seq.toArray\n"
        + "Console.Out.Write(\"domain=\" + domain + \"\\n\")\n"
        + "for name, score in ordered do\n"
        + "    Console.Out.Write(name + \"|\" + string score + \"\\n\")\n"
        + "Console.Out.Write(\"count=\" + string ordered.Length + \"\\n\")\n"
        + "Console.Out.Flush()\n"

let private jsSource (workload: string) (nonceValue: string) (seed: int) (rows: Row list) (typed: bool) : string =
    let declareNonce =
        if typed then $"const nonce: string = \"{nonceValue}\";" else $"const nonce = \"{nonceValue}\";"
    let declareSeed = if typed then $"const seed: number = {seed};" else $"const seed = {seed};"
    if workload = Hello then
        declareNonce + "\n" + declareSeed + "\n"
        + "process.stdout.write(\"hello \" + nonce + \" \" + String(seed * 2 + 7) + \"\\n\");\n"
    else
        let items =
            if typed then
                "const items: Array<[string, number, boolean]> = JSON.parse(raw).map("
                + "(row: { name: string; score: number; active: boolean }): [string, number, boolean] => "
                + "[row.name, row.score, row.active]);"
            else
                "const items = JSON.parse(raw).map((row) => [row.name, row.score, row.active]);"
        let header = if typed then "type BenchRow = { name: string; score: number; active: boolean };\n" else ""
        header
        + declareNonce + "\n"
        + declareSeed + "\n"
        + "const raw = `" + jsonLiteral rows + "`;\n"
        + "const domain = process.env.BENCH_DOMAIN ?? \"<missing>\";\n"
        + items + "\n"
        + "const ordered = items\n"
        + "  .filter(([, , active]) => active)\n"
        + "  .sort((a, b) => (b[1] - a[1]) || (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0));\n"
        + "let out = \"domain=\" + domain + \"\\n\";\n"
        + "for (const [name, score] of ordered) out += name + \"|\" + score + \"\\n\";\n"
        + "out += \"count=\" + ordered.length + \"\\n\";\n"
        + "process.stdout.write(out);\n"

let private pythonSource (workload: string) (nonceValue: string) (seed: int) (rows: Row list) : string =
    let header = "import sys\n\n"
    if workload = Hello then
        header
        + "nonce = " + quoted nonceValue + "\n"
        + "seed = " + string seed + "\n"
        + "sys.stdout.buffer.write((\"hello \" + nonce + \" \" + str(seed * 2 + 7) + \"\\n\").encode(\"utf-8\"))\n"
    else
        header
        + "import json\nimport os\n\n"
        + "nonce = " + quoted nonceValue + "\n"
        + "seed = " + string seed + "\n"
        + "raw = " + quoted (jsonLiteral rows) + "\n"
        + "domain = os.environ.get(\"BENCH_DOMAIN\") or \"<missing>\"\n"
        + "items = [(row[\"name\"], row[\"score\"], row[\"active\"]) for row in json.loads(raw)]\n"
        + "ordered = sorted((row for row in items if row[2]), key=lambda row: (-row[1], row[0]))\n"
        + "out = \"domain=\" + domain + \"\\n\"\n"
        + "out += \"\".join(name + \"|\" + str(score) + \"\\n\" for name, score, _ in ordered)\n"
        + "out += \"count=\" + str(len(ordered)) + \"\\n\"\n"
        + "sys.stdout.buffer.write(out.encode(\"utf-8\"))\n"

let private powershellSource (workload: string) (nonceValue: string) (seed: int) (rows: Row list) : string =
    if workload = Hello then
        $"$nonce = '{nonceValue}'\n"
        + $"$seed = {seed}\n"
        + "[Console]::Out.Write(\"hello $nonce $($seed * 2 + 7)`n\")\n"
        + "[Console]::Out.Flush()\n"
    else
        "$raw = '" + (jsonLiteral rows).Replace("'", "''") + "'\n"
        + "$domain = if ([string]::IsNullOrEmpty($env:BENCH_DOMAIN)) { '<missing>' } else { $env:BENCH_DOMAIN }\n"
        + "$items = @((ConvertFrom-Json $raw) | ForEach-Object { $_ })\n"
        + "$ordered = @($items | Where-Object { $_.active } | Sort-Object @{ Expression = { -[int]$_.score } }, @{ Expression = { [string]$_.name } })\n"
        + "$sb = [System.Text.StringBuilder]::new()\n"
        + "[void]$sb.Append(\"domain=$domain`n\")\n"
        + "foreach ($row in $ordered) {\n"
        + "    [void]$sb.Append(\"$($row.name)|$($row.score)`n\")\n"
        + "}\n"
        + "[void]$sb.Append(\"count=$($ordered.Count)`n\")\n"
        + "[Console]::Out.Write($sb.ToString())\n"
        + "[Console]::Out.Flush()\n"

let private diverseSource (ext: string) (nonceValue: string) (seed: int) : string =
    let variant = (int (nonceValue.Split('-').[0].Substring 1) - 1) % 4
    match ext with
    | "fsx" ->
        let setup =
            [| "type Input = { Value: int }\ntype Operation = | Twice of Input | Identity of int\n"
               + "let op = Twice { Value = seed }\n"
               + "let value = match op with Twice { Value = n } -> n * 2 + 7 | Identity n -> n"
               "let value = [|seed; seed; 7|] |> Array.map id |> Seq.sum"
               "let value = try if seed > 0 then failwith \"positive\" else seed with _ -> seed * 2 + 7"
               "let value = System.Text.StringBuilder().Append(seed * 2).Append(\" \").Append(7).ToString().Split()\n"
               + "            |> Array.sumBy int" |].[variant]
        $"let seed = {seed}\n{setup}\nSystem.Console.Out.Write(sprintf \"diverse {nonceValue} %%d\\n\" value)\n"
    | "ps1" ->
        let setup =
            [| "$op = @{ kind = 'twice'; input = @{ value = $seed } }\n"
               + "$value = if ($op.kind -eq 'twice') { $op.input.value * 2 + 7 } else { $op.input.value }"
               "$value = 0; foreach ($n in @($seed, $seed, 7)) { $value += $n }"
               "try { if ($seed -gt 0) { throw 'positive' }; $value = $seed } catch { $value = $seed * 2 + 7 }"
               "$value = 0; foreach ($p in (\"$($seed * 2) 7\").Split(' ')) { $value += [int]$p }" |].[variant]
        $"$seed = {seed}\n{setup}\n[Console]::Out.Write(\"diverse {nonceValue} $value`n\")\n[Console]::Out.Flush()\n"
    | "py" ->
        let setup =
            [| "op = (\"twice\", {\"value\": seed})\nmatch op:\n    case (\"twice\", {\"value\": n}): value = n * 2 + 7\n    case (_, n): value = n"
               "value = sum(map(lambda n: n, [seed, seed, 7]))"
               "try:\n    if seed > 0: raise ValueError(\"positive\")\n    value = seed\nexcept ValueError:\n    value = seed * 2 + 7"
               "value = sum(map(int, \" \".join([str(seed * 2), str(7)]).split()))" |].[variant]
        $"import sys\nseed = {seed}\n{setup}\nsys.stdout.buffer.write(f\"diverse {nonceValue} {{value}}\\n\".encode())\n"
    | _ ->
        let setup =
            [| "const op = { kind: \"twice\", input: { value: seed } };\n"
               + "const value = op.kind === \"twice\" ? op.input.value * 2 + 7 : op.input.value;"
               "const value = [seed, seed, 7].map(n => n).reduce((a, b) => a + b, 0);"
               "let value; try { if (seed > 0) throw new Error(\"positive\"); value = seed; } catch { value = seed * 2 + 7; }"
               "const value = [String(seed * 2), String(7)].join(\" \").split(\" \").reduce((a, b) => a + Number(b), 0);" |].[variant]
        $"const seed = {seed};\n{setup}\nprocess.stdout.write(`diverse {nonceValue} ${{value}}\\n`);\n"

let renderSource (runnerId: string) (kind: string) (ext: string) (workload: string) (nonceValue: string) (seed: int) (rows: Row list) : string =
    if workload = Diverse then diverseSource ext nonceValue seed
    elif ext = "fsx" then fsharpSource workload nonceValue seed rows
    elif kind = "node" then jsSource workload nonceValue seed rows (ext = "ts")
    elif ext = "py" then pythonSource workload nonceValue seed rows
    elif ext = "ps1" then powershellSource workload nonceValue seed rows
    else failwithf "no source generator for runner %s" runnerId
