module Fsiond.SessionHost

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Tasks
open Fsion.Protocol
open Fsiond.Ambient
open Fsiond.CheckEvaluator
open Fsiond.FsiEvaluator
open Fsiond.GlobalHooks
open Fsiond.HandleTracker
open Fsiond.ProcessStateGate
open Fsiond.RunTextWriter
open Fsiond.RuntimeGuards
open Fsiond.SessionLifecycle
open Fsiond.SessionPool

type RunOutcome =
    { ExitCode: int
      StandardOut: string
      StandardError: string
      Diagnostics: ScriptDiagnostic[]
      TimedOut: bool }

type ExecutionReport =
    { Outcome: RunOutcome
      Wedged: bool
      Tainted: bool
      CanceledBeforeExecution: bool }

[<NoComparison; NoEquality>]
type RunStreamSink =
    { WriteStdout: string -> bool
      WriteStderr: string -> bool
      Flush: unit -> bool
      Abort: unit -> unit
      Complete: (unit -> unit) -> bool }

[<NoComparison>]
type SessionHostOptions =
    { EndpointName: string
      GenerationId: string
      PoolSize: int
      SessionTtlMinutes: float
      TrimIdleMinutes: float
      Oneshot: bool
      LogPath: string option
      Prelude: Prelude.Spec }

let private appendMessage (text: string) (message: string) =
    if text.Length = 0 || text.EndsWith("\n", StringComparison.Ordinal) then
        text + message
    else
        text + Environment.NewLine + message

let private errorOutcome (stderr: string) : RunOutcome =
    { ExitCode = 1
      StandardOut = ""
      StandardError = stderr
      Diagnostics = [||]
      TimedOut = false }

let private invalidWorkingDirectoryOutcome (ex: InvalidWorkingDirectoryException) : RunOutcome =
    errorOutcome ("fsion: working directory not found or inaccessible: " + ex.Directory + Environment.NewLine)

let private timeoutOutcome (timeoutMs: int) : RunOutcome =
    { ExitCode = TimeoutExitCode
      StandardOut = ""
      StandardError = timeoutMessage timeoutMs
      Diagnostics = [||]
      TimedOut = true }

type private RunnerThreadPool() =
    let gate = obj ()
    let idle = Stack<AutoResetEvent * ref<obj>>()

    member _.Run(work: unit -> 'T) : Task<'T> =
        let tcs = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

        let action () =
            try
                tcs.TrySetResult(work ()) |> ignore
            with ex ->
                tcs.TrySetException(ex) |> ignore

        let claimed =
            lock gate (fun () ->
                if idle.Count > 0 then
                    let signal, jobRef = idle.Pop()
                    jobRef.Value <- box action
                    ValueSome signal
                else
                    ValueNone)

        match claimed with
        | ValueSome signal -> signal.Set() |> ignore
        | ValueNone ->
            let signal = new AutoResetEvent(false)
            let jobRef = ref (box action)

            let t =
                Thread(fun () ->
                    let rec loop () =
                        let nextJob =
                            lock gate (fun () ->
                                let v = jobRef.Value
                                jobRef.Value <- null
                                v)

                        match nextJob with
                        | :? (unit -> unit) as fn ->
                            try
                                fn ()
                            finally
                                SynchronizationContext.SetSynchronizationContext null
                        | _ -> ()

                        let keep =
                            lock gate (fun () ->
                                if idle.Count < 8 then
                                    idle.Push(signal, jobRef)
                                    true
                                else
                                    false)

                        if keep then
                            if signal.WaitOne(60000) then
                                loop ()
                            else
                                let removed =
                                    lock gate (fun () ->
                                        if isNull jobRef.Value then
                                            let remaining = ResizeArray<AutoResetEvent * ref<obj>>()
                                            let mutable found = false

                                            while idle.Count > 0 do
                                                let item = idle.Pop()

                                                if Object.ReferenceEquals(fst item, signal) then
                                                    found <- true
                                                else
                                                    remaining.Add item

                                            for i = remaining.Count - 1 downto 0 do
                                                idle.Push remaining.[i]

                                            found
                                        else
                                            false)

                                if removed then
                                    try
                                        signal.Dispose()
                                    with _ ->
                                        ()
                                else
                                    // A caller popped us and assigned jobRef under gate; wait for its
                                    // signal.Set() so the AutoResetEvent is always consumed before re-pooling.
                                    signal.WaitOne() |> ignore
                                    loop ()
                        else
                            try
                                signal.Dispose()
                            with _ ->
                                ()

                    loop ())

            t.IsBackground <- true
            t.Name <- "fsiond-runner"
            t.Start()

        tcs.Task

type SessionHost(options: SessionHostOptions) =
    let runnerPool = RunnerThreadPool()
    let () = initializeBaseline ()
    let daemonBaselineGlobalState = captureGlobalState ()
    let configuredPoolSize = if options.Oneshot then 1 else max 0 options.PoolSize

    let warmPolicy =
        if options.Oneshot then
            WarmPoolPolicy.fixedDepth 1
        else
            WarmPoolPolicy.resolve options.PoolSize

    let claimWaiters = ref 0
    let creationGate = new SemaphoreSlim(1, 1)
    let processState = ProcessStateGate(options.EndpointName)
    let executed = ref 0
    let logDetail message = options.LogPath |> Option.iter (fun _ -> Log.info options.LogPath message)

    let cleaner =
        SessionCleaner(
            creationGate,
            processState,
            daemonBaselineGlobalState,
            (fun () -> Volatile.Read(&claimWaiters.contents) = 0),
            options.TrimIdleMinutes,
            logDetail
        )

    let pool =
        SessionPool(
            options.Prelude,
            configuredPoolSize,
            options.Oneshot,
            options.LogPath,
            creationGate,
            processState,
            cleaner,
            claimWaiters,
            logDetail,
            warmPolicy = warmPolicy
        )

    let namedStore =
        NamedSessionStore(
            options.EndpointName,
            options.GenerationId,
            options.SessionTtlMinutes,
            cleaner,
            daemonBaselineGlobalState,
            pool.SignalReplenish,
            (fun message -> Log.error options.LogPath message)
        )

    do
        pool.StartBackgroundReplenisher()

        if not options.Oneshot && namedStore.TtlMs > 0L then
            let sweepIntervalMs = int (min 5000L (max 250L (namedStore.TtlMs / 4L)))

            Task.Factory.StartNew(
                (fun () ->
                    while true do
                        Thread.Sleep sweepIntervalMs
                        namedStore.SweepExpired()),
                TaskCreationOptions.LongRunning
            )
            |> ignore

    member _.DesiredSpec = pool.DesiredSpec

    member _.RespawnEnvironment() = processState.RespawnEnvironment()

    member _.EnsureWarm(spec: Prelude.Spec) = pool.EnsureWarm spec

    member _.IsWarm = pool.IsWarm

    member _.WarmTarget = pool.TargetPoolSize

    member _.WarmMax = pool.MaxPoolSize

    member _.AbortWedgedWaiters() = processState.AbortWedged()

    member _.ExecutedCount = executed.Value

    member _.Execute
        (
            request: ExecuteRequest,
            disconnectToken: CancellationToken,
            ?createStdinReader: CancellationToken -> TextReader,
            ?streamSink: RunStreamSink
        ) : ExecutionReport =
        let timeoutMs = request.TimeoutMs
        use runCts = new CancellationTokenSource()

        let runStdin =
            match createStdinReader with
            | Some factory -> factory runCts.Token
            | None -> TextReader.Null

        let timeoutFired = ref 0
        let evaluationStarted = ref 0
        let canceledBeforeExecution = ref 0
        let canceledSignal = new TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let signalSupervisorAndCancel () =
            // Signal the supervisor BEFORE calling runCts.Cancel() so a blocking user callback
            // registered on fsionFsiState.CancellationToken cannot prevent the 1500ms grace timer.
            canceledSignal.TrySetResult() |> ignore

            ThreadPool.QueueUserWorkItem(fun _ ->
                try
                    runCts.Cancel()
                with _ ->
                    ())
            |> ignore

        use _disconnectRegistration = disconnectToken.Register(fun () -> signalSupervisorAndCancel ())
        let outWriter = new RunTextWriter()
        let errWriter = new RunTextWriter()
        let mutable capturedExit: (int * string) option = None
        let handlerDrift = ref false
        let mutable taintTurn: HandleTracker.TaintTurnState = Unchecked.defaultof<_>
        let unstreamedOut = ref ""
        let unstreamedErr = ref ""

        let acquisitionDeadline =
            if timeoutMs > 0 then
                Environment.TickCount64 + int64 timeoutMs
            else
                Int64.MaxValue

        let remainingAcquisitionMs () =
            if timeoutMs > 0 then
                max 0 (int (min (int64 Int32.MaxValue) (acquisitionDeadline - Environment.TickCount64)))
            else
                Timeout.Infinite

        let exitOutcome code marker =
            { ExitCode = code
              StandardOut = outWriter.SafeTextBeforeMarker marker
              StandardError = errWriter.SafeTextBeforeMarker marker
              Diagnostics = [||]
              TimedOut = false }

        let runInSession
            (claimed: WarmSession)
            (stateless: bool)
            (exclusiveHooks: bool)
            (startHandlers: unit -> unit)
            (finishHandlers: WarmSession -> unit)
            =
            // Session acquisition happens before the --timeout evaluation budget is armed.
            let gateDeadline =
                if timeoutMs > 0 then
                    Environment.TickCount64 + int64 timeoutMs
                else
                    Int64.MaxValue

            let remainingGateMs () =
                if timeoutMs > 0 then
                    max 0 (int (min (int64 Int32.MaxValue) (gateDeadline - Environment.TickCount64)))
                else
                    Timeout.Infinite

            let started = Stopwatch.GetTimestamp()
            let mutable evaluateMs = 0.0
            let mutable handleBaseline = emptyBaseline
            let mutable entered = false
            let mutable handlersStarted = false
            let mutable handlersFinished = false

            let closeHandlers () =
                if handlersStarted && not handlersFinished then
                    handlersFinished <- true
                    finishHandlers claimed

                    let unexpected = GlobalHooks.unexpectedHandlers daemonBaselineGlobalState.Hooks

                    if not (unexpected |> Array.isEmpty) then
                        handlerDrift.Value <- true

                        unexpected
                        |> Array.truncate 8
                        |> Array.iter (fun (kind, handler) ->
                            logDetail ("handler drift " + kind + " " + GlobalHooks.describe handler))

            let acquiredHooks =
                tryEnterHookIsolation exclusiveHooks (remainingGateMs ()) disconnectToken

            try
                let gateWaitMs = remainingGateMs ()
                let acquiredGate =
                    acquiredHooks
                    && processState.Enter(request.WorkingDirectory, request.Environment, timeoutMs > 0, gateWaitMs, disconnectToken)

                if not acquiredGate then
                    disconnectToken.ThrowIfCancellationRequested()
                    timeoutOutcome timeoutMs
                else
                    entered <- true

                    try
                        Ambient.set { Out = outWriter; Error = errWriter; In = runStdin }
                        handlersStarted <- true
                        startHandlers ()

                        try
                            claimed.BindExecutionContext(
                                runCts.Token,
                                fun code marker ->
                                    if capturedExit.IsNone then
                                        capturedExit <- Some(code, marker)

                                    outWriter.Write marker
                                    errWriter.Write marker
                            )

                            try
                                let prepared = prepareExecution options.LogPath claimed.Session.Value.InteractiveChecker request

                                match streamSink with
                                | Some sink ->
                                    outWriter.EnableStreaming(sink.WriteStdout, sink.Flush, claimed.ExitMarker, None)
                                    errWriter.EnableStreaming(sink.WriteStderr, sink.Flush, claimed.ExitMarker, prepared.StderrNormalizer)
                                | None -> ()

                                disconnectToken.ThrowIfCancellationRequested()
                                Volatile.Write(&evaluationStarted.contents, 1)

                                try
                                    use _timeoutTimer =
                                        if timeoutMs > 0 then
                                            new Timer(
                                                (fun _ ->
                                                    Volatile.Write(&timeoutFired.contents, 1)
                                                    signalSupervisorAndCancel ()),
                                                null,
                                                timeoutMs,
                                                Timeout.Infinite
                                            )
                                        else
                                            Unchecked.defaultof<Timer>

                                    if stateless then
                                        handleBaseline <- captureBeforeRun ()

                                    let turn =
                                        beginTaintTurn
                                            (Seq.append claimed.ManagedAssemblies prepared.ManagedAssemblies)
                                            (HandleTracker.nugetAssemblyRoots request.Environment)

                                    taintTurn <- turn
                                    let evaluateStarted = Stopwatch.GetTimestamp()

                                    let exitCode, diagnostics =
                                        try
                                            withConditionalDefines claimed.Session.Value request.Defines (fun () ->
                                                if request.CheckOnly then
                                                    evaluateCheck claimed request prepared errWriter runCts.Token
                                                else
                                                    evaluate claimed request prepared outWriter errWriter runCts.Token)
                                        finally
                                            endTaintTurn ()

                                    match prepared.StderrNormalizer with
                                    | Some normalizer -> errWriter.NormalizeBuffered normalizer
                                    | None -> ()

                                    evaluateMs <- Stopwatch.GetElapsedTime(evaluateStarted).TotalMilliseconds

                                    if not request.CheckOnly then
                                        Interlocked.Increment(&executed.contents) |> ignore

                                    let materializeOutputs = capturedExit.IsNone

                                    { ExitCode = exitCode
                                      StandardOut = if materializeOutputs then outWriter.SafeText() else ""
                                      StandardError = if materializeOutputs then errWriter.SafeText() else ""
                                      Diagnostics = diagnostics
                                      TimedOut = false }
                                finally
                                    Volatile.Write(&evaluationStarted.contents, 0)
                            finally
                                claimed.UnbindExecutionContext()
                        finally
                            Ambient.clear ()
                            restoreGlobalState daemonBaselineGlobalState
                            closeHandlers ()
                    finally
                        if entered then
                            processState.Exit()
            finally
                try
                    closeHandlers ()

                    if acquiredHooks then
                        exitHookIsolation exclusiveHooks

                    if stateless then
                        if entered then
                            cleaner.ReleaseAfterRun(handleBaseline, claimed)
                        else
                            cleaner.Release claimed
                finally
                    if options.LogPath.IsSome then
                        let gateReleaseMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds - evaluateMs

                        logDetail (
                            "run-phases evalMs="
                            + evaluateMs.ToString("F3", CultureInfo.InvariantCulture)
                            + " gateReleaseMs="
                            + gateReleaseMs.ToString("F3", CultureInfo.InvariantCulture)
                        )

                    pool.SignalReplenish()

        let canceledOutcome () =
            Interlocked.Increment(&canceledBeforeExecution.contents) |> ignore

            { ExitCode = 1
              StandardOut = outWriter.SafeText()
              StandardError = errWriter.SafeText()
              Diagnostics = [||]
              TimedOut = false }

        let work () =
            let targetSpec = Prelude.specOfRequest request

            let invalidWorkingDirectory =
                String.IsNullOrWhiteSpace request.WorkingDirectory
                || not (Directory.Exists request.WorkingDirectory)

            let outcome =
                try
                    if invalidWorkingDirectory then
                        errorOutcome (
                            "fsion: working directory not found: "
                            + request.WorkingDirectory
                            + Environment.NewLine
                        )
                    elif timeoutMs = 0 && processState.IsNestedConflict(request.WorkingDirectory, request.Environment) then
                        errorOutcome (
                            "fsion: nested invocation targeting the same daemon endpoint with a different working directory or environment would deadlock; pass --no-daemon, a distinct --pipe, or --timeout"
                            + Environment.NewLine
                        )
                    else
                        match request.SessionId with
                        | None ->
                            let claimed = pool.Claim(targetSpec, disconnectToken)

                            try
                                runInSession claimed true false ignore (fun active -> removeOwnedHandlers active |> ignore)
                            with
                            | :? OperationCanceledException -> canceledOutcome ()
                            | :? InvalidWorkingDirectoryException as ex -> invalidWorkingDirectoryOutcome ex
                        | Some sessionId ->
                            if namedStore.IsGenerationLostBeforeAcquire(sessionId, request.Reset) then
                                errorOutcome (namedStore.GenerationLostMessage sessionId)
                            else
                                let acquired =
                                    if request.Reset then
                                        namedStore.AcquireReset(
                                            sessionId,
                                            remainingAcquisitionMs,
                                            disconnectToken
                                        )
                                    else
                                        namedStore.Acquire(sessionId, remainingAcquisitionMs, disconnectToken)

                                match acquired with
                                | None -> timeoutOutcome timeoutMs
                                | Some entry ->
                                    try
                                        if request.Reset then
                                            namedStore.DeleteTombstone sessionId

                                        if namedStore.IsGenerationLostAfterAcquire(sessionId, request.Reset, entry) then
                                            errorOutcome (namedStore.GenerationLostMessage sessionId)
                                        else
                                            let expectedTag = pool.ActivateSpec targetSpec

                                            match entry.Session with
                                            | Some warm when warm.Prelude <> expectedTag ->
                                                cleaner.Release warm
                                                entry.Session <- None
                                                entry.SavedHandlers <- None
                                            | _ -> ()

                                            if entry.Session.IsNone then
                                                entry.SavedHandlers <- None
                                                entry.Session <- Some(pool.Claim(targetSpec, disconnectToken))
                                                namedStore.WriteTombstone sessionId

                                            let previousSaved = entry.SavedHandlers

                                            let outcome =
                                                try
                                                    runInSession
                                                        entry.Session.Value
                                                        false
                                                        entry.SavedHandlers.IsSome
                                                        (fun () ->
                                                            match entry.SavedHandlers with
                                                            | Some saved ->
                                                                GlobalHooks.add saved
                                                                entry.SavedHandlers <- None
                                                            | None -> ())
                                                        (fun active ->
                                                            try
                                                                let saved = removeOwnedHandlers active

                                                                entry.SavedHandlers <-
                                                                    if isEmpty saved then None else Some saved
                                                            with _ ->
                                                                if entry.SavedHandlers.IsNone then
                                                                    entry.SavedHandlers <- previousSaved)
                                                with
                                                | :? OperationCanceledException -> canceledOutcome ()
                                                | :? InvalidWorkingDirectoryException as ex ->
                                                    invalidWorkingDirectoryOutcome ex

                                            entry.LastUsedMs <- Environment.TickCount64
                                            outcome
                                    finally
                                        entry.Gate.Release() |> ignore
                with
                | :? OperationCanceledException -> canceledOutcome ()
                | :? InvalidWorkingDirectoryException as ex -> invalidWorkingDirectoryOutcome ex

            match capturedExit with
            | Some (code, marker) -> exitOutcome code marker
            | None when Volatile.Read(&timeoutFired.contents) = 1 ->
                let message = timeoutMessage timeoutMs
                let appended = appendMessage outcome.StandardError message

                if outWriter.StreamingStarted then
                    unstreamedErr.Value <- message

                { outcome with
                    ExitCode = TimeoutExitCode
                    TimedOut = true
                    StandardError = appended }
            | None -> outcome

        // A streaming run already delivered its output through chunk frames. The
        // terminal frame carries only the explicit suffix written after the stream
        // (timeout/disconnect text) or the whole message for a run that never
        // streamed because it failed before evaluation.
        let finalizeOutcome (outcome: RunOutcome) =
            if streamSink.IsNone then
                outcome
            else
                outWriter.CompleteStreaming ()
                errWriter.CompleteStreaming ()

                if not outWriter.StreamingStarted then
                    outcome
                else
                    let boundary (suffix: string) (writer: RunTextWriter) =
                        if
                            suffix.Length > 0
                            && not (suffix.StartsWith(Environment.NewLine, StringComparison.Ordinal))
                            && suffix.[0] <> '\n'
                            && suffix.[0] <> '\r'
                            && writer.LastStreamedChar <> '\n'
                        then
                            Environment.NewLine + suffix
                        else
                            suffix

                    { outcome with
                        StandardOut = boundary unstreamedOut.Value outWriter
                        StandardError = boundary unstreamedErr.Value errWriter }

        let worker = runnerPool.Run work
        let canceledFirst = Task.WaitAny(worker, canceledSignal.Task) = 1

        let tainted () =
            let drift = handlerDrift.Value
            let loaded = not (isNull taintTurn) && taintTurn.LoadedUntrusted

            if (drift || loaded) && options.LogPath.IsSome then
                logDetail (
                    "run taint drift="
                    + string drift
                    + " unmanagedAssemblyLoad="
                    + string loaded
                    + " assembly="
                    + (if isNull taintTurn then "" else taintTurn.UntrustedAssembly)
                )

            drift || loaded

        if not canceledFirst then
            { Outcome = finalizeOutcome (worker.GetAwaiter().GetResult())
              Wedged = false
              Tainted = tainted ()
              CanceledBeforeExecution = Volatile.Read(&canceledBeforeExecution.contents) = 1 }
        else
            let completedInGrace =
                try
                    worker.Wait 1500
                with :? AggregateException ->
                    true

            if completedInGrace then
                { Outcome = finalizeOutcome (worker.GetAwaiter().GetResult())
                  Wedged = false
                  Tainted = tainted ()
                  CanceledBeforeExecution = Volatile.Read(&canceledBeforeExecution.contents) = 1 }
            else
                let timedOut = Volatile.Read(&timeoutFired.contents) = 1

                let message =
                    if timedOut then
                        timeoutMessage timeoutMs
                    else
                        "fsion: run cancelled after the client disconnected" + Environment.NewLine

                if Volatile.Read(&evaluationStarted.contents) = 1 then
                    // Only a run that entered evaluation can wedge a session; acquisition waits never drain a healthy daemon.
                    match capturedExit with
                    | Some (code, marker) ->
                        { Outcome = finalizeOutcome (exitOutcome code marker)
                          Wedged = true
                          Tainted = true
                          CanceledBeforeExecution = Volatile.Read(&canceledBeforeExecution.contents) = 1 }
                    | None ->
                        let baseError = errWriter.SafeText()
                        let appended = appendMessage baseError message

                        if outWriter.StreamingStarted then
                            unstreamedErr.Value <- message

                        { Outcome =
                            finalizeOutcome
                                { ExitCode = TimeoutExitCode
                                  StandardOut = outWriter.SafeText()
                                  StandardError = appended
                                  Diagnostics = [||]
                                  TimedOut = timedOut }
                          Wedged = true
                          Tainted = true
                          CanceledBeforeExecution = Volatile.Read(&canceledBeforeExecution.contents) = 1 }
                else
                    let baseError = errWriter.SafeText()
                    let appended = appendMessage baseError message

                    if outWriter.StreamingStarted then
                        unstreamedErr.Value <- message

                    { Outcome =
                        finalizeOutcome
                            { ExitCode = if timedOut then TimeoutExitCode else 1
                              StandardOut = outWriter.SafeText()
                              StandardError = appended
                              Diagnostics = [||]
                              TimedOut = timedOut }
                      Wedged = false
                      Tainted = tainted ()
                      CanceledBeforeExecution = Volatile.Read(&canceledBeforeExecution.contents) = 1 }

    member _.ClearTombstones() = namedStore.ClearEndpointTombstones ()

    member _.Metrics() : MetricsInfo =
        pool.AwaitAllPoolsWarm 30000L
        cleaner.DrainBlocking()
        sweepFinalizers ()

        let scriptAssemblyCount = scriptAssemblies () |> Array.length
        let aliveDisposedSessions = cleaner.AliveDisposedCount()

        { PoolTarget = pool.TargetPoolSize
          PoolWarm = pool.PoolCount()
          ColdClaims = pool.ColdClaims
          Executed = executed.Value
          ManagedHeapBytes = GC.GetTotalMemory true
          ScriptAssemblies = scriptAssemblyCount
          AliveDisposedSessions = aliveDisposedSessions
          NamedSessions = namedStore.Count }
