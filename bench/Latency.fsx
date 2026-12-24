#load "Measure.fsx"

open System
open System.Collections.Generic
open System.IO
open System.Text
open BenchmarkDotNet.Attributes
open BenchmarkDotNet.Columns
open BenchmarkDotNet.Configs
open BenchmarkDotNet.Engines
open BenchmarkDotNet.Exporters
open BenchmarkDotNet.Jobs
open BenchmarkDotNet.Loggers
open BenchmarkDotNet.Order
open BenchmarkDotNet.Reports
open BenchmarkDotNet.Running
open BenchmarkDotNet.Toolchains.InProcess.NoEmit
open Perfolizer.Mathematics.OutlierDetection
open Measure

type LatencyContext =
    { Runners: Runner list
      Workloads: string list
      Data: BenchData
      WorkDir: string
      Env: ChildEnv
      Timeout: TimeSpan
      Salt: string }

type IterationRecord =
    { Index: int
      Nonce: string
      SourceSha256: string
      OutputSha256: string }

/// One measured (workload, runner) case: BenchmarkDotNet's per-iteration wall times
/// paired with the nonce and hashes of the fresh script that produced each one.
type CaseResult =
    { Workload: string
      Runner: string
      Iterations: (IterationRecord * float) list }

let mutable private context: LatencyContext option = None
let private records = Dictionary<string * string, ResizeArray<IterationRecord>>()
let mutable private failure: string option = None

let private ctx () =
    context |> Option.defaultWith (fun () -> invalidOp "latency context is not configured")

/// Each iteration renders a never-seen script in IterationSetup, BenchmarkDotNet times only the
/// child process in Run, and IterationCleanup rejects any non-zero exit or stdout drift.
type UnseenScript() =
    let mutable runner = Unchecked.defaultof<Runner>
    let mutable index = 0
    let mutable script = ""
    let mutable expected: byte[] = [||]
    let mutable current = Unchecked.defaultof<IterationRecord>
    let mutable result = Unchecked.defaultof<RunResult>

    static member WorkloadValues: string seq = Seq.ofList (ctx ()).Workloads
    static member RunnerValues: string seq = (ctx ()).Runners |> Seq.map _.Id

    [<ParamsSource("WorkloadValues")>]
    member val Workload = "" with get, set

    [<ParamsSource("RunnerValues")>]
    member val Runner = "" with get, set

    [<GlobalSetup>]
    member this.Prepare() =
        runner <- (ctx ()).Runners |> List.find (fun candidate -> candidate.Id = this.Runner)
        index <- 0
        records.[(this.Workload, this.Runner)] <- ResizeArray()

    [<IterationSetup>]
    member this.Render() =
        let c = ctx ()
        index <- index + 1
        let nonceValue, seed = Workloads.nonce c.Salt index this.Workload
        let rows = Workloads.typicalRows c.Data.Typical nonceValue seed
        let source = Workloads.renderSource runner.Id runner.Kind runner.Ext this.Workload nonceValue seed rows
        script <- writeScript c.WorkDir $"round%03d{index}-{this.Workload}-{runner.Id}.{runner.Ext}" source
        expected <- Encoding.UTF8.GetBytes(Workloads.expectedOutput this.Workload nonceValue seed (domainOf c.Data) rows)
        current <-
            { Index = index
              Nonce = nonceValue
              SourceSha256 = Workloads.sha256Text source
              OutputSha256 = Workloads.sha256Hex expected }

    [<Benchmark>]
    member _.Run() =
        let c = ctx ()
        result <- runScript runner script c.WorkDir c.Env c.Timeout

    [<IterationCleanup>]
    member this.Verify() =
        if result.Exit <> Some 0 || not (ReadOnlySpan(result.Stdout).SequenceEqual(ReadOnlySpan expected)) then
            let message =
                $"round {index} {this.Workload} {runner.Id}: exit=%A{result.Exit}\n"
                + $"stdout:\n{result.StdoutText}\nexpected:\n{Encoding.UTF8.GetString expected}\nstderr:\n{result.StderrText}"
            failure <- Some(failure |> Option.defaultValue message)
            failwith message
        records.[(this.Workload, this.Runner)].Add current

let private job (warmup: int) (rounds: int) (caseTimeout: TimeSpan) =
    Job.Default
        .WithStrategy(RunStrategy.Monitoring)
        .WithLaunchCount(1)
        .WithWarmupCount(warmup)
        .WithIterationCount(rounds)
        .WithInvocationCount(1)
        .WithUnrollFactor(1)
        .WithOutlierMode(OutlierMode.DontRemove)
        .WithToolchain(InProcessNoEmitToolchain(caseTimeout, true))
        .WithId("unseen-script")

let private resultValues (report: BenchmarkReport) =
    report.AllMeasurements
    |> Seq.filter (fun m -> m.IterationMode = IterationMode.Workload && m.IterationStage = IterationStage.Actual)
    |> Seq.sortBy _.IterationIndex
    |> Seq.map (fun m -> m.Nanoseconds / 1e6)
    |> List.ofSeq

/// Runs every (workload, runner) case through BenchmarkDotNet and returns the summary plus verified per-case samples.
let run (latency: LatencyContext) (warmup: int) (rounds: int) (artifacts: string) : Summary * CaseResult list =
    context <- Some latency
    failure <- None
    records.Clear()
    let caseTimeout = TimeSpan.FromTicks(latency.Timeout.Ticks * int64 (warmup + rounds + 2))
    let config =
        ManualConfig
            .CreateEmpty()
            .AddJob(job warmup rounds caseTimeout)
            .AddLogger(ConsoleLogger.Default)
            .AddColumnProvider(DefaultColumnProviders.Instance)
            .AddColumn(StatisticColumn.Median, StatisticColumn.P95, StatisticColumn.Min, StatisticColumn.Max)
            .AddExporter(MarkdownExporter.GitHub, Json.JsonExporter.Full)
            .WithOrderer(DefaultOrderer(SummaryOrderPolicy.Declared, MethodOrderPolicy.Declared))
            .WithOptions(ConfigOptions.DisableOptimizationsValidator)
            .WithArtifactsPath(artifacts)
    let summary =
        try BenchmarkRunner.Run(typeof<UnseenScript>, config)
        with _ when failure.IsSome -> fail failure.Value
    failure |> Option.iter fail
    let byCase =
        summary.Reports
        |> Seq.map (fun report ->
            let parameter (name: string) = string report.BenchmarkCase.Parameters.[name]
            (parameter "Workload", parameter "Runner"), report)
        |> dict
    let cases =
        [ for workload in latency.Workloads do
              for runner in latency.Runners do
                  match byCase.TryGetValue((workload, runner.Id)) with
                  | true, report when report.Success ->
                      let values = resultValues report
                      let measured = records.[(workload, runner.Id)] |> Seq.toList
                      if values.Length <> rounds || measured.Length < rounds then
                          fail $"{workload}/{runner.Id}: expected {rounds} measured iterations, got {values.Length} timings and {measured.Length} verified runs"
                      yield
                          { Workload = workload
                            Runner = runner.Id
                            Iterations = List.zip (measured |> List.skip (measured.Length - rounds)) values }
                  | _ -> fail $"BenchmarkDotNet did not produce a successful report for {workload}/{runner.Id}" ]
    summary, cases

let summaryMarkdown (summary: Summary) : string =
    let logger = AccumulationLogger()
    MarkdownExporter.GitHub.ExportToLog(summary, logger)
    logger.GetLog().Trim()
