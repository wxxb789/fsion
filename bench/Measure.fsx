#r "nuget: BenchmarkDotNet, 0.15.8"
#load "../src/Fsion.Protocol/Protocol.fs"
#load "../src/Fsion.Protocol/Ipc.fs"
#load "Workloads.fsx"

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open BenchmarkDotNet.Mathematics
open Fsion.Protocol

let benchDirectory = __SOURCE_DIRECTORY__
let repoRoot = Path.GetFullPath(Path.Combine(benchDirectory, ".."))
let isWindows = OperatingSystem.IsWindows()

type RunnerEntry =
    { Id: string
      Kind: string
      Ext: string
      Command: string list option
      Enabled: bool option }

type BenchData =
    { Defaults: {| Rounds: int; WarmupRounds: int; Tfm: string |}
      Env: Dictionary<string, string>
      Workloads: string list
      BurstRuns: int
      Typical: Workloads.TypicalSpec
      Ac07: {| MinSpeedupOverFsi: float; MaxRatioToBun: float |}
      Runners: RunnerEntry list }

let readData () : BenchData =
    let options = JsonSerializerOptions(PropertyNameCaseInsensitive = true)
    JsonSerializer.Deserialize<BenchData>(File.ReadAllText(Path.Combine(benchDirectory, "data.json")), options)

let domainOf (data: BenchData) = data.Env.["BENCH_DOMAIN"]

type Runner =
    { Id: string
      Kind: string
      Ext: string
      Command: string list }

let which (name: string) : string option =
    let extensions =
        if isWindows then
            let pathext = Environment.GetEnvironmentVariable "PATHEXT" |> Option.ofObj |> Option.defaultValue ".EXE;.CMD;.BAT"
            "" :: List.ofArray (pathext.Split(';', StringSplitOptions.RemoveEmptyEntries))
        else
            [ "" ]
    (Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.defaultValue "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
    |> Seq.collect (fun directory -> extensions |> Seq.map (fun ext -> Path.Combine(directory.Trim('"'), name + ext)))
    |> Seq.tryFind (fun candidate -> File.Exists candidate && (not isWindows || Path.HasExtension candidate))

let private envOr (name: string) (fallback: unit -> string) =
    match Environment.GetEnvironmentVariable name with
    | null
    | "" -> fallback ()
    | value -> value

let fsionBinary (tfm: string) =
    envOr "FSION_BINARY" (fun () ->
        Path.Combine(repoRoot, "artifacts", "publish", "fsion", tfm, (if isWindows then "fsion.exe" else "fsion")))

let fsiondBinary (tfm: string) =
    envOr "FSIOND_PATH" (fun () ->
        Path.Combine(repoRoot, "src", "fsiond", "bin", "Release", tfm, (if isWindows then "fsiond.exe" else "fsiond")))

let discoverRunners (data: BenchData) (tfm: string) (only: string list option) : Runner list * string list =
    let selected =
        data.Runners
        |> List.filter (fun entry -> entry.Enabled <> Some false)
        |> List.filter (fun entry -> only |> Option.forall (List.contains entry.Id))
    let resolved =
        selected
        |> List.map (fun entry ->
            let runner command = Ok { Id = entry.Id; Kind = entry.Kind; Ext = entry.Ext; Command = command }
            if entry.Kind = "fsion" then
                let binary = fsionBinary tfm
                if File.Exists binary then runner [ binary ]
                else Error $"{entry.Id}: {binary} (build fsion first: dotnet fsi build.fsx -- gate)"
            else
                match entry.Command |> Option.defaultValue [] with
                | [] -> Error $"{entry.Id}: no command configured"
                | executable :: rest ->
                    match which executable with
                    | Some path -> runner (path :: rest)
                    | None -> Error $"{entry.Id}: {executable} not found on PATH")
    [ for result in resolved do match result with Ok runner -> yield runner | Error _ -> () ],
    [ for result in resolved do match result with Error reason -> yield reason | Ok _ -> () ]

// Keys removed from every child: pool tuning overrides, the daemon log, the
// fsion nesting markers, and the MSBuild flag `dotnet fsi` injects into itself.
let scrubbedKeys =
    [ "FSION_PRELUDE"
      "FSION_WARM_DEPTH"
      "FSION_MAX_WARM_DEPTH"
      "FSION_WARM_DECAY_MS"
      "FSION_POOL_SIZE"
      "FSION_CONFIG_DIR"
      "FSIOND_LOG"
      ParentEndpointEnvironmentVariable
      ParentRunIdEnvironmentVariable
      "MSBUILDFAILONDRIVEENUMERATINGWILDCARD" ]

/// Child environment overrides on top of the inherited environment; a null value removes the key.
type ChildEnv = Map<string, string>

let withEnv (overrides: (string * string) list) (env: ChildEnv) : ChildEnv =
    overrides |> List.fold (fun acc (key, value) -> Map.add key value acc) env

let pipeOf (env: ChildEnv) = env.[PipeEnvironmentVariable]

type RunResult =
    { Ms: float
      Exit: int option
      Stdout: byte[]
      Stderr: byte[] }

    member this.StderrText = Encoding.UTF8.GetString this.Stderr
    member this.StdoutText = Encoding.UTF8.GetString this.Stdout

let runCommand (command: string list) (workDir: string) (env: ChildEnv) (timeout: TimeSpan) (stdin: byte[] option) : RunResult =
    let info =
        ProcessStartInfo(
            List.head command,
            UseShellExecute = false,
            WorkingDirectory = workDir,
            RedirectStandardInput = stdin.IsSome,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )
    for argument in List.tail command do
        info.ArgumentList.Add argument
    for KeyValue(key, value) in env do
        if isNull value then info.Environment.Remove key |> ignore else info.Environment.[key] <- value
    use stdout = new MemoryStream()
    use stderr = new MemoryStream()
    let watch = Stopwatch.StartNew()
    use proc = Process.Start info
    let pumps =
        [| proc.StandardOutput.BaseStream.CopyToAsync stdout
           proc.StandardError.BaseStream.CopyToAsync stderr |]
    stdin
    |> Option.iter (fun bytes ->
        proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length)
        proc.StandardInput.Close())
    let exited = proc.WaitForExit timeout
    if not exited then
        try proc.Kill true with _ -> ()
    Tasks.Task.WaitAll(pumps, TimeSpan.FromSeconds 5.0) |> ignore
    if exited then proc.WaitForExit()
    watch.Stop()
    { Ms = watch.Elapsed.TotalMilliseconds
      Exit = if exited then Some proc.ExitCode else None
      Stdout = stdout.ToArray()
      Stderr = if exited then stderr.ToArray() else Encoding.UTF8.GetBytes $"timed out after {timeout.TotalSeconds} s" }

let runScript (runner: Runner) (script: string) workDir env timeout =
    runCommand (runner.Command @ [ script ]) workDir env timeout None

let writeText (path: string) (text: string) =
    Path.GetDirectoryName(Path.GetFullPath path) |> Directory.CreateDirectory |> ignore
    File.WriteAllText(path, text, UTF8Encoding(false))

let writeScript (workDir: string) (name: string) (source: string) =
    let path = Path.Combine(workDir, name)
    writeText path source
    path

let fail (message: string) : 'a = raise (InvalidOperationException message)

/// Sends GetMetrics over the same private IPC the client uses (Protocol v8 framing from src/Fsion.Protocol).
let readMetrics (endpoint: string) (timeout: TimeSpan) : MetricsInfo =
    use stream = Fsion.Ipc.connect { Name = endpoint } timeout
    let exchange =
        Tasks.Task.Run(fun () ->
            sendRequest stream GetMetrics
            tryReceiveFrame stream |> Option.map parseResponse)
    if not (exchange.Wait timeout) then raise (TimeoutException $"timed out reading metrics from {endpoint}")
    match exchange.Result with
    | Some(Metrics metrics) -> metrics
    | other -> fail $"unexpected metrics response from {endpoint}: %A{other}"

let rec waitForMetrics (endpoint: string) (deadline: DateTime) (ready: MetricsInfo -> bool) : MetricsInfo option =
    let observed =
        try Some(readMetrics endpoint (TimeSpan.FromSeconds 30.0)) with _ -> None
    match observed with
    | Some metrics when ready metrics -> Some metrics
    | _ when DateTime.UtcNow >= deadline -> None
    | _ ->
        Thread.Sleep 100
        waitForMetrics endpoint deadline ready

type Stats =
    { N: int
      Median: float
      Mean: float
      Stdev: float
      Min: float
      Max: float
      P95: float }

let stats (values: float seq) : Stats =
    let s = Statistics(values)
    { N = s.N
      Median = s.Median
      Mean = s.Mean
      Stdev = (if s.N > 1 then s.StandardDeviation else 0.0)
      Min = s.Min
      Max = s.Max
      P95 = s.Percentiles.P95 }

let formatMs (value: float) = value.ToString("F1", Globalization.CultureInfo.InvariantCulture)

let commandVersion (command: string list) : string option =
    match which (List.head command) with
    | None -> None
    | Some executable ->
        try
            let result = runCommand (executable :: List.tail command) repoRoot Map.empty (TimeSpan.FromSeconds 30.0) None
            match result.StdoutText.Trim(), result.StderrText.Trim() with
            | "", "" -> None
            | "", err -> Some err
            | out, _ -> Some out
        with _ -> None

let hostName () =
    envOr "FSION_BENCH_HOST" (fun () ->
        let os =
            if isWindows then "windows"
            elif OperatingSystem.IsMacOS() then "darwin"
            else "linux"
        $"{os}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}")
