module internal Fsiond.ProcessStateGate

open System
open System.Collections.Generic
open System.IO
open System.Threading
open Fsion.Protocol

let private environmentComparer =
    if OperatingSystem.IsWindows() then
        StringComparer.OrdinalIgnoreCase
    else
        StringComparer.Ordinal

let private environmentMap (snapshot: (string * string)[]) =
    let variables = Dictionary<string, string>(snapshot.Length, environmentComparer)

    for key, value in snapshot do
        variables.[key] <- value

    variables

let private readProcessEnvironment () =
    let snapshot = Environment.GetEnvironmentVariables()
    let variables = Dictionary<string, string>(snapshot.Count, environmentComparer)

    for entry in snapshot do
        let pair = unbox<System.Collections.DictionaryEntry> entry
        let key = unbox<string> pair.Key

        if key.Length > 0 && key.IndexOf '=' < 0 then
            variables.[key] <- unbox<string> pair.Value

    variables

let private applyEnvironment (current: Dictionary<string, string>) (desired: Dictionary<string, string>) =
    for key in current.Keys do
        if not (desired.ContainsKey key) then
            Environment.SetEnvironmentVariable(key, null, EnvironmentVariableTarget.Process)

    for KeyValue(key, value) in desired do
        match current.TryGetValue key with
        | true, existing when String.Equals(existing, value, StringComparison.Ordinal) -> ()
        | _ -> Environment.SetEnvironmentVariable(key, value, EnvironmentVariableTarget.Process)

type private GateWaiter(directory: string, environment: (string * string)[], isFilePrelude: bool) =
    member _.Directory = directory
    member _.Environment = environment
    member _.IsFilePrelude = isFilePrelude
    member val Cancelled = false with get, set

type internal InvalidWorkingDirectoryException(directory: string, inner: exn) =
    inherit IOException("working directory is not accessible: " + directory, inner)
    member _.Directory = directory

type ProcessStateGate(endpointName: string) =
    let sync = obj ()
    let daemonDirectory = Directory.GetCurrentDirectory()
    let daemonBaseline = readProcessEnvironment ()
    let mutable activeRuns = 0
    let mutable activeFilePreludes = 0
    let mutable lastExit = Environment.TickCount64
    let mutable currentDirectory = daemonDirectory
    let mutable currentEnvironment = daemonBaseline
    let mutable activeRunSequence = 0L
    let mutable wedged = false
    let waiters = LinkedList<GateWaiter>()

    let isInternalTrackingKey (key: string) =
        environmentComparer.Equals(key, ParentEndpointEnvironmentVariable)
        || environmentComparer.Equals(key, ParentRunIdEnvironmentVariable)

    let matchesEnvironment (environment: (string * string)[]) =
        let mutable userCount = 0
        let mutable allMatch = true

        for key, value in environment do
            if not (isInternalTrackingKey key) then
                userCount <- userCount + 1

                if allMatch then
                    match currentEnvironment.TryGetValue key with
                    | true, existing when String.Equals(existing, value, StringComparison.Ordinal) -> ()
                    | _ -> allMatch <- false

        allMatch && userCount = currentEnvironment.Count

    let restoreDaemonBaselineLocked () =
        if not (String.Equals(Directory.GetCurrentDirectory(), daemonDirectory, StringComparison.Ordinal)) then
            Directory.SetCurrentDirectory daemonDirectory

        currentDirectory <- daemonDirectory
        applyEnvironment (readProcessEnvironment ()) daemonBaseline
        currentEnvironment <- daemonBaseline

    let applyRunEnvironment (directory: string) (environment: (string * string)[]) =
        if not (String.Equals(Directory.GetCurrentDirectory(), directory, StringComparison.Ordinal)) then
            try
                Directory.SetCurrentDirectory directory
            with ex ->
                match ex with
                | :? IOException
                | :? UnauthorizedAccessException
                | :? ArgumentException
                | :? NotSupportedException ->
                    raise (InvalidWorkingDirectoryException(directory, ex))
                | _ -> reraise ()

        currentDirectory <- directory

        if not (matchesEnvironment environment) then
            let filtered = environment |> Array.filter (fun (k, _) -> not (isInternalTrackingKey k))
            currentEnvironment <- environmentMap filtered

        // Script code can mutate process variables without updating the cached request map.
        applyEnvironment (readProcessEnvironment ()) currentEnvironment
        // Expose parent endpoint and run-id metadata so nested child `fsion` invocations targeting
        // the same daemon with a conflicting epoch can be detected instead of deadlocking forever.
        let runId = string (Interlocked.Increment(&activeRunSequence))
        Environment.SetEnvironmentVariable(ParentEndpointEnvironmentVariable, endpointName, EnvironmentVariableTarget.Process)
        Environment.SetEnvironmentVariable(ParentRunIdEnvironmentVariable, runId, EnvironmentVariableTarget.Process)

    let isHeadCompatible (waiter: GateWaiter) =
        if waiter.IsFilePrelude then
            activeRuns = 0 && activeFilePreludes = 0
        else
            activeFilePreludes = 0
            && (activeRuns = 0 || (currentDirectory = waiter.Directory && matchesEnvironment waiter.Environment))

    let hasConflictingWaiterAhead (node: LinkedListNode<GateWaiter>) =
        let mutable cur = waiters.First
        let mutable conflict = false

        while not conflict && not (isNull cur) && not (Object.ReferenceEquals(cur, node)) do
            let ahead = cur.Value

            if ahead.IsFilePrelude then
                // Only a non-file-prelude run that shares the already-active epoch may bypass a
                // queued file prelude (avoiding deadlock when a same-epoch run releases the active run).
                if
                    node.Value.IsFilePrelude
                    || activeRuns = 0
                    || currentDirectory <> node.Value.Directory
                    || not (matchesEnvironment node.Value.Environment)
                then
                    conflict <- true
            else
                conflict <- true

            cur <- cur.Next

        conflict

    let enterCore
        (directory: string)
        (environment: (string * string)[])
        (hasTimeout: bool)
        (remainingMs: int)
        (disconnectToken: CancellationToken)
        (onQueued: unit -> unit)
        : bool =
        let waiter = GateWaiter(directory, environment, false)

        let deadline =
            if hasTimeout then
                Environment.TickCount64 + int64 (max 0 remainingMs)
            else
                Int64.MaxValue

        use _cancelReg =
            disconnectToken.Register(fun () ->
                lock sync (fun () ->
                    waiter.Cancelled <- true
                    Monitor.PulseAll sync))

        lock sync (fun () ->
            let node = waiters.AddLast waiter
            onQueued ()

            try
                let mutable timedOut = false

                while not timedOut
                      && not wedged
                      && not waiter.Cancelled
                      && not disconnectToken.IsCancellationRequested
                      && (hasConflictingWaiterAhead node || not (isHeadCompatible waiter)) do
                    if hasTimeout then
                        let remaining = deadline - Environment.TickCount64

                        if remaining <= 0L then
                            timedOut <- true
                        else
                            Monitor.Wait(sync, int (min (int64 Int32.MaxValue) remaining)) |> ignore
                    else
                        Monitor.Wait sync |> ignore

                if wedged then
                    raise (OperationCanceledException())
                elif waiter.Cancelled || disconnectToken.IsCancellationRequested then
                    raise (OperationCanceledException disconnectToken)
                elif timedOut then
                    false
                else
                    waiters.Remove node

                    if activeRuns = 0 then
                        applyRunEnvironment directory environment

                    activeRuns <- activeRuns + 1
                    Monitor.PulseAll sync
                    true
            with _ ->
                if not (isNull node.List) then
                    waiters.Remove node

                Monitor.PulseAll sync
                reraise ()
            |> fun entered ->
                if not entered && not (isNull node.List) then
                    waiters.Remove node
                    Monitor.PulseAll sync

                entered)

    let enterFilePreludeBlockingCore (onQueued: unit -> unit) =
        let waiter = GateWaiter(daemonDirectory, [||], true)

        lock sync (fun () ->
            let node = waiters.AddLast waiter
            onQueued ()

            try
                while not wedged && (hasConflictingWaiterAhead node || activeRuns > 0 || activeFilePreludes > 0) do
                    Monitor.Wait sync |> ignore

                if wedged then
                    raise (OperationCanceledException())

                waiters.Remove node
                restoreDaemonBaselineLocked ()
                activeFilePreludes <- 1
            with _ ->
                if not (isNull node.List) then
                    waiters.Remove node

                Monitor.PulseAll sync
                reraise ())

    member _.Enter(
        directory: string,
        environment: (string * string)[],
        hasTimeout: bool,
        remainingMs: int,
        disconnectToken: CancellationToken
    ) : bool =
        enterCore directory environment hasTimeout remainingMs disconnectToken ignore

    /// Testable variant: `onQueued` runs once the waiter is linked into the FIFO queue.
    member _.EnterQueued(
        directory: string,
        environment: (string * string)[],
        hasTimeout: bool,
        remainingMs: int,
        disconnectToken: CancellationToken,
        onQueued: unit -> unit
    ) : bool =
        enterCore directory environment hasTimeout remainingMs disconnectToken onQueued

    member _.Exit() =
        lock sync (fun () ->
            activeRuns <- activeRuns - 1
            lastExit <- Environment.TickCount64

            if activeRuns = 0 then
                try
                    Directory.SetCurrentDirectory daemonDirectory
                    currentDirectory <- daemonDirectory
                    Environment.SetEnvironmentVariable(ParentEndpointEnvironmentVariable, null, EnvironmentVariableTarget.Process)
                    Environment.SetEnvironmentVariable(ParentRunIdEnvironmentVariable, null, EnvironmentVariableTarget.Process)
                finally
                    Monitor.PulseAll sync
            else
                Monitor.PulseAll sync)


    member _.EnterFilePreludeBlocking() = enterFilePreludeBlockingCore ignore

    /// Testable variant: `onQueued` runs once the waiter is linked into the FIFO queue.
    member _.EnterFilePreludeBlockingQueued(onQueued: unit -> unit) =
        enterFilePreludeBlockingCore onQueued

    member _.TryEnterFilePrelude() =
        lock sync (fun () ->
            if waiters.Count = 0 && activeRuns = 0 && activeFilePreludes = 0 then
                restoreDaemonBaselineLocked ()
                activeFilePreludes <- 1
                true
            else
                false)

    member _.ExitFilePrelude() =
        lock sync (fun () ->
            activeFilePreludes <- activeFilePreludes - 1

            try
                if activeRuns = 0 && activeFilePreludes = 0 then
                    Directory.SetCurrentDirectory daemonDirectory
                    currentDirectory <- daemonDirectory
            finally
                Monitor.PulseAll sync)

    member _.CanEnterFilePreludeNow() =
        lock sync (fun () -> waiters.Count = 0 && activeRuns = 0 && activeFilePreludes = 0)

    /// Testable queue depth (used by the ITF conformance replay to prove FIFO insertion).
    member _.QueuedWaiterCount = lock sync (fun () -> waiters.Count)

    member _.EnsureBaselineWhenIdle(isFilePrelude: bool) =
        lock sync (fun () ->
            if activeRuns = 0 && (isFilePrelude || activeFilePreludes = 0) then
                restoreDaemonBaselineLocked ())

    member _.RespawnEnvironment() =
        daemonBaseline |> Seq.map (fun (KeyValue(key, value)) -> key, value) |> Seq.toArray

    member _.IsQuiet(quietMs: int64) =
        lock sync (fun () ->
            waiters.Count = 0
            && activeRuns = 0
            && activeFilePreludes = 0
            && Environment.TickCount64 - lastExit >= quietMs)

    member _.IsRunsQuiet(quietMs: int64) =
        lock sync (fun () -> waiters.Count = 0 && activeRuns = 0 && Environment.TickCount64 - lastExit >= quietMs)

    member _.LastExitTick = lock sync (fun () -> lastExit)

    member _.IsNestedConflict(directory: string, environment: (string * string)[]) =
        let parentEndpoint =
            environment
            |> Array.tryPick (fun (k, v) ->
                if environmentComparer.Equals(k, ParentEndpointEnvironmentVariable) then
                    Some v
                else
                    None)

        let parentRunId =
            environment
            |> Array.tryPick (fun (k, v) ->
                if environmentComparer.Equals(k, ParentRunIdEnvironmentVariable) then
                    Some v
                else
                    None)

        match parentEndpoint, parentRunId with
        | Some ep, Some rid when ep = endpointName && rid.Length > 0 ->
            lock sync (fun () -> activeRuns > 0 && (currentDirectory <> directory || not (matchesEnvironment environment)))
        | _ -> false

    member _.AbortWedged() =
        lock sync (fun () ->
            wedged <- true
            Monitor.PulseAll sync)
