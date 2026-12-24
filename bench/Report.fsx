#load "Modes.fsx"
#load "Latency.fsx"

open System
open System.Globalization
open Measure
open Modes

type Verdict = { Label: string; Detail: string; Pass: bool }

type Threshold = { Actual: float; Limit: string; Pass: bool }

type HostInfo =
    { Host: string
      Platform: string
      Processor: string
      Runtime: string
      Dotnet: string option
      Bun: string option
      Node: string option
      Python: string option
      Pwsh: string option
      Powershell: string option
      BenchmarkDotNet: string
      FsionTfm: string
      FsionBinary: string
      FsiondBinary: string
      FsionSizeBytes: int64 option }

type RoundDetail =
    { Round: int
      Nonce: string
      FsharpSourceSha256: string
      OutputSha256: string
      Verified: bool }

type Results =
    { Schema: int
      StartedAt: string
      FinishedAt: string
      Salt: string
      Rounds: int
      WarmupRounds: int
      Workloads: string list
      PresentRunners: string list
      Skipped: string list
      FsiRunnerId: string option
      Environment: HostInfo
      Aggregates: Map<string, Map<string, Stats>>
      TimingsMs: Map<string, Map<string, float list>>
      RoundsDetail: Map<string, RoundDetail list>
      Burst: Burst option
      AdaptiveBurst: AdaptiveBurst option
      Batch: Batch option
      Phases: Phases option
      Goal0006: Map<string, Threshold>
      Ac07: {| MinSpeedupOverFsi: float; MaxRatioToBun: float; Verdicts: Verdict list |}
      BenchmarkDotNetArtifacts: string
      ResultsPath: string }

let environment (summary: BenchmarkDotNet.Reports.Summary) (tfm: string) (fsion: string) (fsiond: string) : HostInfo =
    let host = summary.HostEnvironmentInfo
    let psVersion = [ "-NoProfile"; "-Command"; "$PSVersionTable.PSVersion.ToString()" ]
    { Host = hostName ()
      Platform = host.Os.Value.ToString()
      Processor = host.Cpu.Value.ProcessorName
      Runtime = host.RuntimeVersion
      Dotnet = commandVersion [ "dotnet"; "--version" ]
      Bun = commandVersion [ "bun"; "--version" ]
      Node = commandVersion [ "node"; "--version" ]
      Python = commandVersion [ (if isWindows then "python" else "python3"); "--version" ] |> Option.map _.Replace("Python ", "")
      Pwsh = commandVersion ("pwsh" :: psVersion)
      Powershell = commandVersion ("powershell" :: psVersion)
      BenchmarkDotNet = host.BenchmarkDotNetVersion
      FsionTfm = tfm
      FsionBinary = fsion
      FsiondBinary = fsiond
      FsionSizeBytes = if IO.File.Exists fsion then Some(IO.FileInfo(fsion).Length) else None }

let private medianOf (results: Map<string, Map<string, Stats>>) workload runner =
    results |> Map.tryFind workload |> Option.bind (Map.tryFind runner) |> Option.map _.Median

let private f3 (value: float) = value.ToString("F3", CultureInfo.InvariantCulture)
let private f2 (value: float) = value.ToString("F2", CultureInfo.InvariantCulture)

let ac07Verdicts (data: BenchData) (aggregates: Map<string, Map<string, Stats>>) (fsiRunnerId: string option) : Verdict list =
    let typical = Workloads.Typical
    [ match medianOf aggregates typical "fsion", fsiRunnerId |> Option.bind (medianOf aggregates typical) with
      | Some fsion, Some fsi ->
          let speedup = fsi / fsion
          yield
              { Label = "fsion >= 20x median speedup over dotnet fsi (typical)"
                Detail = $"{f2 speedup}x (fsion {formatMs fsion} ms vs fsi {formatMs fsi} ms)"
                Pass = speedup >= data.Ac07.MinSpeedupOverFsi }
      | _ -> ()
      match medianOf aggregates typical "fsion", medianOf aggregates typical "bun" with
      | Some fsion, Some bun ->
          let ratio = fsion / bun
          yield
              { Label = "fsion reaches bun-class latency (typical)"
                Detail = $"fsion is {f3 ratio}x bun's median (fsion {formatMs fsion} ms vs bun {formatMs bun} ms)"
                Pass = ratio <= data.Ac07.MaxRatioToBun }
      | _ -> () ]

let goal0006 (aggregates: Map<string, Map<string, Stats>>) (burst: Burst option) : Map<string, Threshold> =
    let baselines = Map.ofList [ Workloads.Typical, 84.9; Workloads.Diverse, 75.6 ]
    [ for name in [ Workloads.Hello; Workloads.Typical; Workloads.Diverse ] do
          match medianOf aggregates name "fsion" with
          | None -> ()
          | Some median ->
              match medianOf aggregates name "dotnet-fsi" with
              | Some fsi ->
                  let speedup = fsi / median
                  let limit = if name = Workloads.Hello then 50.0 else 40.0
                  yield $"{name} FSI speedup", { Actual = speedup; Limit = $">= {limit}x"; Pass = speedup >= limit }
              | None -> ()
              match name, medianOf aggregates name "bun" with
              | Workloads.Hello, Some bun ->
                  yield
                      "hello fsion minus bun ms",
                      { Actual = median - bun
                        Limit = "<= 3 ms or <= 1.05x bun"
                        Pass = median <= max (bun + 3.0) (1.05 * bun) }
              | _ -> ()
              match baselines.TryFind name with
              | Some baseline ->
                  yield $"{name} fsion median ms", { Actual = median; Limit = $"< {baseline} ms"; Pass = median < baseline }
              | None -> ()
      match burst, medianOf aggregates Workloads.Typical "fsion" with
      | Some burst, Some typical ->
          let fsion = burst.Runners.["fsion"].Stats
          let ratio = fsion.Median / typical
          let alive = float burst.After.AliveDisposedSessions
          yield "burst median vs spaced typical", { Actual = ratio; Limit = "<= 1.25x"; Pass = ratio <= 1.25 }
          yield "burst max ms", { Actual = fsion.Max; Limit = "< 750 ms"; Pass = fsion.Max < 750.0 }
          yield "burst alive disposed", { Actual = alive; Limit = "zero"; Pass = alive = 0.0 }
      | _ -> () ]
    |> Map.ofList

let private statsRow (label: string) (s: Stats) =
    $"| {label} | {formatMs s.Median} | {formatMs s.Mean} | {formatMs s.Stdev} | {formatMs s.Min} | {formatMs s.P95} | {formatMs s.Max} | {s.N} |"

let private short (hash: string) = hash.Substring(0, 16) + "…"

let markdown (results: Results) (bdnSummary: string) : string =
    let env = results.Environment
    let opt (value: string option) = value |> Option.defaultValue "not found"
    let lines = ResizeArray<string>()
    let add (line: string) = lines.Add line
    let addAll (items: string seq) = lines.AddRange items
    addAll
        [ "# Unseen-Script Benchmark Report"
          ""
          "Generated by `dotnet fsi bench/run-bench.fsx` with BenchmarkDotNet (`RunStrategy.Monitoring`, one process "
          + "invocation per iteration). Every iteration renders a fresh F#/TS/JS/Python/PowerShell script from a per-run salt "
          + "and the iteration index; an iteration only counts after the runner exited 0 with byte-identical stdout."
          ""
          "## Environment"
          ""
          "| Item | Value |"
          "|---|---|"
          $"| Host | `{env.Host}` |"
          $"| Platform | `{env.Platform}` |"
          $"| Processor | `{env.Processor}` |"
          $"| Harness runtime | {env.Runtime} |"
          $"| BenchmarkDotNet | {env.BenchmarkDotNet} |"
          $"| .NET SDK | {opt env.Dotnet} |"
          $"| bun | {opt env.Bun} |"
          $"| node | {opt env.Node} |"
          $"| python | {opt env.Python} |"
          $"| pwsh | {opt env.Pwsh} |"
          $"| powershell | {opt env.Powershell} |"
          $"| fsion TFM | `{env.FsionTfm}` |"
          $"""| fsion binary | `{env.FsionBinary}` ({env.FsionSizeBytes |> Option.map string |> Option.defaultValue "?"} bytes) |"""
          $"| fsiond binary | `{env.FsiondBinary}` |"
          $"| Harness salt | `{results.Salt}` |"
          $"| Measured iterations | {results.Rounds} per case (+{results.WarmupRounds} warmup, discarded) |"
          $"""| Workloads | {String.Join(", ", results.Workloads)} |"""
          $"""| Skipped runners | {(if results.Skipped.IsEmpty then "none" else String.Join("; ", results.Skipped))} |"""
          $"| Started (local) | {results.StartedAt} |"
          ""
          "## Verification"
          ""
          $"All {results.Rounds} measured iterations of every case across {results.PresentRunners.Length} runners "
          + $"""({String.Join(", ", results.PresentRunners)}) exited 0 with byte-identical stdout. Rows below are the fsion """
          + "iterations; every runner's nonces and hashes are in the raw results."
          ""
          "| Workload | Iteration | Nonce | Source SHA-256 (F#) | Output SHA-256 | Verified |"
          "|---|---|---|---|---|---|" ]
    for workload in results.Workloads do
        for detail in results.RoundsDetail |> Map.tryFind workload |> Option.defaultValue [] do
            add
                $"""| {workload} | {detail.Round} | `{detail.Nonce}` | `{short detail.FsharpSourceSha256}` | `{short detail.OutputSha256}` | {(if detail.Verified then "yes" else "NO")} |"""
    addAll [ ""; "## Latency (milliseconds, per process invocation)"; "" ]
    for workload in results.Workloads do
        let aggregates = results.Aggregates.[workload]
        addAll [ $"### {workload}"; ""; "| Runner | Median | Mean | Stdev | Min | p95 | Max | n |"; "|---|---|---|---|---|---|---|---|" ]
        for runner in results.PresentRunners do
            aggregates.TryFind runner |> Option.iter (statsRow runner >> add)
        add ""
        match aggregates.TryFind "fsion" with
        | Some fsion ->
            addAll [ "| Comparison | Median ratio | Threshold | Verdict |"; "|---|---|---|---|" ]
            match results.FsiRunnerId |> Option.bind aggregates.TryFind with
            | Some fsi ->
                let speedup = fsi.Median / fsion.Median
                let verdict = if speedup >= results.Ac07.MinSpeedupOverFsi then "PASS" else "FAIL"
                add $"| fsion vs dotnet fsi | {f2 speedup}x faster | >= {results.Ac07.MinSpeedupOverFsi:F0}x | {verdict} |"
            | None -> ()
            match aggregates.TryFind "bun" with
            | Some bun ->
                let ratio = fsion.Median / bun.Median
                let verdict = if ratio <= results.Ac07.MaxRatioToBun then "PASS" else "FAIL"
                add $"| fsion vs bun | {f3 ratio}x bun's median | <= {f2 results.Ac07.MaxRatioToBun}x | {verdict} |"
            | None -> ()
            add ""
            if workload = Workloads.Typical then
                let perIteration = results.TimingsMs.[workload].["fsion"]
                let outliers = perIteration |> List.filter (fun value -> value > fsion.Median * 5.0)
                add $"""fsion per-iteration timings ({workload}, ms): {String.Join(", ", perIteration |> List.map formatMs)}"""
                add ""
                add (
                    $"Iterations above 5x the fsion median (possible cold claims): {outliers.Length}"
                    + (if outliers.IsEmpty then "" else " — " + String.Join(", ", outliers |> List.map formatMs))
                )
                add ""
        | None -> ()
    addAll [ "### BenchmarkDotNet summary"; ""; bdnSummary; "" ]
    let sampleRow (label: string) (s: Sampled) =
        $"""| {label} | {String.Join(", ", s.IndividualMs |> List.map formatMs)} | {formatMs s.Stats.Median} | {formatMs s.Stats.P95} | {formatMs s.Stats.Max} |"""
    match results.Burst with
    | Some burst ->
        addAll [ "## Zero-gap burst"; ""; "| Runner | Individual ms | Median | p95 | Max |"; "|---|---|---|---|---|" ]
        for KeyValue(runner, samples) in burst.Runners do
            add (sampleRow runner samples)
        addAll
            [ ""
              $"ColdClaims delta: {burst.ColdClaimsDelta}; post-idle AliveDisposedSessions: {burst.After.AliveDisposedSessions}."
              "" ]
    | None -> ()
    match results.AdaptiveBurst with
    | Some adaptive ->
        addAll
            [ $"## Adaptive-pool {adaptive.Samples.IndividualMs.Length}-script burst"
              ""
              "Daemon started without warmup at the baseline warm depth, then ran the same fresh `typical` "
              + "scripts sequentially with zero gap; the pool scales on misses up to its configured maximum."
              ""
              "| Runner | Individual ms | Median | p95 | Max |"
              "|---|---|---|---|---|"
              sampleRow adaptive.Runner adaptive.Samples
              ""
              $"Pool target {adaptive.Before.PoolTarget} -> {adaptive.After.PoolTarget}; warm {adaptive.Before.PoolWarm} -> "
              + $"{adaptive.After.PoolWarm}; ColdClaims delta {adaptive.ColdClaimsDelta}; "
              + $"executed delta {adaptive.After.Executed - adaptive.Before.Executed}."
              "" ]
    | None -> ()
    match results.Batch with
    | Some batch ->
        let cliRow (label: string) (s: Sampled) =
            $"| {label} | {formatMs s.TotalMs} | {formatMs s.Stats.Mean} | {formatMs s.Stats.Median} | {formatMs s.Stats.P95} | {batch.Items} |"
        addAll
            [ "## Batch mode"
              ""
              $"One `fsion batch` process carried {batch.Items} fresh `typical` NDJSON items; CLI rows are "
              + $"{batch.Items} separate process invocations of the same generated scripts. The batch row's "
              + "mean / item is whole-process wall time divided by item count; CLI median and p95 are per run."
              ""
              "| Path | Total ms | Mean / item (wall) ms | Median / run ms | p95 / run ms | Items |"
              "|---|---:|---:|---:|---:|---:|"
              $"| fsion batch (one process) | {formatMs batch.FsionBatch.TotalMs} | {formatMs batch.FsionBatch.PerItemMs} | — | — | {batch.Items} |"
              cliRow "fsion CLI (separate processes)" batch.FsionCli
              match batch.DotnetFsiCli with
              | Some fsi -> cliRow "dotnet fsi CLI (separate processes)" fsi
              | None ->
                  let reason = batch.DotnetFsiError |> Option.defaultValue "dotnet-fsi runner not present"
                  $"| dotnet fsi CLI | — | — | — | — | {reason} |"
              ""
              "All batch items exited 0 with byte-identical stdout and matching item ids; "
              + "batch is a buffered NDJSON lane (not live streaming)."
              "" ]
    | None -> ()
    match results.Phases with
    | Some phases ->
        let cell key = formatMs phases.Medians.[key]
        addAll
            [ "## Typical phase probe"
              ""
              "Separate spaced runs with daemon logging enabled; not part of the benchmark aggregates."
              "FCS includes evaluation bookkeeping. Daemon gate/release includes worker scheduling and claim; "
              + "client + IPC is the residual from process wall time minus the daemon's execution interval."
              ""
              "| Wall | Client + IPC | Daemon gate/release | FCS compile + exec | n |"
              "|---|---|---|---|---|"
              $"""| {cell "wallMs"} | {cell "clientIpcMs"} | {cell "daemonGateReleaseMs"} | {cell "fcsMs"} | {phases.Samples.Length} |"""
              "" ]
    | None -> ()
    if not results.Goal0006.IsEmpty then
        addAll [ "## Goal 0006 thresholds"; "" ]
        for KeyValue(label, threshold) in results.Goal0006 do
            add $"""- {label}: {f3 threshold.Actual} ({threshold.Limit}) — {(if threshold.Pass then "PASS" else "FAIL")}"""
        add ""
    addAll [ "## AC-07 Verdict"; "" ]
    let verdicts = results.Ac07.Verdicts
    if verdicts.IsEmpty then add "No comparison could be evaluated (fsion or dotnet fsi missing)."
    for verdict in verdicts do
        add $"""- **{verdict.Label}**: {verdict.Detail} — {(if verdict.Pass then "PASS" else "FAIL")}"""
    let overall = not verdicts.IsEmpty && verdicts |> List.forall _.Pass
    addAll
        [ ""
          $"""Overall AC-07 (on this host, this run): **{(if overall then "PASS" else "FAIL")}**"""
          ""
          "## Raw Results"
          ""
          $"Raw per-iteration timings and hashes: `{results.ResultsPath}`. BenchmarkDotNet exports: `{results.BenchmarkDotNetArtifacts}`."
          "" ]
    String.Join("\n", lines)
