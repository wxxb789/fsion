#load "Measure.fsx"

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open Fsion.Protocol
open Measure

type Sampled =
    { IndividualMs: float list
      TotalMs: float
      Stats: Stats }

let sampled (values: float list) =
    { IndividualMs = values
      TotalMs = List.sum values
      Stats = stats values }

type Burst =
    { Runners: Map<string, Sampled>
      Nonces: string list
      OutputSha256: string list
      ColdClaimsDelta: int
      Before: MetricsInfo
      After: MetricsInfo }

type AdaptiveBurst =
    { Runner: string
      Samples: Sampled
      ColdClaimsDelta: int
      OutputSha256: string list
      Before: MetricsInfo
      After: MetricsInfo }

type BatchLane =
    { TotalMs: float
      PerItemMs: float
      OutputsVerified: bool
      OutputSha256: string list }

type Batch =
    { Items: int
      FsionBatch: BatchLane
      FsionCli: Sampled
      DotnetFsiCli: Sampled option
      DotnetFsiError: string option }

type PhaseSample =
    { Nonce: string
      WallMs: float
      FcsMs: float
      DaemonGateReleaseMs: float
      ClientIpcMs: float }

type Phases =
    { Samples: PhaseSample list
      Medians: Map<string, float> }

type Plan =
    { Nonce: string
      Seed: int
      Rows: Workloads.Row list
      Expected: byte[] }

let typicalPlan (data: BenchData) (salt: string) (index: int) (lane: string) : Plan =
    let nonceValue, seed = Workloads.nonce salt index lane
    let rows = Workloads.typicalRows data.Typical nonceValue seed
    { Nonce = nonceValue
      Seed = seed
      Rows = rows
      Expected = Encoding.UTF8.GetBytes(Workloads.expectedOutput Workloads.Typical nonceValue seed (domainOf data) rows) }

let private compactJson =
    JsonSerializerOptions(Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let private sameBytes (a: byte[]) (b: byte[]) = ReadOnlySpan(a).SequenceEqual(ReadOnlySpan b)

let verified (result: RunResult) (expected: byte[]) =
    result.Exit = Some 0 && sameBytes result.Stdout expected

let private fsionCommand (fsion: Runner) (args: string list) = fsion.Command @ args

let warmPool (fsion: Runner) (poolSize: int) workDir env timeout (label: string) =
    let warm = runCommand (fsionCommand fsion [ "--pool-size"; string poolSize; "warmup" ]) workDir env timeout None
    if warm.Exit <> Some 0 || not (warm.StdoutText.Contains "warm=True") then
        fail $"{label} warmup did not fill a warm pool (exit=%A{warm.Exit}): {warm.StdoutText.Trim()} {warm.StderrText}"
    warm.StdoutText.Trim()

let stopDaemon (fsion: Runner) workDir env (timeout: TimeSpan) =
    runCommand (fsionCommand fsion [ "daemon"; "stop" ]) workDir env (min timeout (TimeSpan.FromSeconds 60.0)) None

/// Zero-gap burst of fresh `typical` scripts against a pool pre-filled to `burstRuns`.
let burst (runners: Runner list) (data: BenchData) workDir (env: ChildEnv) timeout salt : Burst =
    let plans =
        [ for index in 1 .. data.BurstRuns ->
              let plan = typicalPlan data salt index "burst"
              let scripts =
                  runners
                  |> List.map (fun runner ->
                      runner.Id,
                      writeScript workDir $"burst-%02d{index}.{runner.Ext}"
                          (Workloads.renderSource runner.Id runner.Kind runner.Ext Workloads.Typical plan.Nonce plan.Seed plan.Rows))
                  |> Map.ofList
              plan, scripts ]
    let before = readMetrics (pipeOf env) timeout
    if before.PoolTarget = 0 || before.PoolWarm <> before.PoolTarget then
        fail $"burst requires a full warm pool, got %A{before}"
    let measured =
        runners
        |> List.map (fun runner ->
            runner.Id,
            plans
            |> List.map (fun (plan, scripts) ->
                let result = runScript runner scripts.[runner.Id] workDir env timeout
                if not (verified result plan.Expected) then
                    fail $"burst {runner.Id} {plan.Nonce}: exit=%A{result.Exit}, {result.StderrText}"
                result.Ms)
            |> sampled)
        |> Map.ofList
    Thread.Sleep 750
    let after = readMetrics (pipeOf env) timeout
    if after.Executed - before.Executed <> plans.Length then fail "burst execution count mismatch"
    { Runners = measured
      Nonces = plans |> List.map (fun (plan, _) -> plan.Nonce)
      OutputSha256 = plans |> List.map (fun (plan, _) -> Workloads.sha256Hex plan.Expected)
      ColdClaimsDelta = after.ColdClaims - before.ColdClaims
      Before = before
      After = after }

/// Daemon started without warmup at the baseline warm depth; the adaptive pool scales on misses.
let adaptiveBurst (fsion: Runner) (data: BenchData) workDir (env: ChildEnv) (timeout: TimeSpan) salt : AdaptiveBurst =
    let count = data.BurstRuns
    let env = env |> withEnv [ (PipeEnvironmentVariable, pipeOf env + "-adaptive") ]
    let start = runCommand (fsionCommand fsion [ "--pool-size"; string count; "daemon"; "start" ]) workDir env timeout None
    if start.Exit <> Some 0 then fail $"adaptive burst daemon start failed: {start.StderrText}"
    try
        let before =
            waitForMetrics (pipeOf env) (DateTime.UtcNow + timeout) (fun metrics -> metrics.PoolWarm >= 1)
            |> Option.defaultWith (fun () -> fail "adaptive burst daemon did not become ready with a baseline warm session")
        let plans = [ for index in 1 .. count -> index, typicalPlan data salt index "adaptive" ]
        let values =
            plans
            |> List.map (fun (index, plan) ->
                let script =
                    writeScript workDir $"adaptive-%02d{index}.fsx"
                        (Workloads.fsharpSource Workloads.Typical plan.Nonce plan.Seed plan.Rows)
                let result = runScript fsion script workDir env timeout
                if not (verified result plan.Expected) then
                    fail $"adaptive burst {plan.Nonce}: exit=%A{result.Exit} stderr={result.StderrText}"
                result.Ms)
        Thread.Sleep 750
        let after = readMetrics (pipeOf env) timeout
        if after.Executed - before.Executed <> count then fail "adaptive burst execution count mismatch"
        { Runner = fsion.Id
          Samples = sampled values
          ColdClaimsDelta = after.ColdClaims - before.ColdClaims
          OutputSha256 = plans |> List.map (fun (_, plan) -> Workloads.sha256Hex plan.Expected)
          Before = before
          After = after }
    finally
        stopDaemon fsion workDir env timeout |> ignore

/// One `fsion batch` process over `burstRuns` NDJSON items vs the same scripts as separate CLI processes.
let batch (runners: Runner list) (fsion: Runner) (data: BenchData) workDir (env: ChildEnv) timeout salt : Batch =
    let count = data.BurstRuns
    let plans =
        [ for index in 1 .. count ->
              let plan = typicalPlan data salt index "batch"
              let source = Workloads.fsharpSource Workloads.Typical plan.Nonce plan.Seed plan.Rows
              $"batch-%03d{index}", plan, source, writeScript workDir $"batch-%02d{index}.fsx" source ]
    let ndjson =
        plans
        |> List.map (fun (itemId, _, source, _) -> JsonSerializer.Serialize({| id = itemId; code = source |}, compactJson))
        |> fun lines -> String.Join("\n", lines) + "\n"

    warmPool fsion count workDir env timeout "batch" |> ignore
    let batchRun = runCommand (fsionCommand fsion [ "batch" ]) workDir env timeout (Some(Encoding.UTF8.GetBytes ndjson))
    if batchRun.Exit <> Some 0 then fail $"fsion batch benchmark failed: {batchRun.StderrText}"
    let documents =
        batchRun.StdoutText.Split('\n') |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace line))
    if documents.Length <> count then
        fail $"fsion batch returned {documents.Length} NDJSON documents, expected {count}"
    for line, (itemId, plan, _, _) in Seq.zip documents plans do
        use document = JsonDocument.Parse line
        let root = document.RootElement
        let property (name: string) =
            match root.TryGetProperty name with
            | true, value -> Some value
            | _ -> None
        let ok =
            (property "id" |> Option.map _.GetString()) = Some itemId
            && (property "exitCode" |> Option.map _.GetInt32()) = Some 0
            && (property "stdout" |> Option.map (fun value -> Encoding.UTF8.GetBytes(value.GetString())))
               |> Option.exists (sameBytes plan.Expected)
        if not ok then fail $"fsion batch item {itemId} failed for {plan.Nonce}: {line}"

    let runCli (runner: Runner) =
        plans
        |> List.fold
            (fun state (_, plan, _, script) ->
                match state with
                | Error _ -> state
                | Ok values ->
                    let result = runScript runner script workDir env timeout
                    if verified result plan.Expected then Ok(values @ [ result.Ms ])
                    else Error $"{runner.Id} CLI failed for {plan.Nonce}: exit=%A{result.Exit}")
            (Ok [])

    warmPool fsion count workDir env timeout "batch" |> ignore
    let fsionCli =
        match runCli fsion with
        | Ok values -> sampled values
        | Error message -> fail $"fsion batch-comparison CLI failed: {message}"
    let fsiCli = runners |> List.tryFind (fun runner -> runner.Id = "dotnet-fsi") |> Option.map runCli
    { Items = count
      FsionBatch =
        { TotalMs = batchRun.Ms
          PerItemMs = batchRun.Ms / float count
          OutputsVerified = true
          OutputSha256 = plans |> List.map (fun (_, plan, _, _) -> Workloads.sha256Hex plan.Expected) }
      FsionCli = fsionCli
      DotnetFsiCli = fsiCli |> Option.bind (function Ok values -> Some(sampled values) | Error _ -> None)
      DotnetFsiError = fsiCli |> Option.bind (function Error message -> Some message | Ok _ -> None) }

let private evalPattern = Regex(@"run-phases evalMs=([\d.]+)", RegexOptions.Compiled)
let private daemonPattern = Regex(@"executed exit=0 .* daemonMs=([\d.]+)", RegexOptions.Compiled)

let private readShared (path: string) =
    if File.Exists path then
        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
        use reader = new StreamReader(stream, Encoding.UTF8)
        reader.ReadToEnd()
    else
        ""

let private floats (pattern: Regex) (text: string) =
    [ for m in pattern.Matches text -> Double.Parse(m.Groups.[1].Value, Globalization.CultureInfo.InvariantCulture) ]

/// Spaced `typical` runs against a separate daemon with FSIOND_LOG phase tracing enabled.
let phases (fsion: Runner) (data: BenchData) workDir (env: ChildEnv) timeout salt (samples: int) : Phases =
    let log = Path.Combine(workDir, "phases.log")
    let env = env |> withEnv [ "FSIOND_LOG", log; PipeEnvironmentVariable, pipeOf env + "-phases" ]
    let details =
        try
            let warm = runCommand (fsionCommand fsion [ "warmup" ]) workDir env timeout None
            if warm.Exit <> Some 0 || not (warm.StdoutText.Contains "warm=True") then
                fail $"phase warmup failed: {warm.StderrText}"
            [ for index in 1 .. samples ->
                  let plan = typicalPlan data salt index "phases"
                  let script =
                      writeScript workDir $"phases-%02d{index}.fsx"
                          (Workloads.fsharpSource Workloads.Typical plan.Nonce plan.Seed plan.Rows)
                  let result = runScript fsion script workDir env timeout
                  if not (verified result plan.Expected) then
                      fail $"phase parity failed: {plan.Nonce} {result.StderrText}"
                  readMetrics (pipeOf env) timeout |> ignore
                  // The daemon logs `executed` right after sending the response, so wait for this
                  // sample's line before the next run to keep log entries 1:1 with samples.
                  let deadline = DateTime.UtcNow.AddSeconds 2.0
                  while DateTime.UtcNow < deadline && (floats daemonPattern (readShared log)).Length < index do
                      Thread.Sleep 10
                  if (floats daemonPattern (readShared log)).Length < index then
                      fail $"timed out waiting for phase sample {index} executed log entry"
                  plan.Nonce, result.Ms ]
        finally
            stopDaemon fsion workDir env timeout |> ignore
    let trace = readShared log
    let evaluate = floats evalPattern trace
    let daemon = floats daemonPattern trace
    if evaluate.Length <> samples || daemon.Length <> samples then
        fail $"expected {samples} phase observations; got {evaluate.Length} eval and {daemon.Length} daemon"
    let rows =
        List.zip3 details evaluate daemon
        |> List.map (fun ((nonceValue, wall), evalMs, daemonMs) ->
            { Nonce = nonceValue
              WallMs = wall
              FcsMs = evalMs
              DaemonGateReleaseMs = daemonMs - evalMs
              ClientIpcMs = wall - daemonMs })
    let median (pick: PhaseSample -> float) = (stats (rows |> List.map pick)).Median
    { Samples = rows
      Medians =
        Map.ofList
            [ "wallMs", median _.WallMs
              "fcsMs", median _.FcsMs
              "daemonGateReleaseMs", median _.DaemonGateReleaseMs
              "clientIpcMs", median _.ClientIpcMs ] }
