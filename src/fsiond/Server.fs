module Fsiond.Server

open System
open System.Buffers
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Fsion.Ipc
open Fsion.Protocol
open Fsiond.Prelude
open Fsiond.SessionHost
open Fsiond.SessionPool
open Fsiond.StreamSink

[<NoComparison>]
type Options =
    { Endpoint: Endpoint
      IdleTtlMinutes: float
      SessionTtlMinutes: float
      TrimIdleMinutes: float
      Oneshot: bool
      PoolSize: int
      WarmPolicy: WarmPoolPolicy
      LogPath: string option
      Prelude: Prelude.Spec }
type [<NoEquality; NoComparison>] private Hooks =
    { EnsureWarm: Prelude.Spec -> unit
      Execute:
          ExecuteRequest ->
          CancellationToken ->
          (CancellationToken -> TextReader) ->
          RunStreamSink option ->
          ExecutionReport
      Status: unit -> StatusInfo
      Metrics: unit -> MetricsInfo
      Retire: unit -> unit
      Respawn: unit -> unit
      ClearTombstones: unit -> unit
      Stop: unit -> unit }

// Pull-on-read Stream backed by IPC StdinReadRequest / StdinChunk frames.
// Reads zero bytes from the connection until a script actually calls Console.In / stdin.
type internal PullStdinStream
    (
        connection: Stream,
        sendGate: obj,
        runToken: CancellationToken,
        readChunk: CancellationToken -> (byte[] * bool) option
    ) =
    inherit Stream()

    let bomPrefix = [| 0xEFuy; 0xBBuy; 0xBFuy |]
    let stateGate = obj ()
    let detachCts = CancellationTokenSource.CreateLinkedTokenSource(runToken)
    let mutable eof = false
    let mutable bomChecked = false
    let mutable prefixCount = 0
    let mutable prefixOffset = 0
    let mutable endAfterPending = false
    let mutable pending: byte[] = Array.empty
    let mutable pendingOffset = 0
    let mutable detached = false

    let isDetached () = lock stateGate (fun () -> detached)

    let pullChunk () =
        let sent =
            if isDetached () then
                false
            else
                try
                    lock sendGate (fun () ->
                        if isDetached () then
                            false
                        else
                            sendResponse connection (StdinReadRequest(64 * 1024))
                            true)
                with _ ->
                    eof <- true
                    false

        if not sent then
            eof <- true

        if not eof && not (isDetached ()) then
            let chunk =
                try
                    readChunk detachCts.Token
                with _ ->
                    None

            match chunk with
            | None -> eof <- true
            | Some (data, isEof) ->
                if isDetached () || data.Length = 0 then
                    eof <- true
                else
                    pending <- data
                    pendingOffset <- 0
                    endAfterPending <- isEof

    member _.Detach() =
        let cancel =
            lock stateGate (fun () ->
                if detached then
                    false
                else
                    detached <- true
                    true)

        if cancel then
            try detachCts.Cancel ()
            with _ -> ()

    override _.Dispose(disposing) =
        if disposing then
            try detachCts.Cancel ()
            with _ -> ()

            detachCts.Dispose ()

        base.Dispose(disposing)

    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())
    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

    override _.Read(buffer: byte[], offset: int, count: int) : int =
        if count <= 0 then
            0
        else
            let mutable written = 0

            while written = 0 && (not eof || prefixOffset < prefixCount || pendingOffset < pending.Length) do
                if not bomChecked then
                    while not bomChecked && prefixCount < 3 do
                        if pendingOffset >= pending.Length then
                            if endAfterPending || eof then
                                bomChecked <- true
                            else
                                pullChunk ()

                                if eof then
                                    bomChecked <- true

                        if not bomChecked && pendingOffset < pending.Length then
                            let current = pending.[pendingOffset]

                            if current = bomPrefix.[prefixCount] then
                                prefixCount <- prefixCount + 1
                                pendingOffset <- pendingOffset + 1

                                if prefixCount = 3 then
                                    bomChecked <- true
                                    prefixCount <- 0
                            else
                                bomChecked <- true

                if written = 0 && prefixOffset < prefixCount then
                    let toCopy = min count (prefixCount - prefixOffset)
                    Buffer.BlockCopy(bomPrefix, prefixOffset, buffer, offset, toCopy)
                    prefixOffset <- prefixOffset + toCopy
                    written <- toCopy

                    if prefixOffset >= prefixCount then
                        prefixCount <- 0
                        prefixOffset <- 0

                if written = 0 && bomChecked && pendingOffset < pending.Length then
                    let toCopy = min count (pending.Length - pendingOffset)
                    Buffer.BlockCopy(pending, pendingOffset, buffer, offset, toCopy)
                    pendingOffset <- pendingOffset + toCopy
                    written <- toCopy

                if written = 0 then
                    if (endAfterPending || eof) && pendingOffset >= pending.Length then
                        eof <- true
                    elif pendingOffset >= pending.Length then
                        pullChunk ()

            written

// stdin-free runs never construct the pull stream, its StreamReader, or the chunk
// channel; the first read on this wrapper does.
type internal LazyPullReader(factory: unit -> TextReader) =
    inherit TextReader()

    let mutable inner: TextReader = null

    member private this.Inner =
        if isNull inner then
            inner <- factory ()

        inner

    override this.Peek() = this.Inner.Peek()
    override this.Read() = this.Inner.Read()
    override this.Read(buffer: char[], index: int, count: int) = this.Inner.Read(buffer, index, count)
    override this.ReadLine() = this.Inner.ReadLine()
    override this.ReadToEnd() = this.Inner.ReadToEnd()

let private handleConnection
    (options: Options)
    (hooks: Hooks)
    (shutdown: CancellationToken)
    (stream: Stream)
    =
    let connection = stream
    // One reader owns framing for the whole connection, so no blocked helper
    // can steal the next Execute frame, and EOF/disconnect is always observed.
    let requests = new System.Collections.Concurrent.BlockingCollection<(int * Request) option>(16)
    let stdinLock = obj ()
    let faultLock = obj ()
    let sendGate = obj ()
    let mutable activeDisconnect: CancellationTokenSource option = None
    let mutable stdinTarget: System.Collections.Concurrent.BlockingCollection<(byte[] * bool) option> option = None
    let mutable activePullStream: PullStdinStream option = None
    let mutable connectionClosed = false
    let mutable readerFault: string option = None
    let mutable served = 0

    // Detach the current Execute's stdin channel, pull stream, and disconnect token.
    // Late StdinChunk frames hit a completed channel and are discarded; a leaked
    // background thread cannot inject a StdinReadRequest onto a reused connection.
    let clearExecuteState () =
        let disconnect, target, pullStream =
            lock stdinLock (fun () ->
                let currentDisconnect = activeDisconnect
                let currentTarget = stdinTarget
                let currentPull = activePullStream
                activeDisconnect <- None
                stdinTarget <- None
                activePullStream <- None
                currentDisconnect, currentTarget, currentPull)

        match pullStream with
        | Some stream -> stream.Detach ()
        | None -> ()

        match disconnect with
        | Some cts -> try cts.Cancel () with _ -> ()
        | None -> ()

        match target with
        | Some chunks -> try chunks.CompleteAdding () with _ -> ()
        | None -> ()

    let readerTask =
        Task.Run(fun () ->
            try
                try
                    let rec loop () =
                        match tryReceiveFramePooled connection with
                        | None -> ()
                        | Some frame ->
                            try
                                let reqVer, req =
                                    parseRequestWithVersionSegment(
                                        ArraySegment<byte>(frame.Buffer, 0, frame.Length)
                                    )

                                match req with
                                | StdinChunk (data, isEof) ->
                                    let target = lock stdinLock (fun () -> stdinTarget)

                                    (match target with
                                     | Some chunks ->
                                         try
                                             chunks.Add(Some(data, isEof))
                                         with _ ->
                                             ()
                                     | None -> ())
                                | request -> requests.Add(Some(reqVer, request))
                            finally
                                ArrayPool<byte>.Shared.Return frame.Buffer

                            loop ()

                    loop ()
                with ex ->
                    lock faultLock (fun () -> readerFault <- Some(ex.ToString()))
            finally
                lock stdinLock (fun () -> connectionClosed <- true)
                clearExecuteState ()
                try requests.CompleteAdding () with _ -> ())

    let execute (request: ExecuteRequest) : bool =
        use disconnects = new CancellationTokenSource()
        let mutable stdinChannel: System.Collections.Concurrent.BlockingCollection<(byte[] * bool) option> option =
            None

        let alreadyClosed =
            lock stdinLock (fun () ->
                if connectionClosed then
                    true
                else
                    activeDisconnect <- Some disconnects
                    stdinTarget <- None
                    activePullStream <- None
                    false)

        if alreadyClosed then disconnects.Cancel ()

        let streamSink =
            if not request.StreamOutput then
                None
            else
                let writeChunk (kind: byte) (segment: ArraySegment<byte>) =
                    lock sendGate (fun () ->
                        if kind = 18uy then
                            sendStdoutChunk connection segment
                        else
                            sendStderrChunk connection segment)

                let sender =
                    new StreamSender(
                        connection,
                        writeChunk,
                        65536,
                        32 * 1024 * 1024,
                        disconnects.Token,
                        fun message -> Log.error options.LogPath message
                    )

                Some
                    { WriteStdout = fun text -> sender.Submit(18uy, text)
                      WriteStderr = fun text -> sender.Submit(19uy, text)
                      Flush = fun () -> sender.Flush()
                      Abort = fun () -> sender.Abort()
                      Complete = fun writeTerminal -> sender.Complete writeTerminal }

        let createStdinReader (runToken: CancellationToken) : TextReader =
            if request.Mode = "stdin" then
                TextReader.Null
            else
                new LazyPullReader(fun () ->
                    match streamSink with
                    | Some sink -> sink.Flush() |> ignore
                    | None -> ()

                    let channel =
                        new System.Collections.Concurrent.BlockingCollection<(byte[] * bool) option>()

                    stdinChannel <- Some channel

                    let pullStream =
                        new PullStdinStream(
                            connection,
                            sendGate,
                            runToken,
                            fun token ->
                                try
                                    channel.Take token
                                with _ ->
                                    None
                        )

                    let stillActive =
                        lock stdinLock (fun () ->
                            match activeDisconnect with
                            | Some current ->
                                if Object.ReferenceEquals(current, disconnects) && stdinTarget.IsNone then
                                    stdinTarget <- Some channel
                                    activePullStream <- Some pullStream
                                    true
                                else
                                    false
                            | _ -> false)

                    if not stillActive then
                        pullStream.Detach ()
                        try
                            channel.CompleteAdding ()
                        with _ ->
                            ()

                    new StreamReader(
                        pullStream,
                        UTF8Encoding(false),
                        detectEncodingFromByteOrderMarks = false,
                        bufferSize = 4096
                    ) :> TextReader)
                :> TextReader

        try
            let started = Stopwatch.GetTimestamp()
            let report = hooks.Execute request disconnects.Token createStdinReader streamSink
            if report.CanceledBeforeExecution then
                true
            else
                let daemonMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds

                let logExecuted () =
                    Log.info
                        options.LogPath
                        ("executed exit="
                         + string report.Outcome.ExitCode
                         + " timedOut="
                         + string report.Outcome.TimedOut
                         + " wedged="
                         + string report.Wedged
                         + " tainted="
                         + string report.Tainted
                         + (if options.Oneshot then " totalExecuted=" + string (hooks.Status().Executed) else "")
                         + " daemonMs="
                         + daemonMs.ToString("F3", CultureInfo.InvariantCulture)
                         + " elapsedMs="
                         + string (int daemonMs))

                let retiring = report.Wedged || report.Tainted

                if retiring then
                    hooks.Retire ()
                    hooks.Respawn ()

                clearExecuteState ()

                let sendExecuted () =
                    lock sendGate (fun () ->
                        sendResponse
                            connection
                            (Executed
                                { ExitCode = report.Outcome.ExitCode
                                  StandardOut = report.Outcome.StandardOut
                                  StandardError = report.Outcome.StandardError
                                  Diagnostics = report.Outcome.Diagnostics
                                  TimedOut = report.Outcome.TimedOut }))

                match streamSink with
                | Some sink -> sink.Complete sendExecuted |> ignore
                | None -> sendExecuted ()

                logExecuted ()

                if options.Oneshot && not retiring then
                    hooks.Stop ()

                retiring || options.Oneshot
        finally
            clearExecuteState ()

            match streamSink with
            | Some sink -> sink.Abort()
            | None -> ()

            match stdinChannel with
            | Some channel ->
                try
                    channel.Dispose ()
                with _ ->
                    ()
            | None -> ()

    let mutable running = true

    // Retirement/stop cancels `shutdown`; an idle keep-alive sibling then leaves the
    // request loop and closes cleanly instead of holding the 60s drain open or
    // admitting a follow-up Execute on the wedged generation.
    let tryTakeRequest () =
        try
            if shutdown.IsCancellationRequested then
                None
            else
                requests.Take shutdown
        with
        | :? OperationCanceledException -> None
        | :? InvalidOperationException -> None

    try
        while running do
            let next = tryTakeRequest ()

            match next with
            | None ->
                let fault = lock faultLock (fun () -> readerFault)

                (match fault with
                 | Some message ->
                     try
                         lock sendGate (fun () -> sendResponseWithVersion ProtocolVersion connection (Failure message))
                     with _ ->
                         ()
                 | None -> ())

                running <- false
            | Some _ when shutdown.IsCancellationRequested ->
                running <- false
            | Some(requestVersion, request) ->
                try
                    served <- served + 1

                    match request with
                    | Execute executeRequest ->
                        if execute executeRequest then
                            running <- false
                    | Ping (preludePath, noPrelude, workingDirectory, environment) ->
                        let spec =
                            if noPrelude then
                                Prelude.Spec.Bare
                            elif preludePath.IsSome then
                                Prelude.specOfOptions preludePath false
                            else
                                match Fsion.PreludeConfig.userPreludePathForEnvironment workingDirectory environment with
                                | Some path -> Prelude.Spec.File(Path.GetFullPath path)
                                | None -> Prelude.Spec.Builtin

                        hooks.EnsureWarm spec

                        lock sendGate (fun () -> sendResponse connection Pong)
                    | GetStatus ->
                        let status = hooks.Status ()
                        lock sendGate (fun () -> sendResponseWithVersion requestVersion connection (Status status))
                    | GetMetrics ->
                        let metrics = hooks.Metrics ()
                        lock sendGate (fun () -> sendResponse connection (Metrics metrics))
                    | Shutdown ->
                        lock sendGate (fun () -> sendResponseWithVersion requestVersion connection ShuttingDown)
                        hooks.ClearTombstones ()
                        hooks.Stop ()
                        running <- false
                    | StdinChunk _ -> ()
                with ex ->
                    Log.error options.LogPath ("connection error: " + ex.ToString())

                    try
                        lock sendGate (fun () -> sendResponseWithVersion requestVersion connection (Failure(ex.ToString())))
                    with _ ->
                        ()

                    running <- false
    finally
        try connection.Dispose () with _ -> ()
        try requests.CompleteAdding () with _ -> ()
        let drained = try readerTask.Wait 2000 with _ -> false
        if drained then
            try requests.Dispose () with _ -> ()

        if served > 0 then
            Log.info options.LogPath ("connection served " + string served + " request(s)")

let run (options: Options) (startListener: unit -> IListener) (releaseOwnership: unit -> unit) : int =
    let generationId = Guid.NewGuid().ToString("N")
    let session =
        new SessionHost(
            { EndpointName = options.Endpoint.Name
              GenerationId = generationId
              PoolSize = options.PoolSize
              WarmPolicy = options.WarmPolicy
              SessionTtlMinutes = options.SessionTtlMinutes
              TrimIdleMinutes = options.TrimIdleMinutes
              Oneshot = options.Oneshot
              LogPath = options.LogPath
              Prelude = options.Prelude }
        )

    // Bind the endpoint only after SessionHost is initialized so clients cannot
    // connect to a pre-created pipe instance while acceptLoop has not started yet.
    use listener = startListener ()

    let startedAt = DateTime.UtcNow
    let mutable lastActivityTicks = DateTime.UtcNow.Ticks
    let mutable activeRequests = 0
    let mutable retired = 0
    let mutable stopped = 0
    let idleTtlMs = ttlMilliseconds options.IdleTtlMinutes

    let stopToken = new CancellationTokenSource()

    let touchActivity () =
        Volatile.Write(&lastActivityTicks, DateTime.UtcNow.Ticks)

    let stop () =
        if Interlocked.Exchange(&stopped, 1) = 0 then
            stopToken.Cancel()

            try
                listener.Stop ()
            with _ ->
                ()

            releaseOwnership ()

    // Non-collateral wedged drain: stop accepting new connections and release endpoint ownership
    // immediately so the replacement generation serves new callers at once, but let all other
    // healthy in-flight requests finish before terminating the retiring process (bounded by a
    // generous 60s drain ceiling so a wedged evaluation still cannot leak forever).
    let scheduleSelfTermination () =
        if Interlocked.Exchange(&retired, 1) = 0 then
            Task.Factory.StartNew(
                (fun () ->
                    let drainDeadline = Environment.TickCount64 + 60000L
                    while Volatile.Read(&activeRequests) > 0
                          && Environment.TickCount64 < drainDeadline do
                        Thread.Sleep 50
                    Thread.Sleep 250
                    try
                        Process.GetCurrentProcess().Kill()
                    with _ ->
                        ()),
                TaskCreationOptions.LongRunning
            )
            |> ignore

    let mutable respawned = 0
    let retire () =
        // Publish retired=1 BEFORE stop() unblocks acceptLoop so main thread always observes the 60s drain window.
        scheduleSelfTermination ()
        stop ()
        session.AbortWedgedWaiters ()
    let respawn () =
        if not options.Oneshot && Interlocked.Exchange(&respawned, 1) = 0 then
            match Environment.ProcessPath with
            | null -> Log.error options.LogPath "cannot spawn a replacement: Environment.ProcessPath is null"
            | daemonPath ->
                let arguments =
                    [ "--endpoint"; options.Endpoint.Name
                      "--idle-ttl"; options.IdleTtlMinutes.ToString(CultureInfo.InvariantCulture)
                      "--session-ttl"; options.SessionTtlMinutes.ToString(CultureInfo.InvariantCulture)
                      "--pool-size"; string options.PoolSize ]
                    @ (match session.DesiredSpec with
                       | Prelude.Spec.Bare -> [ "--no-prelude" ]
                       | Prelude.Spec.Builtin -> [ "--builtin-prelude" ]
                       | Prelude.Spec.File path -> [ "--prelude"; path ])
                    @ (match options.LogPath with
                       | Some path -> [ "--log"; path ]
                       | None -> [])

                try
                    spawnDetachedWithEnvironment daemonPath arguments (session.RespawnEnvironment())
                    Log.info options.LogPath "spawned a replacement fsiond generation"
                with ex ->
                    Log.error options.LogPath ("replacement spawn failed: " + ex.Message)

    let hooks =
        { EnsureWarm =
            fun spec ->
                session.EnsureWarm spec
                touchActivity ()
          Execute =
            fun request disconnectToken createStdinReader streamSink ->
                let report =
                    session.Execute(request, disconnectToken, createStdinReader, ?streamSink = streamSink)

                touchActivity ()
                report
          Status =
            fun () ->
                let lastTicks = Volatile.Read(&lastActivityTicks)
                { Pid = Environment.ProcessId
                  Endpoint = options.Endpoint.Name
                  UptimeMs = int64 (DateTime.UtcNow - startedAt).TotalMilliseconds
                  IdleMs = int64 (DateTime.UtcNow - DateTime(lastTicks, DateTimeKind.Utc)).TotalMilliseconds
                  Executed = session.ExecutedCount
                  Warm = session.IsWarm
                  ProtocolVersion = ProtocolVersion
                  TargetFramework = targetFrameworkMoniker
                  BuildFingerprint = buildFingerprint
                  PoolSize = options.PoolSize
                  IdleTtlMinutes = options.IdleTtlMinutes
                  SessionTtlMinutes = options.SessionTtlMinutes
                  GenerationId = generationId
                  WarmTarget = session.WarmTarget
                  WarmMax = session.WarmMax }
          Metrics = fun () -> session.Metrics ()
          Retire = retire
          Respawn = respawn
          ClearTombstones = session.ClearTombstones
          Stop = stop }

    let acceptLoop =
        Task.Factory.StartNew(
            (fun () ->
                while Volatile.Read(&stopped) = 0 do
                    try
                        let stream = listener.Accept().GetAwaiter().GetResult()
                        if Volatile.Read(&stopped) <> 0 then
                            try
                                stream.Dispose()
                            with _ ->
                                ()
                        else
                            Interlocked.Increment(&activeRequests) |> ignore
                            Task.Run(fun () ->
                                try
                                    handleConnection options hooks stopToken.Token stream
                                finally
                                    Interlocked.Decrement(&activeRequests) |> ignore)
                            |> ignore
                    with
                    | :? OperationCanceledException -> ()
                    | :? ObjectDisposedException -> ()
                    | ex ->
                        Log.error options.LogPath ("accept loop error: " + ex.Message)
                        Thread.Sleep 50),
            TaskCreationOptions.LongRunning
        )

    let watchdog =
        Task.Run(fun () ->
            while Volatile.Read(&stopped) = 0 do
                stopToken.Token.WaitHandle.WaitOne 250 |> ignore
                let lastTicks = Volatile.Read(&lastActivityTicks)
                let idleMs = (DateTime.UtcNow - DateTime(lastTicks, DateTimeKind.Utc)).TotalMilliseconds
                let uptimeMs = (DateTime.UtcNow - startedAt).TotalMilliseconds
                if options.Oneshot && Volatile.Read(&activeRequests) = 0 && uptimeMs > 60000.0 then
                    stop ()
                elif
                    not options.Oneshot
                    && Volatile.Read(&activeRequests) = 0
                    && idleMs >= float idleTtlMs
                then
                    Log.info options.LogPath ("idle ttl reached after " + string (int idleMs) + " ms")
                    stop ())

    Log.info options.LogPath ("listening on " + endpointDisplay options.Endpoint)
    acceptLoop.Wait ()
    let drainSeconds = if Volatile.Read(&retired) = 1 then 60.0 else 3.0
    let drainDeadline = DateTime.UtcNow.AddSeconds drainSeconds
    while Volatile.Read(&activeRequests) > 0 && DateTime.UtcNow < drainDeadline do
        Thread.Sleep 50
    watchdog.Wait 1000 |> ignore
    // Guarantee listener teardown runs before ownership release on every exit path.
    stop ()
    0
