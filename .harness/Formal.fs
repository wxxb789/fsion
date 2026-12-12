namespace Fsion.Harness

module Formal =

    // Development-time formal verification of the reactor admission model. Nothing here is
    // referenced by the shipping binaries: Quint, TLC and the JVM only exist for this command.

    open System
    open System.Diagnostics
    open System.IO
    open System.Text

    [<Literal>]
    let QuintVersion = "0.35.0"

    [<Literal>]
    let JavaMajor = "25"

    [<Literal>]
    let SpecPath = "specs/quint/reactor.qnt"

    [<Literal>]
    let MaxSteps = 18

    [<Literal>]
    let MaxSamples = 20000

    [<Literal>]
    let MutationSteps = 24

    [<Literal>]
    let MutationSeed = "11"

    [<Literal>]
    let TlcTimeoutSeconds = 600.0

    [<Literal>]
    let RunTimeoutSeconds = 180.0

    [<Literal>]
    let ConformanceTimeoutSeconds = 1800.0

    // Each observation is a reachability witness: `quint run` fails when the definition is never
    // reached, so a satisfiable-but-unreached state cannot silently pass.
    let observations =
        [ "epoch-overlap", "observeSameEpochOverlap", "5"
          "file-prelude", "observeFilePrelude", "7"
          "named-handlers", "observeNamedHandlers", "13"
          "abort-drain", "observeAbortDrain", "17"
          "nested-reject", "observeNestedReject", "19"
          "publishing", "observePublishing", "23"
          "timeout-queue", "observeQueueTimeout", "29"
          "fifo-queue", "observeFifoQueue", "31"
          "toctou-balance", "observeToctouBalance", "37" ]

    // One deliberately broken rule per safety property. The spec marks the replaced line with
    // `// mutant:<id>`; a missing or duplicated anchor fails closed.
    let mutations =
        [ "file-prelude-exclusive", "true,   // mutant:file-prelude-exclusive", "filePreludeExclusive"
          "epoch-consistency",
          "st.filePrelude == 0 and st.activeRuns < 2   // mutant:epoch-consistency",
          "epochAccounting"
          "hook-exclusive", "true,   // mutant:hook-exclusive", "hookMutualExclusion"
          "named-handlers", "true,   // mutant:named-handlers", "namedOwnership"
          "claim-accounting",
          ".with(\"sessionsCreated\", st.sessionsCreated)   // mutant:claim-accounting",
          "poolAccounting"
          "ensure-tag",
          "st' = st.with(\"ensureState\", 2),   // mutant:ensure-tag",
          "ensureTagSound"
          "retention", "true,   // mutant:retention", "retentionProtectsClaimers"
          "stale-wakeup", ".with(\"queue\", st.queue),   // mutant:stale-wakeup", "queueAccounting"
          "toctou-claim",
          ".with(\"activeRuns\", st.activeRuns + 1)   // mutant:toctou-claim",
          "epochAccounting" ]

    type private Tool = { Executable: string; Prefix: string list }

    type private Outcome = { Name: string; Detail: string; Lines: string list; Ms: int64; Ok: bool }

    let private firstLine (text: string) =
        Output.nonEmptyLines text |> Array.tryHead |> Option.defaultValue ""

    let private tailOf (text: string) (count: int) =
        Output.nonEmptyLines text |> Array.rev |> Array.truncate count |> Array.rev |> Array.toList

    let private quintTool () : Tool =
        match Environment.GetEnvironmentVariable "QUINT_BIN" |> Option.ofObj with
        | Some path when path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ->
            { Executable = "node"; Prefix = [ path ] }
        | Some path -> { Executable = path; Prefix = [] }
        | None -> { Executable = "quint"; Prefix = [] }

    // Quint's TLC backend starts an Apalache server that writes `_apalache-out` into its working
    // directory; every backend call runs inside gitignored artifacts/formal/work, never the repo root.
    let private runTool (workDirectory: string) (tool: Tool) (arguments: string list) (timeout: TimeSpan) =
        Proc.runCapture workDirectory [] (Some timeout) tool.Executable (tool.Prefix @ arguments)

    let private toolchain (workDirectory: string) : string =
        let quint = quintTool ()

        let version =
            try
                runTool workDirectory quint [ "--version" ] (TimeSpan.FromSeconds 120.0)
            with ex ->
                failwithf
                    "%s is unavailable (%s). Install @informalsystems/quint@%s or point QUINT_BIN at its dist/src/cli.js."
                    quint.Executable
                    ex.Message
                    QuintVersion

        if version.ExitCode <> 0 then
            failwithf "quint --version exited with code %d: %s" version.ExitCode (firstLine (Proc.combined version))

        let reported = (Proc.combined version).Trim()

        if not (reported.Contains QuintVersion) then
            failwithf "quint %s is required, found '%s' (pin @informalsystems/quint@%s)" QuintVersion reported QuintVersion

        let java =
            try
                Proc.runCapture workDirectory [] (Some(TimeSpan.FromSeconds 60.0)) "java" [ "-version" ]
            with ex ->
                failwithf "java is unavailable (%s). Install Temurin/OpenJDK %s LTS." ex.Message JavaMajor

        let javaText = Proc.combined java
        let parsed = Text.RegularExpressions.Regex.Match(javaText, "version \"(\\d+)")

        if java.ExitCode <> 0 || not parsed.Success then
            failwithf "could not determine the java major version from '%s'" (firstLine javaText)

        let major = parsed.Groups.[1].Value

        if major <> JavaMajor then
            failwithf "java %s LTS is required, found major version %s: %s" JavaMajor major (firstLine javaText)

        sprintf "quint %s, OpenJDK %s" QuintVersion major

    let private typecheck (workDirectory: string) (specPath: string) =
        let result = runTool workDirectory (quintTool ()) [ "typecheck"; specPath ] (TimeSpan.FromSeconds 180.0)

        if result.ExitCode <> 0 then
            failwithf "quint typecheck failed: %s" (firstLine (Proc.combined result))

        "specs/quint/reactor.qnt typechecks"

    let private verifyModel (workDirectory: string) (specPath: string) =
        let result =
            runTool
                workDirectory
                (quintTool ())
                [ "verify"
                  "--backend=tlc"
                  "--invariant=safety"
                  sprintf "--max-steps=%d" MaxSteps
                  specPath ]
                (TimeSpan.FromSeconds TlcTimeoutSeconds)

        let text = Proc.combined result

        if result.ExitCode <> 0 then
            failwithf "TLC reported a violation: %s" (firstLine text)

        if not (text.Contains "No violation found") then
            failwithf "TLC did not report a completed invariant check: %s" (firstLine text)

        // The captured output keeps progress lines plus the final summary; the last match is the
        // completed state graph, not an intermediate progress report.
        let states =
            Text.RegularExpressions.Regex.Matches(text, "([\\d,]+) states generated, ([\\d,]+) distinct states found")

        let depth =
            Text.RegularExpressions.Regex.Match(text, "depth of the complete state graph search is ([\\d,]+)")

        let detail =
            if states.Count > 0 then
                let last = states.[states.Count - 1]

                let depthText =
                    if depth.Success then ", depth " + depth.Groups.[1].Value else ""

                sprintf
                    "safety holds, %s generated / %s distinct states%s, max-steps=%d"
                    last.Groups.[1].Value
                    last.Groups.[2].Value
                    depthText
                    MaxSteps
            else
                sprintf "safety holds, max-steps=%d" MaxSteps

        detail, (tailOf text 3)

    let private generateTraces (workDirectory: string) (specPath: string) (traceDirectory: string) : string * string list =
        let lines = ResizeArray<string>()

        for name, observation, seed in observations do
            let target = Path.Combine(traceDirectory, name + ".itf.json")

            let result =
                runTool
                    workDirectory
                    (quintTool ())
                    [ "run"
                      sprintf "--observation=%s" observation
                      sprintf "--out-itf=%s" target
                      sprintf "--seed=%s" seed
                      sprintf "--max-samples=%d" MaxSamples
                      sprintf "--max-steps=%d" MaxSteps
                      specPath ]
                    (TimeSpan.FromSeconds RunTimeoutSeconds)

            if result.ExitCode <> 0 then
                failwithf "observation %s failed: %s" observation (firstLine (Proc.combined result))

            if not (File.Exists target) || (FileInfo target).Length = 0L then
                failwithf "observation %s produced no ITF trace at %s" observation target

            lines.Add(sprintf "%s -> %s" observation (Path.GetFileName target))

        sprintf "%d reachability witnesses" observations.Length, List.ofSeq lines

    let private applyMutation (spec: string) (id: string) (replacement: string) : string =
        let marker = "// mutant:" + id
        let lines = spec.Replace("\r\n", "\n").Split '\n'

        let matches =
            lines
            |> Array.indexed
            |> Array.filter (fun (_, line) -> line.Contains(marker, StringComparison.Ordinal))

        if matches.Length <> 1 then
            failwithf "mutation %s expects exactly one '%s' anchor, found %d" id marker matches.Length

        let index, original = matches.[0]
        let indentation = original.Substring(0, original.Length - original.TrimStart().Length)
        lines.[index] <- indentation + replacement
        String.Join("\n", lines)

    let private runMutations (workDirectory: string) (specPath: string) (mutantDirectory: string) : string * string list =
        let spec = File.ReadAllText(specPath, Encoding.UTF8)
        let lines = ResizeArray<string>()

        for id, replacement, invariant in mutations do
            let mutated = applyMutation spec id replacement
            let path = Path.Combine(mutantDirectory, id + ".qnt")
            File.WriteAllText(path, mutated, UTF8Encoding(false))

            let result =
                runTool
                    workDirectory
                    (quintTool ())
                    [ "run"
                      sprintf "--invariant=%s" invariant
                      sprintf "--max-steps=%d" MutationSteps
                      sprintf "--max-samples=%d" MaxSamples
                      sprintf "--seed=%s" MutationSeed
                      path ]
                    (TimeSpan.FromSeconds RunTimeoutSeconds)

            let text = Proc.combined result

            if result.ExitCode = 0 then
                failwithf "mutation %s did not violate %s; the property is vacuous or the mutant is unreachable" id invariant

            if not (text.Contains "Invariant violated") then
                failwithf "mutation %s failed for the wrong reason: %s" id (firstLine text)

            lines.Add(sprintf "%s -> %s violated" id invariant)

        sprintf "%d counterexample witnesses" mutations.Length, List.ofSeq lines

    let private replayConformance (repoRoot: string) (traceDirectory: string) : string * string list =
        let arguments =
            [ "test"
              "tests/Fsion.Tests/Fsion.Tests.fsproj"
              "-c"
              "Release"
              "-p:TargetFrameworks=net10.0"
              "-f"
              "net10.0"
              "--filter"
              "Category=Formal" ]

        let result =
            Proc.runCapture
                repoRoot
                [ ("FSION_FORMAL_TRACE_DIR", Some traceDirectory) ]
                (Some(TimeSpan.FromSeconds ConformanceTimeoutSeconds))
                "dotnet"
                arguments

        let text = Proc.combined result

        if result.ExitCode <> 0 then
            failwithf "ITF conformance replay failed: %s" (String.Join(" | ", tailOf text 6))

        "FormalTraceReplayTests passed against the generated traces", (tailOf text 4)

    let private formatOutcome (outcome: Outcome) =
        let secs = float outcome.Ms / 1000.0
        let status = if outcome.Ok then "PASS" else "FAIL"
        printfn "%s %s (%s) [%.2fs]" status outcome.Name outcome.Detail secs

        for line in outcome.Lines |> List.truncate 10 do
            printfn "  %s" line

    let private runStep (name: string) (work: unit -> string * string list) : Outcome =
        printfn ""
        printfn "== %s" name
        let watch = Stopwatch.StartNew()

        try
            let detail, lines = work ()
            watch.Stop()
            let outcome = { Name = name; Detail = detail; Lines = lines; Ms = watch.ElapsedMilliseconds; Ok = true }
            formatOutcome outcome
            outcome
        with ex ->
            watch.Stop()
            let outcome = { Name = name; Detail = ex.Message; Lines = []; Ms = watch.ElapsedMilliseconds; Ok = false }
            formatOutcome outcome
            outcome

    let run (repoRoot: string) : int =
        let artifacts = Path.Combine(repoRoot, "artifacts", "formal")
        let workDirectory = Path.Combine(artifacts, "work")
        let traceDirectory = Path.Combine(artifacts, "traces")
        let mutantDirectory = Path.Combine(artifacts, "mutants")
        let specPath = Path.Combine(repoRoot, SpecPath)

        for directory in [ workDirectory; traceDirectory; mutantDirectory ] do
            if Directory.Exists directory then
                Directory.Delete(directory, true)

            Directory.CreateDirectory directory |> ignore

        printfn "formal verification: %s" SpecPath

        let apalacheFree () =
            for stray in [ Path.Combine(repoRoot, "_apalache-out"); Path.Combine(repoRoot, "specs", "quint", "_apalache-out") ] do
                if Directory.Exists stray then
                    failwithf "quint wrote Apalache state into the repository: %s" stray

            "no Apalache state in the repository", []

        let outcomes =
            [ runStep "toolchain" (fun () -> toolchain workDirectory, [])
              runStep "typecheck" (fun () -> typecheck workDirectory specPath, [])
              runStep "tlc" (fun () -> verifyModel workDirectory specPath)
              runStep "observations" (fun () -> generateTraces workDirectory specPath traceDirectory)
              runStep "mutations" (fun () -> runMutations workDirectory specPath mutantDirectory)
              runStep "conformance" (fun () -> replayConformance repoRoot traceDirectory)
              runStep "hygiene" apalacheFree ]

        let failures = outcomes |> List.filter (fun outcome -> not outcome.Ok)

        printfn ""
        printfn "%d steps, %d failed" outcomes.Length failures.Length
        printfn (if failures.IsEmpty then "FORMAL: PASS" else "FORMAL: FAIL")
        if failures.IsEmpty then 0 else 1
