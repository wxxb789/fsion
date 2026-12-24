#!/usr/bin/env -S dotnet fsi
// Unseen-script benchmark for fsion against peer runtimes; see bench/data.json for
// the workload, environment, and runner definitions. Run from any directory after
// `dotnet fsi build.fsx -- gate` has built the binaries:
//
//     dotnet fsi bench/run-bench.fsx
//     dotnet fsi bench/run-bench.fsx --rounds 30 --warmup 3 --require-ac07
//     dotnet fsi bench/run-bench.fsx --phase-samples 12 --require-goal0006
#r "nuget: Argu, 6.2.5"
#load "Report.fsx"

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json
open Argu
open Fsion.Protocol
open Measure

type Arguments =
    | Rounds of int
    | Warmup of int
    | Tfm of string
    | [<CustomCommandLine("--workloads")>] Workload_Set of string
    | [<CustomCommandLine("--runners")>] Runner_Set of string
    | [<CustomCommandLine("--report")>] Report_Path of path: string
    | [<CustomCommandLine("--results")>] Results_Path of path: string
    | Timeout of seconds: float
    | Phase_Samples of int
    | Require_Ac07
    | Require_Goal0006
    | Keep
    | Work_Dir of path: string
    | Dry_Run

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Rounds _ -> "measured iterations per case (default from bench/data.json)"
            | Warmup _ -> "warmup iterations per case whose timings are discarded"
            | Tfm _ -> "fsion/fsiond target framework (default net10.0)"
            | Workload_Set _ -> "comma-separated workloads (default hello,typical,diverse)"
            | Runner_Set _ -> "comma-separated runner ids (default: all present)"
            | Report_Path _ -> "markdown report path (default docs/evidence/0015-benchmark-report.md)"
            | Results_Path _ -> "raw JSON results path (default docs/evidence/0015-benchmark-results.json)"
            | Timeout _ -> "per-run timeout in seconds (default 120)"
            | Phase_Samples _ -> "separate spaced typical runs with daemon phase logging"
            | Require_Ac07 -> "exit 1 when an AC-07 threshold fails"
            | Require_Goal0006 -> "exit 1 when a Goal 0006 threshold fails"
            | Keep -> "keep the generated script directory"
            | Work_Dir _ -> "parent of the run-<salt> script directory (default bench/.work/)"
            | Dry_Run -> "render iteration 1 typical sources and exit"

[<DllImport("shell32.dll", CharSet = CharSet.Unicode)>]
extern int SHGetKnownFolderPath(Guid& folderId, uint32 flags, nativeint token, nativeint& path)

[<DllImport("ole32.dll")>]
extern void CoTaskMemFree(nativeint pointer)

let roamingAppData () : string option =
    let mutable folderId = Guid("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D")
    let mutable pointer = 0n
    try
        if SHGetKnownFolderPath(&folderId, 0u, 0n, &pointer) = 0 && pointer <> 0n then
            Marshal.PtrToStringUni pointer |> Option.ofObj
        else
            Environment.GetEnvironmentVariable "APPDATA" |> Option.ofObj |> Option.filter ((<>) "")
    finally
        if pointer <> 0n then CoTaskMemFree pointer

let splitList (text: string) =
    text.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) |> List.ofArray

let newSalt () = Convert.ToHexString(RandomNumberGenerator.GetBytes 4).ToLowerInvariant()

let allocateWorkDir (parent: string) : string * string =
    Directory.CreateDirectory parent |> ignore
    Seq.init 16 (fun _ -> newSalt ())
    |> Seq.tryPick (fun salt ->
        let candidate = Path.Combine(parent, $"run-{salt}")
        if Directory.Exists candidate then None
        else
            Directory.CreateDirectory candidate |> ignore
            Some(salt, candidate))
    |> Option.defaultWith (fun () -> fail $"could not allocate a fresh run-<salt> directory under {parent}")

let checkPreconditions (data: BenchData) (args: ParseResults<Arguments>) rounds warmup phaseSamples workloads (present: string list) =
    let check enabled flag (required: string list) minRounds (runners: string list) extra =
        if enabled then
            if args.Contains Dry_Run then fail $"--dry-run cannot satisfy {flag} (no timings or comparisons were measured)"
            let missing =
                [ for name in required do
                      if not (List.contains name workloads) then yield $"workload '{name}' is required"
                  if rounds < minRounds then yield $"--rounds must be >= {minRounds} (got {rounds})"
                  for runner in runners do
                      if not (List.contains runner present) then yield $"runner '{runner}' is missing"
                  yield! extra ]
            if not missing.IsEmpty then fail $"""{flag} preconditions not met: {String.Join("; ", missing)}"""
    check (args.Contains Require_Ac07) "--require-ac07" [ Workloads.Typical ] data.Defaults.Rounds [ "fsion"; "dotnet-fsi"; "bun" ] []
    check
        (args.Contains Require_Goal0006)
        "--require-goal0006"
        [ Workloads.Hello; Workloads.Typical; Workloads.Diverse ]
        30
        [ "fsion"; "dotnet-fsi"; "bun"; "node"; "python" ]
        [ if warmup < 1 then yield $"--warmup must be >= 1 when --require-goal0006 is set (got {warmup})"
          if phaseSamples < 1 then yield "--phase-samples must be >= 1 when --require-goal0006 is set"
          if data.BurstRuns < 12 then yield $"data.burstRuns must be >= 12 when --require-goal0006 is set (got {data.BurstRuns})" ]

let baseEnvironment (data: BenchData) (salt: string) (fsiondPath: string) (workDir: string) : ChildEnv =
    let posixConfig =
        if isWindows then []
        else
            let config = Path.Combine(workDir, ".fsion-config")
            Directory.CreateDirectory config |> ignore
            [ yield "XDG_CONFIG_HOME", config
              if OperatingSystem.IsMacOS() then
                  let home = Path.Combine(workDir, ".fsion-mac-home")
                  Directory.CreateDirectory home |> ignore
                  yield "HOME", home ]
    Map.empty
    |> withEnv [ for key in scrubbedKeys -> key, null ]
    |> withEnv [ for KeyValue(key, value) in data.Env -> key, value ]
    |> withEnv ([ PipeEnvironmentVariable, $"fsion-bench-{salt}"; "FSIOND_PATH", fsiondPath ] @ posixConfig)

let jsonOptions = JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

let now () = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz")

let main (argv: string array) : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "dotnet fsi bench/run-bench.fsx")
    let args = parser.ParseCommandLine(argv, raiseOnUsage = true)
    let data = readData ()
    let tfm = args.GetResult(Tfm, data.Defaults.Tfm)
    let rounds = args.GetResult(Rounds, data.Defaults.Rounds)
    let warmup = args.GetResult(Warmup, data.Defaults.WarmupRounds)
    let phaseSamples = args.GetResult(Phase_Samples, 0)
    let timeout = TimeSpan.FromSeconds(args.GetResult(Timeout, 120.0))
    let workloads = splitList (args.GetResult(Workload_Set, String.Join(",", data.Workloads)))
    let only = args.TryGetResult Runner_Set |> Option.map splitList
    let evidence name = Path.Combine(repoRoot, "docs", "evidence", name)
    let reportPath = args.GetResult(Report_Path, evidence "0015-benchmark-report.md")
    let resultsPath = args.GetResult(Results_Path, evidence "0015-benchmark-results.json")

    if (List.distinct workloads).Length <> workloads.Length then fail $"duplicate workloads are not allowed: %A{workloads}"
    for workload in workloads do
        if not (List.contains workload data.Workloads) then
            fail $"unknown workload: {workload} (bench/data.json defines %A{data.Workloads})"
    if rounds < 1 || warmup < 0 || phaseSamples < 0 then
        fail "--rounds must be >= 1, --warmup and --phase-samples must be >= 0"

    let fsionPath = fsionBinary tfm
    let fsiondPath = fsiondBinary tfm
    let runners, skipped = discoverRunners data tfm only
    if runners.IsEmpty then fail ("no benchmark runners are available; " + String.Join("; ", skipped))
    let fsion =
        runners |> List.tryFind (fun runner -> runner.Id = "fsion")
        |> Option.defaultWith (fun () -> fail "the fsion runner is required for this benchmark")
    let present = runners |> List.map _.Id
    checkPreconditions data args rounds warmup phaseSamples workloads present

    if args.Contains Dry_Run then
        let salt = newSalt ()
        for runner in runners do
            let nonceValue, seed = Workloads.nonce salt 1 Workloads.Typical
            let rows = Workloads.typicalRows data.Typical nonceValue seed
            printfn $"===== {runner.Id} (iteration 1, {Workloads.Typical}) ====="
            printfn "%s" (Workloads.renderSource runner.Id runner.Kind runner.Ext Workloads.Typical nonceValue seed rows)
        0
    else

    let parent = args.TryGetResult Work_Dir |> Option.map Path.GetFullPath |> Option.defaultValue (Path.Combine(benchDirectory, ".work"))
    let salt, workDir = allocateWorkDir parent
    if isWindows then
        match roamingAppData () |> Option.map (fun dir -> Path.Combine(dir, "fsion", "prelude.fsx")) with
        | Some prelude when File.Exists prelude ->
            fail $"default user prelude {prelude} exists; move it aside before running the default-path benchmark"
        | _ -> ()
    let env = baseEnvironment data salt fsiondPath workDir
    printfn $"""benchmark salt {salt}; runners: {String.Join(", ", present)}"""
    if not skipped.IsEmpty then printfn $"""skipped: {String.Join("; ", skipped)}"""
    let startedAt = now ()
    let artifacts = Path.Combine(parent, "BenchmarkDotNet.Artifacts")

    let outcome =
        try
            printfn "fsion warmup: %s" (Modes.warmPool fsion data.BurstRuns workDir env timeout "fsion")
            let summary, cases =
                Latency.run
                    { Runners = runners; Workloads = workloads; Data = data; WorkDir = workDir; Env = env; Timeout = timeout; Salt = salt }
                    warmup
                    rounds
                    artifacts
            let hasTypical = List.contains Workloads.Typical workloads
            let burstRunners = runners |> List.filter (fun runner -> List.contains runner.Id [ "fsion"; "bun"; "pwsh"; "powershell" ])
            let burst =
                if hasTypical && burstRunners |> List.exists (fun runner -> runner.Id = "bun") then
                    printfn "zero-gap burst: %d scripts" data.BurstRuns
                    Some(Modes.burst burstRunners data workDir env timeout salt)
                else None
            let stage (name: string) (run: unit -> 'T) =
                if hasTypical then
                    printfn "%s" name
                    Some(run ())
                else None
            let batch = stage "batch mode" (fun () -> Modes.batch runners fsion data workDir env timeout salt)
            let adaptive = stage "adaptive-pool burst" (fun () -> Modes.adaptiveBurst fsion data workDir env timeout salt)
            let phases =
                if phaseSamples > 0 then
                    let stopped = Modes.stopDaemon fsion workDir env timeout
                    if stopped.Exit <> Some 0 then fail $"benchmark daemon did not stop: {stopped.StderrText}"
                    printfn "phase probe: %d samples" phaseSamples
                    Some(Modes.phases fsion data workDir env timeout salt phaseSamples)
                else None
            summary, cases, burst, batch, adaptive, phases
        finally
            Modes.stopDaemon fsion workDir env timeout |> ignore
            if args.Contains Keep then printfn $"generated scripts kept in {workDir}"
            else
                try Directory.Delete(workDir, true) with _ -> ()

    let summary, cases, burst, batch, adaptive, phases = outcome
    let caseOf workload runner = cases |> List.find (fun case -> case.Workload = workload && case.Runner = runner)
    let timings =
        Map.ofList
            [ for workload in workloads ->
                  workload, Map.ofList [ for runner in present -> runner, (caseOf workload runner).Iterations |> List.map snd ] ]
    let aggregates = timings |> Map.map (fun _ byRunner -> byRunner |> Map.map (fun _ values -> stats values))
    let fsiRunnerId = if List.contains "dotnet-fsi" present then Some "dotnet-fsi" else None
    let verdicts = Report.ac07Verdicts data aggregates fsiRunnerId
    let thresholds = Report.goal0006 aggregates burst
    let results: Report.Results =
        { Schema = 3
          StartedAt = startedAt
          FinishedAt = now ()
          Salt = salt
          Rounds = rounds
          WarmupRounds = warmup
          Workloads = workloads
          PresentRunners = present
          Skipped = skipped
          FsiRunnerId = fsiRunnerId
          Environment = Report.environment summary tfm fsionPath fsiondPath
          Aggregates = aggregates
          TimingsMs = timings
          RoundsDetail =
            Map.ofList
                [ for workload in workloads ->
                      workload,
                      [ for position, (record, _) in List.indexed (caseOf workload "fsion").Iterations ->
                            { Round = position + 1
                              Nonce = record.Nonce
                              FsharpSourceSha256 = record.SourceSha256
                              OutputSha256 = record.OutputSha256
                              Verified = true } ] ]
          Burst = burst
          AdaptiveBurst = adaptive
          Batch = batch
          Phases = phases
          Goal0006 = thresholds
          Ac07 = {| MinSpeedupOverFsi = data.Ac07.MinSpeedupOverFsi; MaxRatioToBun = data.Ac07.MaxRatioToBun; Verdicts = verdicts |}
          BenchmarkDotNetArtifacts = Path.GetRelativePath(repoRoot, artifacts).Replace('\\', '/')
          ResultsPath = resultsPath }
    let report = Report.markdown results (Latency.summaryMarkdown summary)
    writeText reportPath report
    writeText resultsPath (JsonSerializer.Serialize(results, jsonOptions) + "\n")
    printfn "%s" report

    let failed = verdicts |> List.exists (fun verdict -> not verdict.Pass)
    if args.Contains Require_Ac07 && (failed || verdicts.IsEmpty) then 1
    elif args.Contains Require_Goal0006 && (thresholds.IsEmpty || thresholds |> Map.exists (fun _ t -> not t.Pass)) then 1
    else 0

let code =
    try
        main (fsi.CommandLineArgs |> Array.skip 1)
    with
    | :? ArguParseException as ex when ex.ErrorCode = ErrorCode.HelpText ->
        printfn "%s" ex.Message
        0
    | :? ArguParseException as ex ->
        eprintfn "%s" ex.Message
        2
    | ex ->
        eprintfn $"BENCHMARK FAILED: {ex.Message}"
        1

exit code
