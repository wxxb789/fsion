module internal Fsiond.StreamSink

open System
open System.Buffers
open System.Collections.Concurrent
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type private PendingChunk =
    { Kind: byte
      Buffer: byte[]
      Count: int
      Allocated: int
      Signal: TaskCompletionSource<unit> option }

/// Encodes and writes stream chunks on a single background sender. The writer
/// lock only enqueues; a stalled transport can therefore never block
/// SafeText/CompleteStreaming or the timeout path.
type StreamSender
    (connection: Stream,
     writeChunk: byte -> ArraySegment<byte> -> unit,
     capacity: int,
     maxQueuedBytes: int,
     runToken: CancellationToken,
     logFailure: string -> unit,
     ?noProgressTimeoutMs: int) =
    let noProgressTimeoutMs = defaultArg noProgressTimeoutMs 10000
    let queue = new BlockingCollection<PendingChunk>(capacity)
    let utf8 = UTF8Encoding(false)
    let stdoutEncoder = utf8.GetEncoder()
    let stderrEncoder = utf8.GetEncoder()
    let stdoutGate = obj ()
    let stderrGate = obj ()
    let budgetGate = obj ()
    let queueAddTimeoutMs = 5000
    let active = ref 1
    let failed = ref 0
    let completed = ref 0
    let queuedBytes = ref 0
    let staging = new StringBuilder()
    let stageGate = obj ()
    let mutable stagingKind = 18uy
    let budgetCancellation =
        runToken.Register(fun () ->
            lock budgetGate (fun () -> Monitor.PulseAll budgetGate))

    let signalBudgetWaiters () =
        lock budgetGate (fun () -> Monitor.PulseAll budgetGate)

    let releaseQueuedBytes (allocated: int) =
        if allocated > 0 then
            lock budgetGate (fun () ->
                queuedBytes.contents <- max 0 (queuedBytes.contents - allocated)
                Monitor.PulseAll budgetGate)

    let reserveQueuedBytes (needed: int) =
        let timeoutMs = int64 queueAddTimeoutMs
        let mutable deadline = Environment.TickCount64 + timeoutMs
        let mutable lastObservedBytes = -1

        lock budgetGate (fun () ->
            let mutable granted = false
            let mutable stopped = false

            while not granted && not stopped do
                if
                    Volatile.Read(&failed.contents) <> 0
                    || Volatile.Read(&active.contents) = 0
                    || (Volatile.Read(&completed.contents) = 0 && runToken.IsCancellationRequested)
                then
                    stopped <- true
                else
                    let current = queuedBytes.contents

                    // Progress by the sender extends the budget deadline; a slow
                    // but live consumer must not be mistaken for a stalled one.
                    if lastObservedBytes >= 0 && current < lastObservedBytes then
                        deadline <- Environment.TickCount64 + timeoutMs

                    lastObservedBytes <- current

                    // A single chunk larger than the budget is allowed when the
                    // queue is empty so it cannot wait forever for a negative
                    // amount of free space.
                    if current = 0 || current + needed <= maxQueuedBytes then
                        queuedBytes.contents <- current + needed
                        granted <- true
                    else
                        let remaining = deadline - Environment.TickCount64

                        if remaining <= 0L then
                            stopped <- true
                        else
                            Monitor.Wait(budgetGate, int (min remaining 100L)) |> ignore

            granted)

    let sender =
        Task.Run(fun () ->
            for chunk in queue.GetConsumingEnumerable() do
                try
                    match chunk.Signal with
                    | Some signal -> signal.TrySetResult() |> ignore
                    | None ->
                        if Volatile.Read(&failed.contents) = 0 then
                            try
                                writeChunk
                                    chunk.Kind
                                    (ArraySegment<byte>(chunk.Buffer, 0, chunk.Count))
                            with ex ->
                                logFailure ("stream write failed: " + ex.Message)
                                Interlocked.Exchange(&failed.contents, 1) |> ignore
                                signalBudgetWaiters ()
                finally
                    if not (isNull chunk.Buffer) then
                        releaseQueuedBytes chunk.Allocated
                        ArrayPool<byte>.Shared.Return chunk.Buffer)

    let enqueue (kind: byte) (encoder: Encoder) (gate: obj) (text: string) =
        if String.IsNullOrEmpty text || Volatile.Read(&active.contents) = 0 then
            Volatile.Read(&active.contents) = 1
        else
            lock gate (fun () ->
                let mutable offset = 0
                let mutable ok = true

                while ok && offset < text.Length do
                    let take = min 16384 (text.Length - offset)
                    let chars = text.ToCharArray(offset, take)
                    let maxBytes = utf8.GetMaxByteCount(take) + 4
                    let buffer = ArrayPool<byte>.Shared.Rent maxBytes
                    let mutable count = 0
                    let mutable encoded = true

                    try
                        count <- encoder.GetBytes(chars, 0, take, buffer, 0, false)
                    with _ ->
                        logFailure "stream encoding failed"
                        encoded <- false
                        Interlocked.Exchange(&failed.contents, 1) |> ignore

                    if not encoded then
                        ArrayPool<byte>.Shared.Return buffer
                        ok <- false
                    else
                        offset <- offset + take

                        if count > 0 then
                            let chunk =
                                { Kind = kind
                                  Buffer = buffer
                                  Count = count
                                  Allocated = buffer.Length
                                  Signal = None }

                            if not (reserveQueuedBytes buffer.Length) then
                                ArrayPool<byte>.Shared.Return buffer

                                if Volatile.Read(&active.contents) <> 0 then
                                    logFailure "stream queue byte budget timed out"
                                    Interlocked.Exchange(&failed.contents, 1) |> ignore
                                    Interlocked.Exchange(&active.contents, 0) |> ignore
                                    signalBudgetWaiters ()

                                ok <- false
                            else
                                let added =
                                    try
                                        queue.TryAdd(chunk, queueAddTimeoutMs)
                                    with _ ->
                                        false

                                if added then
                                    ()
                                else
                                    releaseQueuedBytes buffer.Length
                                    logFailure "stream queue capacity reached"
                                    ArrayPool<byte>.Shared.Return buffer
                                    Interlocked.Exchange(&failed.contents, 1) |> ignore
                                    Interlocked.Exchange(&active.contents, 0) |> ignore
                                    signalBudgetWaiters ()
                                    ok <- false
                        else
                            ArrayPool<byte>.Shared.Return buffer

                ok && Volatile.Read(&failed.contents) = 0)

    let flushStaging () =
        if staging.Length = 0 then
            true
        else
            let text = staging.ToString()
            staging.Clear() |> ignore

            if stagingKind = 18uy then
                enqueue stagingKind stdoutEncoder stdoutGate text
            else
                enqueue stagingKind stderrEncoder stderrGate text

    let flushEncoder (kind: byte) (encoder: Encoder) (gate: obj) =
        lock gate (fun () ->
            let buffer = ArrayPool<byte>.Shared.Rent 8
            let mutable count = 0
            let mutable encoded = true

            try
                count <- encoder.GetBytes(Array.empty<char>, 0, 0, buffer, 0, true)
            with _ ->
                logFailure "stream flush encoding failed"
                encoded <- false
                Interlocked.Exchange(&failed.contents, 1) |> ignore
                signalBudgetWaiters ()

            if not encoded then
                ArrayPool<byte>.Shared.Return buffer
            elif count > 0 then
                let chunk =
                    { Kind = kind
                      Buffer = buffer
                      Count = count
                      Allocated = buffer.Length
                      Signal = None }

                if not (reserveQueuedBytes buffer.Length) then
                    ArrayPool<byte>.Shared.Return buffer
                    logFailure "stream flush byte budget timed out"
                    Interlocked.Exchange(&failed.contents, 1) |> ignore
                    signalBudgetWaiters ()
                else
                    let added =
                        try
                            queue.TryAdd(chunk, queueAddTimeoutMs)
                        with _ ->
                            false

                    if added then
                        ()
                    else
                        releaseQueuedBytes buffer.Length
                        logFailure "stream flush queue capacity reached"
                        ArrayPool<byte>.Shared.Return buffer
                        Interlocked.Exchange(&failed.contents, 1) |> ignore
                        signalBudgetWaiters ()
            else
                ArrayPool<byte>.Shared.Return buffer)

    /// Enqueue body text. Returns false after a transport/backpressure failure.
    member _.Submit(kind: byte, text: string) =
        if String.IsNullOrEmpty text then
            Volatile.Read(&active.contents) = 1
        else
            lock stageGate (fun () ->
                let mutable ok = true

                if staging.Length > 0 && stagingKind <> kind then
                    ok <- flushStaging ()

                if ok then
                    stagingKind <- kind
                    let newline = text.LastIndexOf '\n'

                    if newline >= 0 then
                        staging.Append(text.Substring(0, newline + 1)) |> ignore
                        ok <- flushStaging ()

                        if ok && newline + 1 < text.Length then
                            staging.Append(text.Substring(newline + 1)) |> ignore
                    else
                        staging.Append text |> ignore

                    if ok && staging.Length >= 16384 then
                        ok <- flushStaging ()

                ok)

    /// Push staged partial lines through the queue and wait for everything
    /// enqueued before the barrier to reach the transport. Bounded so a stalled
    /// client cannot hold the caller forever.
    member _.Flush() =
        if Volatile.Read(&active.contents) = 0 || Volatile.Read(&completed.contents) <> 0 then
            false
        else
            let staged = lock stageGate (fun () -> flushStaging ())

            if not staged || Volatile.Read(&failed.contents) <> 0 then
                false
            elif Volatile.Read(&queuedBytes.contents) = 0 then
                true
            else
                let signal =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let barrier =
                    { Kind = 0uy
                      Buffer = null
                      Count = 0
                      Allocated = 0
                      Signal = Some signal }

                let queued =
                    try
                        queue.TryAdd(barrier, queueAddTimeoutMs)
                    with _ ->
                        false

                if not queued then
                    false
                else
                    let deadline = Environment.TickCount64 + 5000L
                    let mutable finished = false

                    while not finished && Environment.TickCount64 < deadline do
                        try
                            finished <- signal.Task.Wait 100
                        with _ ->
                            ()

                    finished && Volatile.Read(&failed.contents) = 0

    /// Stop the sender on every non-terminal exit path. Idempotent with Complete.
    member _.Abort() =
        if Interlocked.Exchange(&completed.contents, 1) = 0 then
            Interlocked.Exchange(&active.contents, 0) |> ignore
            signalBudgetWaiters ()

            try
                queue.CompleteAdding()
            with _ ->
                ()

            let drained =
                try
                    sender.Wait 2000
                with _ ->
                    false

            if not drained then
                try
                    connection.Dispose()
                with _ ->
                    ()

            try budgetCancellation.Dispose()
            with _ -> ()

    /// Flush the persistent encoders, drain queued chunks, then run the terminal
    /// frame. Draining aborts only after queued bytes stop changing for the
    /// no-progress window; a stalled client is disconnected.
    member _.Complete(writeTerminal: unit -> unit) =
        if Interlocked.Exchange(&completed.contents, 1) <> 0 then
            false
        else
            // Flush the encoders before closing the queue: a split surrogate
            // pair only becomes a replacement here when no low surrogate follows.
            lock stageGate (fun () -> flushStaging () |> ignore)
            flushEncoder 18uy stdoutEncoder stdoutGate
            flushEncoder 19uy stderrEncoder stderrGate
            Interlocked.Exchange(&active.contents, 0) |> ignore
            signalBudgetWaiters ()
            queue.CompleteAdding()

            let pollMs = max 1 (min 100 noProgressTimeoutMs)
            let mutable lastBytes = Volatile.Read(&queuedBytes.contents)
            let mutable lastProgress = Environment.TickCount64
            let mutable drained = false
            let mutable aborted = false

            while not drained && not aborted do
                try
                    drained <- sender.Wait pollMs
                with _ ->
                    aborted <- true

                if not drained && not aborted then
                    if Volatile.Read(&failed.contents) <> 0 then
                        aborted <- true
                    else
                        let current = Volatile.Read(&queuedBytes.contents)

                        if current <> lastBytes then
                            lastBytes <- current
                            lastProgress <- Environment.TickCount64
                        elif Environment.TickCount64 - lastProgress >= int64 noProgressTimeoutMs then
                            aborted <- true

            try budgetCancellation.Dispose()
            with _ -> ()

            if not drained || aborted || Volatile.Read(&failed.contents) <> 0 then
                try
                    connection.Dispose()
                with _ ->
                    ()

                false
            else
                try
                    let terminal = Task.Run(Action writeTerminal)

                    if terminal.Wait 5000 then
                        true
                    else
                        try
                            connection.Dispose()
                        with _ ->
                            ()

                        false
                with _ ->
                    try
                        connection.Dispose()
                    with _ ->
                        ()

                    false
