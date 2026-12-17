namespace Fsion.Harness

module Formal =

    // Development-time formal verification of the fsion reactor and cross-process endpoint
    // models. Nothing here is referenced by the shipping binaries: Quint, TLC and the JVM only
    // exist for this command.

    open System
    open System.Diagnostics
    open System.IO
    open System.Text
    open System.Text.Json
    open System.Text.Json.Nodes
    open System.Text.RegularExpressions

    [<Literal>]
    let QuintVersion = "0.35.0"

    [<Literal>]
    let JavaMajor = "25"

    [<Literal>]
    let MaxSamples = 20000

    [<Literal>]
    let MutationSteps = 100

    // The hook-exclusive counterexample needs a long named-turn/reader interleaving; the
    // simulator finds it reliably only with a larger budget than the observations use.
    [<Literal>]
    let MutationSamples = 200000

    [<Literal>]
    let MutationSeed = "11"

    [<Literal>]
    let TlcTimeoutSeconds = 1800.0

    [<Literal>]
    let RunTimeoutSeconds = 180.0

    [<Literal>]
    let ConformanceTimeoutSeconds = 1800.0

    type Spec =
        { Name: string
          Path: string
          Source: string
          Observations: (string * string * string * int) list
          Mutations: (string * string * string) list }

    let reactorSpec =
        { Name = "reactor"
          Path = "specs/quint/reactor.qnt"
          Source = "specs/quint/reactor.qnt"
          Observations =
            // (fixture, observation, seed, max-steps): the simulator's search is seed *and* bound
            // sensitive, so every witness pins both instead of sharing one global step cap.
            [ "epoch-overlap", "observeSameEpochOverlap", "5", 30
              "file-prelude", "observeFilePrelude", "7", 30
              "named-handlers", "observeNamedHandlers", "1", 40
              "abort-drain", "observeAbortDrain", "17", 30
              "nested-reject", "observeNestedReject", "19", 30
              "publishing", "observePublishing", "23", 30
              "timeout-queue", "observeQueueTimeout", "1", 30
              "fifo-queue", "observeFifoQueue", "31", 50
              "toctou-balance", "observeToctouBalance", "37", 30
              "retention", "observeRetention", "41", 30
              "ensure-warm", "observeEnsureWarm", "43", 30
              "adaptive-bump", "observeAdaptiveBump", "3", 30
              "adaptive-decay", "observeAdaptiveDecay", "1", 40 ]
          Mutations =
            // One deliberately broken rule per safety property. The spec marks the replaced line
            // with `// mutant:<id>`; a missing or duplicated anchor fails closed.
            [ "file-prelude-exclusive", "true,   // mutant:file-prelude-exclusive", "filePreludeExclusive"
              "epoch-consistency",
              "st.filePrelude == 0 and st.activeRuns < 2   // mutant:epoch-consistency",
              "epochAccounting"
              "hook-exclusive", "true,   // mutant:hook-exclusive", "hookMutualExclusion"
              "named-handlers", "true,   // mutant:named-handlers", "namedOwnership"
              "claim-accounting",
              ".with(\"claimers\", st.claimers),   // mutant:claim-accounting",
              "poolAccounting"
              "ensure-tag",
              "true,   // mutant:ensure-tag",
              "ensureTagSound"
              "retention", "true,   // mutant:retention", "retentionProtectsClaimers"
              "stale-wakeup", ".with(\"queue\", st.queue),   // mutant:stale-wakeup", "queueAccounting"
              "toctou-claim",
              ".with(\"activeRuns\", st.activeRuns + 1)   // mutant:toctou-claim",
              "epochAccounting"
              "adaptive-bound",
              "def bumpedWarmTarget: int = if (st.warm == 0 and st.warmTarget < MAX_WARM) st.warmTarget + 2 else st.warmTarget",
              "adaptiveBounds"
              "decay-trim",
              ".with(\"warm\", st.warm),   // mutant:decay-trim",
              "adaptiveBounds" ] }

    let endpointSpec =
        { Name = "endpoint"
          Path = "specs/quint/endpoint.qnt"
          Source = "specs/quint/endpoint.qnt"
          Observations =
            [ "cold-start-lease", "observeColdLease", "1", 120
              "busy-attach", "observeBusyAttach", "1", 120
              "endpoint-owner", "observeEndpointOwner", "1", 120
              "retirement-pending", "observeRetirementPending", "1", 120
              "sibling-idle-closed", "observeSiblingIdleClosed", "1", 120
              "sibling-draining", "observeSiblingDraining", "1", 120
              "sibling-drained", "observeSiblingDrained", "1", 120
              "wedge-timeout", "observeWedgeTimeout", "1", 120
              "wedge-disconnect", "observeWedgeDisconnect", "1", 120
              "tainted-drain", "observeTaintedDrain", "1", 120
              "cooperative-timeout", "observeCooperativeTimeout", "1", 120
              "shutdown-no-respawn", "observeShutdownNoRespawn", "1", 120
              "idempotent-stop", "observeIdempotentStop", "1", 120
              "oneshot-collision", "observeOneshotCollision", "1", 120
              "oneshot-isolated", "observeOneshotIsolated", "1", 120
              "named-loss", "observeNamedLoss", "1", 120
              "named-reset", "observeNamedReset", "1", 120
              "generation-reset-race", "observeGenerationResetRace", "1", 120
              "generation-ttl-race", "observeGenerationTtlRace", "1", 120
              "ttl-stale", "observeTtlStale", "1", 120
              "ttl-current", "observeTtlCurrent", "1", 120
              "stdin-detached", "observeStdinDetached", "1", 120
              "stdin-routing", "observeStdinRouting", "1", 120
              "late-discard", "observeLateDiscard", "1", 120
              "batch-stale-retry", "observeBatchStaleRetry", "1", 120
              "batch-hardkill-retry", "observeBatchHardkillRetry", "1", 120
              "batch-no-response", "observeBatchNoRetry", "1", 120
              "batch-deadline", "observeBatchDeadline", "1", 120
              "batch-fresh-eof", "observeBatchFreshEof", "1", 120
              "batch-outcome-unknown", "observeBatchOutcomeUnknown", "1", 140
              "stream-chunks", "observeStreamChunks", "1", 140
              "stream-disconnect", "observeStreamDisconnect", "1", 140 ]
          Mutations =
            [ "cold-start-lease", "true,   // mutant:cold-start-lease", "coldStartSafe"
              "bind-after-init", "true,   // mutant:bind-after-init", "endpointExclusive"
              "sibling-idle-close",
              ".with(\"connB\", if (triggerA == 1) b else CONN_CLOSED)   // mutant:sibling-idle-close",
              "siblingClosure"
              "late-chunk-discard",
              "st' = st.with(\"lateRouted\", 1),   // mutant:late-chunk-discard",
              "multiplexSound"
              "detach-before-executed", "true,   // mutant:detach-before-executed", "multiplexSound"
              "cooperative-not-retire",
              ".with(\"cooperative\", 1).with(\"retireCause\", RETIRE_WEDGED_TIMEOUT).with(\"wedged\", 1).with(\"tainted\", 1) }   // mutant:cooperative-not-retire",
              "retirementSound"
              "tombstone-only-shutdown",
              ".with(\"tombstone\", NONE).with(\"clearedBy\", CLEAR_SHUTDOWN) }   // mutant:tombstone-only-shutdown",
              "tombstoneSound"
              "stop-before-release", "true,   // mutant:stop-before-release", "endpointExclusive"
              "respawn-only-retirement", "true,   // mutant:respawn-only-retirement", "retirementSound"
              "idempotent-socket",
              "st' = st.with(\"lateStopped\", 1).with(\"stopCalls\", 2).with(\"socket\", NONE) }   // mutant:idempotent-socket",
              "endpointExclusive"
              "generation-loss-before-acquire",
              "else st.with(\"named\", NAMED_LIVE).with(\"tombstone\", GEN2) }   // mutant:generation-loss-before-acquire",
              "tombstoneSound"
              "ttl-stale-delete",
              "st' = st.with(\"sweep\", SWEEP_STALE).with(\"tombstone\", NONE) }   // mutant:ttl-stale-delete",
              "tombstoneSound"
              "ttl-current-generation-only",
              "true,   // mutant:ttl-current-generation-only",
              "tombstoneSound"
              "oneshot-isolation",
              ".with(\"oneshotOwner\", ONESHOT_OWNER).with(\"owner\", GEN1) }   // mutant:oneshot-isolation",
              "oneshotIsolation"
              "batch-reuse-without-probe",
              "true,   // mutant:batch-reuse-without-probe",
              "batchRetrySound"
              "batch-retry-cause",
              "st.batch == BATCH_NO_RESPONSE,   // mutant:batch-retry-cause",
              "batchRetrySound"
              "batch-non-replayable-retry",
              "true,   // mutant:batch-non-replayable-retry",
              "batchOutcomeSound"
              "duplicate-execution",
              "st.stage == STAGE_SERVE, true,   // mutant:duplicate-execution",
              "multiplexSound"
              "duplicate-response",
              "st.stage == STAGE_SERVE, true,   // mutant:duplicate-response",
              "multiplexSound"
              "pending-exit1",
              "st' = st.with(\"connA\", CONN_CLOSED).with(\"respA\", 1) }   // mutant:pending-exit1",
              "multiplexSound"
              "stream-chunk-bound",
              "st.streamTerminal == 0, st.streamChunks < 4,   // mutant:stream-chunk-bound",
              "streamSound"
              "stream-terminal-state",
              "st' = st.with(\"stream\", STREAM_CHUNKING).with(\"streamTerminal\", 1) }   // mutant:stream-terminal-state",
              "streamSound" ] }

    let specs = [ reactorSpec; endpointSpec ]

    let private javaVersionPattern = Regex("version \"(\\d+)", RegexOptions.Compiled)

    let private tlcStatesPattern =
        Regex("([\\d,]+) states generated, ([\\d,]+) distinct states found", RegexOptions.Compiled)

    let private tlcDepthPattern =
        Regex("depth of the complete state graph search is ([\\d,]+)", RegexOptions.Compiled)

    type private Tool = { Executable: string; Prefix: string list }

    type private Outcome = { Name: string; Detail: string; Lines: string list; Ms: int64; Ok: bool }

    let private firstLine (text: string) =
        Output.nonEmptyLines text |> Array.tryHead |> Option.defaultValue ""

    let private tailOf (text: string) (count: int) =
        Output.nonEmptyLines text |> Array.rev |> Array.truncate count |> Array.rev |> Array.toList

    let private quintTool (quintBinOverride: string option) : Tool =
        match quintBinOverride |> Option.map (fun s -> s.Trim()) |> Option.filter (not << String.IsNullOrEmpty) with
        | Some path when path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ->
            { Executable = "node"; Prefix = [ path ] }
        | Some path -> { Executable = path; Prefix = [] }
        | None -> { Executable = "quint"; Prefix = [] }

    // Quint's TLC backend starts an Apalache server that writes `_apalache-out` into its working
    // directory; every backend call runs inside gitignored artifacts/formal/work, never the repo root.
    let private runTool (workDirectory: string) (tool: Tool) (arguments: string list) (timeout: TimeSpan) =
        Proc.runCapture workDirectory [] (Some timeout) tool.Executable (tool.Prefix @ arguments)

    let private tlcStateSummary (text: string) : string =
        let states = tlcStatesPattern.Matches text
        let depth = tlcDepthPattern.Match text

        if states.Count > 0 then
            let last = states.[states.Count - 1]
            let depthText = if depth.Success then ", depth " + depth.Groups.[1].Value else ""

            sprintf "safety holds, %s generated / %s distinct states%s" last.Groups.[1].Value last.Groups.[2].Value depthText
        else
            "safety holds"

    /// Verify that `reported` matches the pinned QuintVersion (exact token, not substring).
    let isExpectedQuintVersion (reported: string) : bool =
        String.Equals(reported.Trim(), QuintVersion, StringComparison.Ordinal)

    /// Extract the Java major version from `java -version` output.
    let parseJavaMajor (output: string) : string option =
        let m = javaVersionPattern.Match output
        if m.Success then Some m.Groups.[1].Value else None

    let private toolchain (workDirectory: string) (quint: Tool) : string =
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

        if not (isExpectedQuintVersion reported) then
            failwithf "quint %s is required, found '%s' (pin @informalsystems/quint@%s)" QuintVersion reported QuintVersion

        let java =
            try
                Proc.runCapture workDirectory [] (Some(TimeSpan.FromSeconds 60.0)) "java" [ "-version" ]
            with ex ->
                failwithf "java is unavailable (%s). Install Temurin/OpenJDK %s LTS." ex.Message JavaMajor

        let javaText = Proc.combined java

        match java.ExitCode, parseJavaMajor javaText with
        | 0, Some major when major = JavaMajor -> sprintf "quint %s, OpenJDK %s" QuintVersion major
        | 0, Some major ->
            failwithf "java %s LTS is required, found major version %s: %s" JavaMajor major (firstLine javaText)
        | _ ->
            failwithf "could not determine the java major version from '%s'" (firstLine javaText)

    let private typecheck (workDirectory: string) (quint: Tool) (spec: Spec) =
        let result = runTool workDirectory quint [ "typecheck"; spec.Path ] (TimeSpan.FromSeconds 180.0)

        if result.ExitCode <> 0 then
            failwithf "quint typecheck failed: %s" (firstLine (Proc.combined result))

        spec.Source + " typechecks"

    let private verifyModel (workDirectory: string) (quint: Tool) (spec: Spec) =
        // TLC is exhaustive: no --max-steps here, or the reported depth and the explored graph
        // could disagree (the summary below reports the depth TLC actually reached).
        let result =
            runTool
                workDirectory
                quint
                [ "verify"; "--backend=tlc"; "--invariant=safety"; spec.Path ]
                (TimeSpan.FromSeconds TlcTimeoutSeconds)

        let text = Proc.combined result

        if result.ExitCode <> 0 then
            failwithf "TLC reported a violation in %s: %s" spec.Source (firstLine text)

        if not (text.Contains "No violation found") then
            failwithf "TLC did not report a completed invariant check: %s" (firstLine text)

        // The captured output keeps progress lines plus the final summary; the last match is the
        // completed state graph, not an intermediate progress report.
        tlcStateSummary text, tailOf text 3

    let private generateTraces
        (workDirectory: string)
        (quint: Tool)
        (spec: Spec)
        (traceDirectory: string)
        : string * string list =
        let lines = ResizeArray<string>()

        // quint records the spec path it was given in `#meta.source`; the checked-in fixtures
        // must stay repo-relative and host independent (Q:\... paths must never be committed).
        let normalizeSource (path: string) =
            let text = File.ReadAllText(path, Encoding.UTF8)
            let root = (JsonNode.Parse text).AsObject()
            root.["#meta"].AsObject().["source"] <- JsonValue.Create(spec.Source)
            File.WriteAllText(path, root.ToJsonString(), UTF8Encoding(false))

        for name, observation, seed, maxSteps in spec.Observations do
            let target = Path.Combine(traceDirectory, name + ".itf.json")

            let result =
                runTool
                    workDirectory
                    quint
                    [ "run"
                      sprintf "--observation=%s" observation
                      sprintf "--out-itf=%s" target
                      sprintf "--seed=%s" seed
                      sprintf "--max-samples=%d" MaxSamples
                      sprintf "--max-steps=%d" maxSteps
                      spec.Path ]
                    (TimeSpan.FromSeconds RunTimeoutSeconds)

            if result.ExitCode <> 0 then
                failwithf "observation %s failed: %s" observation (firstLine (Proc.combined result))

            if not (File.Exists target) || (FileInfo target).Length = 0L then
                failwithf "observation %s produced no ITF trace at %s" observation target

            normalizeSource target
            lines.Add(sprintf "%s -> %s" observation (Path.GetFileName target))

        sprintf "%d reachability witnesses" spec.Observations.Length, List.ofSeq lines

    /// Replace the single line containing `// mutant:<id>` with `replacement`, preserving indentation.
    let applyMutation (spec: string) (id: string) (replacement: string) : string =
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

    let private runMutations
        (workDirectory: string)
        (quint: Tool)
        (spec: Spec)
        (mutantDirectory: string)
        : string * string list =
        let source = File.ReadAllText(spec.Path, Encoding.UTF8)
        let lines = ResizeArray<string>()

        for id, replacement, invariant in spec.Mutations do
            let mutated = applyMutation source id replacement
            let path = Path.Combine(mutantDirectory, id + ".qnt")
            File.WriteAllText(path, mutated, UTF8Encoding(false))

            let result =
                runTool
                    workDirectory
                    quint
                    [ "run"
                      sprintf "--invariant=%s" invariant
                      sprintf "--max-steps=%d" MutationSteps
                      sprintf "--max-samples=%d" MutationSamples
                      sprintf "--seed=%s" MutationSeed
                      path ]
                    (TimeSpan.FromSeconds RunTimeoutSeconds)

            let text = Proc.combined result

            if result.ExitCode = 0 then
                failwithf "mutation %s did not violate %s; the property is vacuous or the mutant is unreachable" id invariant

            if not (text.Contains "Invariant violated") then
                failwithf "mutation %s failed for the wrong reason: %s" id (firstLine text)

            lines.Add(sprintf "%s -> %s violated" id invariant)

        sprintf "%d counterexample witnesses" spec.Mutations.Length, List.ofSeq lines

    let private replayConformance (repoRoot: string) (traceDirectories: (string * string) list) : string * string list =
        // The repository ships net10.0 and net11.0; replay the traces on both so the conformance
        // proof is never silently narrowed to one target framework.
        let buildArgs = [ "build"; Test.Project; "-c"; "Release" ]

        let buildResult =
            Proc.runCapture
                repoRoot
                []
                (Some(TimeSpan.FromSeconds ConformanceTimeoutSeconds))
                "dotnet"
                buildArgs

        if buildResult.ExitCode <> 0 then
            failwithf "building %s failed: %s" Test.Project (String.Join(" | ", tailOf (Proc.combined buildResult) 6))

        let environment =
            traceDirectories
            |> List.map (fun (name, directory) -> (name, Some directory))

        let mutable lines = []

        for framework in [ "net10.0"; "net11.0" ] do
            // Real-code conformance spawns the shipping binaries, so the formal entry point
            // builds the same zero-CRT client the gate publishes instead of assuming a prior
            // gate invocation (a clean checkout must work on its own).
            let publishDirectory = Path.Combine(repoRoot, "artifacts", "publish", "fsion", framework)
            Client.buildClient repoRoot publishDirectory "" framework None |> ignore

            let result =
                Proc.runCapture
                    repoRoot
                    environment
                    (Some(TimeSpan.FromSeconds ConformanceTimeoutSeconds))
                    "dotnet"
                    (Test.arguments Test.Project framework "Category=Formal")

            let text = Proc.combined result

            if result.ExitCode <> 0 then
                failwithf "ITF conformance replay failed on %s: %s" framework (String.Join(" | ", tailOf text 6))

            lines <- lines @ [ framework + ": " + (tailOf text 3 |> List.head) ]

        "Formal conformance replay passed against the generated traces on net10.0 and net11.0", lines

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
        let traceRoot = Path.Combine(artifacts, "traces")
        let mutantRoot = Path.Combine(artifacts, "mutants")
        let quint = quintTool (Environment.GetEnvironmentVariable "QUINT_BIN" |> Option.ofObj)

        for directory in [ workDirectory; traceRoot; mutantRoot ] do
            if Directory.Exists directory then
                Directory.Delete(directory, true)

            Directory.CreateDirectory directory |> ignore

        let traceDirectories =
            specs
            |> List.map (fun spec ->
                let directory = Path.Combine(traceRoot, spec.Name)
                let mutants = Path.Combine(mutantRoot, spec.Name)
                Directory.CreateDirectory directory |> ignore
                Directory.CreateDirectory mutants |> ignore
                let runtimeSpec = { spec with Path = Path.Combine(repoRoot, spec.Path) }
                spec.Name, runtimeSpec, directory, mutants)

        printfn "formal verification: %s" (String.Join(", ", specs |> List.map (fun spec -> spec.Source)))

        let apalacheFree () =
            for stray in [ Path.Combine(repoRoot, "_apalache-out"); Path.Combine(repoRoot, "specs", "quint", "_apalache-out") ] do
                if Directory.Exists stray then
                    failwithf "quint wrote Apalache state into the repository: %s" stray

            "no Apalache state in the repository", []

        let results = ResizeArray<Outcome>()
        let mutable toolchainFailed = false
        let mutable observationsFailed = false

        let runNamed name work =
            let outcome = runStep name work
            results.Add outcome

            if not outcome.Ok then
                if name = "toolchain" then toolchainFailed <- true
                if name.EndsWith ": observations" then observationsFailed <- true

            outcome.Ok

        let toolchainPassed = runNamed "toolchain" (fun () -> toolchain workDirectory quint, [])

        for _, spec, traceDirectory, mutantDirectory in traceDirectories do
            let typecheckPassed =
                toolchainPassed && runNamed (spec.Name + ": typecheck") (fun () -> typecheck workDirectory quint spec, [])

            if typecheckPassed then
                runNamed (spec.Name + ": tlc") (fun () -> verifyModel workDirectory quint spec) |> ignore

                if runNamed (spec.Name + ": observations") (fun () -> generateTraces workDirectory quint spec traceDirectory) then
                    runNamed (spec.Name + ": mutations") (fun () -> runMutations workDirectory quint spec mutantDirectory)
                    |> ignore

        let conformancePassed =
            not toolchainFailed
            && not observationsFailed
            && runNamed
                "conformance"
                (fun () ->
                    replayConformance
                        repoRoot
                        [ "FSION_FORMAL_TRACE_DIR", Path.Combine(traceRoot, reactorSpec.Name)
                          "FSION_FORMAL_ENDPOINT_TRACE_DIR", Path.Combine(traceRoot, endpointSpec.Name) ])

        conformancePassed |> ignore
        runNamed "hygiene" apalacheFree |> ignore

        let failures = results |> Seq.filter (fun outcome -> not outcome.Ok) |> Seq.toList

        printfn ""
        printfn "%d steps, %d failed" results.Count failures.Length
        printfn (if failures.IsEmpty then "FORMAL: PASS" else "FORMAL: FAIL")
        if failures.IsEmpty then 0 else 1
