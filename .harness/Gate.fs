namespace Fsion.Harness

module Gate =

    open System
    open System.Diagnostics
    open System.IO
    open System.Text
    open System.Text.Json

    type CheckStatus =
        | Pass
        | Fail
        | Skip
        | Boundary

    type CheckSpec =
        { Id: string
          Title: string
          Group: string
          Required: bool }

    type CheckOutcome =
        { Id: string
          Title: string
          Status: CheckStatus
          Detail: string
          Ms: int64
          Lines: string list }

    type GateReport =
        { Ok: bool
          Partial: string list
          Checks: CheckOutcome list }

    let checks: CheckSpec list =
        [ { Id = "build"; Title = "Build solution (Release)"; Group = "build"; Required = true }
          { Id = "zig-client"; Title = "Build unified Zig native client"; Group = "build"; Required = true }
          { Id = "bench-typecheck"; Title = "Typecheck F# benchmark scripts"; Group = "build"; Required = true }
          { Id = "product-tests"; Title = "Run Fsion.Tests black-box suite"; Group = "tests"; Required = true }
          { Id = "harness-tests"; Title = "Run Fsion.Harness.Tests suite"; Group = "tests"; Required = true }
          { Id = "line-endings"; Title = "Verify LF line endings"; Group = "hygiene"; Required = true }
          { Id = "lockfile-hygiene"; Title = "Verify lockfile and feed hygiene"; Group = "hygiene"; Required = true }
          { Id = "loc-guard"; Title = "Verify hand-written source files <= 1000 LOC"; Group = "hygiene"; Required = true }
          { Id = "no-python"; Title = "Verify no Python sources (F# scripts only)"; Group = "hygiene"; Required = true }
          { Id = "secrets"; Title = "Scan working tree for secrets (gitleaks)"; Group = "hygiene"; Required = false } ]

    let groups: string list = [ "all"; "build"; "tests"; "hygiene" ]

    let statusString (status: CheckStatus) : string =
        match status with
        | Pass -> "PASS"
        | Fail -> "FAIL"
        | Skip -> "SKIP"
        | Boundary -> "BOUNDARY"

    let frameworks (framework: string) : string list =
        if framework = "all" then [ "net10.0"; "net11.0" ] else [ framework ]

    let frameworkArguments (framework: string) : string list =
        if framework = "all" then [] else [ sprintf "-p:TargetFrameworks=%s" framework ]

    let buildArguments (framework: string) : string list =
        [ "build"; "fsion.slnx"; "-c"; "Release" ] @ frameworkArguments framework

    let testArguments (framework: string) (filter: string) : string list =
        Test.arguments Test.Project framework filter

    let harnessTestArguments (framework: string) : string list =
        Test.arguments Test.HarnessProject framework ""

    let BenchEntrypoint = "bench/run-bench.fsx"

    let benchTypecheckArguments: string list = [ "fsi"; "--typecheck-only"; BenchEntrypoint ]

    /// Repository-relative paths of Python sources; harness, tests, and benchmarks are F# only.
    let pythonSources (files: string seq) : string list =
        files
        |> Seq.filter (fun file -> file.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
        |> List.ofSeq

    let isCiEnvironment () : bool =
        let value = Environment.GetEnvironmentVariable "CI" |> Option.ofObj |> Option.defaultValue ""
        String.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value = "1"

    let selectChecks (group: string option) : Result<CheckSpec list, string> =
        match group with
        | None
        | Some "all" -> Ok checks
        | Some name ->
            let matched = checks |> List.filter (fun c -> c.Group = name)

            if matched.IsEmpty then
                Error(sprintf "unknown group: %s (expected one of: %s)" name (String.concat ", " groups))
            else
                Ok matched

    let buildReport (isCi: bool) (specs: CheckSpec list) (rawOutcomes: CheckOutcome list) : GateReport =
        let specMap = specs |> List.map (fun s -> s.Id, s) |> Map.ofList

        let outcomes =
            rawOutcomes
            |> List.map (fun outcome ->
                let required =
                    match Map.tryFind outcome.Id specMap with
                    | Some spec -> spec.Required || (isCi && spec.Id = "secrets")
                    | None -> true

                if required && outcome.Status <> Pass then
                    { outcome with Status = Fail }
                else
                    outcome)

        let partial =
            outcomes
            |> List.choose (fun o ->
                match o.Status with
                | Skip
                | Boundary -> Some o.Id
                | _ -> None)

        let ok =
            not outcomes.IsEmpty
            && (outcomes |> List.forall (fun o -> o.Status <> Fail))

        { Ok = ok
          Partial = partial
          Checks = outcomes }

    let formatJson (report: GateReport) : string =
        use stream = new MemoryStream()
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        writer.WriteNumber("schema_version", 1)
        writer.WriteBoolean("ok", report.Ok)
        writer.WriteStartArray("partial")

        for item in report.Partial do
            writer.WriteStringValue(item)

        writer.WriteEndArray()
        writer.WriteStartArray("checks")

        for item in report.Checks do
            writer.WriteStartObject()
            writer.WriteString("id", item.Id)
            writer.WriteString("status", statusString item.Status)
            writer.WriteString("detail", item.Detail)
            writer.WriteNumber("ms", item.Ms)
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(stream.ToArray())

    let formatListJson () : string =
        use stream = new MemoryStream()
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        writer.WriteNumber("schema_version", 1)
        writer.WriteStartArray("groups")

        for g in groups do
            writer.WriteStringValue(g)

        writer.WriteEndArray()
        writer.WriteStartArray("checks")

        for spec in checks do
            writer.WriteStartObject()
            writer.WriteString("id", spec.Id)
            writer.WriteString("title", spec.Title)
            writer.WriteString("group", spec.Group)
            writer.WriteBoolean("required", spec.Required)
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(stream.ToArray())

    let writeList (writer: TextWriter) (asJson: bool) : unit =
        if asJson then
            writer.WriteLine(formatListJson ())
        else
            writer.WriteLine("Groups: " + String.concat ", " groups)

            for spec in checks do
                let req = if spec.Required then "required" else "optional-local/ci-required"
                writer.WriteLine(sprintf "  %-18s [%-7s] (%s) %s" spec.Id spec.Group req spec.Title)

    let private writeHumanReport (writer: TextWriter) (report: GateReport) : unit =
        for item in report.Checks do
            let secs = float item.Ms / 1000.0
            writer.WriteLine(sprintf "%-5s %s (%s) [%.2fs]" (statusString item.Status) item.Title item.Detail secs)

            for line in item.Lines |> List.truncate 25 do
                writer.WriteLine("  " + line)

        writer.WriteLine()
        writer.WriteLine("Timing (slowest first):")

        for item in report.Checks |> List.sortByDescending (fun c -> c.Ms) do
            writer.WriteLine(sprintf "  %.2fs  %s" (float item.Ms / 1000.0) item.Id)

        let passed = report.Checks |> List.filter (fun c -> c.Status = Pass) |> List.length
        let failed = report.Checks |> List.filter (fun c -> c.Status = Fail) |> List.length

        let skipped =
            report.Checks
            |> List.filter (fun c -> c.Status = Skip || c.Status = Boundary)
            |> List.length

        writer.WriteLine(sprintf "%d passed, %d failed, %d skipped" passed failed skipped)

        if not report.Ok then
            writer.WriteLine("GATE: FAIL")
        elif report.Partial.IsEmpty then
            writer.WriteLine("GATE: PASS")
        else
            writer.WriteLine(sprintf "GATE: PASS (partial: %s)" (String.concat ", " report.Partial))

    let private runCommand (quiet: bool) (repoRoot: string) (executable: string) (args: string list) : Result<string, string * string list> =
        if quiet then
            let res = Proc.runCapture repoRoot [] (Some(TimeSpan.FromMinutes 15.0)) executable args

            if res.ExitCode = 0 then
                Ok "ok"
            else
                let lines =
                    Proc.combined res
                    |> Output.nonEmptyLines
                    |> Array.truncate 25
                    |> Array.toList

                Error(sprintf "%s exited with code %d" executable res.ExitCode, lines)
        else
            let exitCode = Proc.runStreaming repoRoot executable args

            if exitCode = 0 then
                Ok "ok"
            else
                Error(sprintf "%s exited with code %d" executable exitCode, [])

    let private runTimed (spec: CheckSpec) (quiet: bool) (work: unit -> CheckStatus * string * string list) : CheckOutcome =
        if not quiet then
            printfn ""
            printfn "== %s" spec.Title

        let sw = Stopwatch.StartNew()

        let status, detail, lines =
            try
                work ()
            with ex ->
                Fail, ex.Message, []

        sw.Stop()

        { Id = spec.Id
          Title = spec.Title
          Status = status
          Detail = detail
          Ms = sw.ElapsedMilliseconds
          Lines = lines }

    let executeCheck
        (repoRoot: string)
        (framework: string)
        (filter: string)
        (quiet: bool)
        (spec: CheckSpec)
        : CheckOutcome =
        let targetFrameworks = frameworks framework

        runTimed spec quiet (fun () ->
            match spec.Id with
            | "build" ->
                let arguments = buildArguments framework

                match runCommand quiet repoRoot "dotnet" arguments with
                | Ok _ -> Pass, String.concat ", " targetFrameworks, []
                | Error(msg, lines) -> Fail, msg, lines
            | "zig-client" ->
                let built = ResizeArray<string>()

                for targetFramework in targetFrameworks do
                    let publishDirectory = Path.Combine(repoRoot, "artifacts", "publish", "fsion", targetFramework)
                    let nativePath = Client.buildClientWithOptions quiet repoRoot publishDirectory "" targetFramework None
                    built.Add(sprintf "%s:%s" targetFramework (Path.GetFileName nativePath))

                Client.testProtocol repoRoot quiet |> ignore
                Pass, String.concat ", " built, []
            | "bench-typecheck" ->
                match runCommand quiet repoRoot "dotnet" benchTypecheckArguments with
                | Ok _ -> Pass, BenchEntrypoint, []
                | Error(msg, lines) -> Fail, msg, lines
            | "product-tests" ->
                let mutable failure: (string * string list) option = None

                for targetFramework in targetFrameworks do
                    if failure.IsNone then
                        let args = testArguments targetFramework filter

                        match runCommand quiet repoRoot "dotnet" args with
                        | Ok _ -> ()
                        | Error err -> failure <- Some err

                match failure with
                | None -> Pass, String.concat ", " targetFrameworks, []
                | Some(msg, lines) -> Fail, msg, lines
            | "harness-tests" ->
                let mutable failure: (string * string list) option = None

                for targetFramework in targetFrameworks do
                    if failure.IsNone then
                        let args = harnessTestArguments targetFramework

                        match runCommand quiet repoRoot "dotnet" args with
                        | Ok _ -> ()
                        | Error err -> failure <- Some err

                match failure with
                | None -> Pass, String.concat ", " targetFrameworks, []
                | Some(msg, lines) -> Fail, msg, lines
            | "line-endings" ->
                let eol = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "--eol" ]

                if eol.ExitCode <> 0 then
                    Fail, sprintf "git ls-files --eol failed (%d)" eol.ExitCode, Output.nonEmptyLines eol.Stderr |> Array.toList
                else
                    let eolLines = Output.nonEmptyLines eol.Stdout

                    if eolLines.Length = 0 then
                        Fail, "0 tracked files reported; refusing vacuous pass", []
                    else
                        let badTracked = LineEndings.trackedEolProblems eolLines

                        if not badTracked.IsEmpty then
                            Fail, sprintf "%d non-LF tracked entry/entries" badTracked.Length, badTracked |> List.truncate 25
                        else
                            let files = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "-co"; "--exclude-standard" ]

                            if files.ExitCode <> 0 then
                                Fail, sprintf "git ls-files -co failed (%d)" files.ExitCode, Output.nonEmptyLines files.Stderr |> Array.toList
                            else
                                let fileLines = Output.nonEmptyLines files.Stdout
                                let badFiles = LineEndings.crTextFiles repoRoot fileLines

                                if not badFiles.IsEmpty then
                                    Fail, sprintf "%d text file(s) contain CR bytes" badFiles.Length, badFiles |> List.truncate 25
                                else
                                    Pass, sprintf "%d tracked and %d non-ignored files clean" eolLines.Length fileLines.Length, []
            | "lockfile-hygiene" ->
                match LockfileHygiene.scanRepository repoRoot with
                | Error err -> Fail, err, []
                | Ok(scanned, []) -> Pass, sprintf "%d manifest/lockfile(s) clean" scanned, []
                | Ok(_, findings) -> Fail, sprintf "%d hygiene violation(s)" findings.Length, findings |> List.truncate 25
            | "loc-guard" ->
                match LocGuard.scanRepository repoRoot with
                | Error err -> Fail, err, []
                | Ok(scanned, []) -> Pass, sprintf "%d source file(s) <= %d LOC" scanned LocGuard.HardCap, []
                | Ok(_, findings) ->
                    let lines = findings |> List.map LocGuard.formatFinding |> List.truncate 25
                    Fail, sprintf "%d source file(s) exceed %d LOC" findings.Length LocGuard.HardCap, lines
            | "no-python" ->
                let files = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "-co"; "--exclude-standard" ]

                if files.ExitCode <> 0 then
                    Fail, sprintf "git ls-files -co failed (%d)" files.ExitCode, Output.nonEmptyLines files.Stderr |> Array.toList
                else
                    match pythonSources (Output.nonEmptyLines files.Stdout) with
                    | [] -> Pass, "no .py files", []
                    | found -> Fail, sprintf "%d Python file(s); port them to F#" found.Length, found |> List.truncate 25
            | "secrets" ->
                match Secrets.run repoRoot with
                | Secrets.Pass detail -> Pass, detail, []
                | Secrets.Skip reason -> Skip, reason, []
                | Secrets.Fail(detail, lines) -> Fail, detail, lines
            | other -> Fail, sprintf "unknown check id: %s" other, [])

    let runWithOptions (repoRoot: string) (framework: string) (filter: string) (group: string option) (asJson: bool) : int =
        match selectChecks group with
        | Error err ->
            Console.Error.WriteLine("error: " + err)
            2
        | Ok selected ->
            let outcomes =
                selected
                |> List.map (executeCheck repoRoot framework filter asJson)

            let report = buildReport (isCiEnvironment ()) selected outcomes

            if asJson then
                Console.Out.WriteLine(formatJson report)
            else
                Console.Out.WriteLine()
                writeHumanReport Console.Out report

            if report.Ok then 0 else 1

    let run (repoRoot: string) (framework: string) (filter: string) : unit =
        let code = runWithOptions repoRoot framework filter None false
        if code <> 0 then failwith "repository gate failed"
