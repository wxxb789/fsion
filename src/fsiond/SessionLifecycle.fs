module internal Fsiond.SessionLifecycle

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open FSharp.Compiler.Interactive.Shell
open Fsion.Protocol
open Fsiond.FsiEvaluator
open Fsiond.GlobalHooks
open Fsiond.HandleTracker
open Fsiond.ProcessStateGate
open Fsiond.RuntimeGuards

[<NoComparison; NoEquality>]
type private CleanupWork =
    { Session: FsiEvaluationSession option
      Handlers: SessionHandlers
      Registration: int }

let private prepareCleanupWork (claimed: WarmSession) : CleanupWork =
    let session, handlers, registration = claimed.DetachForCleanup()
    { Session = session; Handlers = handlers; Registration = registration }

type SessionCleaner
    (
        creationGate: SemaphoreSlim,
        processState: ProcessStateGate,
        daemonBaselineGlobalState: GlobalStateSnapshot,
        isClaimWaiterFree: unit -> bool,
        trimIdleMinutes: float,
        logDetail: string -> unit
    ) =
    let pendingCleanups = ConcurrentQueue<CleanupWork>()
    let releasedSessions = ConcurrentQueue<WeakReference>()
    let releasedGate = obj ()
    let cleanupBackpressureGate = new SemaphoreSlim(1, 1)
    let mutable totalReleased = 0
    let mutable pendingUnloadPhase1 = 0
    let mutable pendingUnloadPhase2 = 0
    let mutable lastTrimmedExitTick = -1L
    let trimIdleMs =
        if trimIdleMinutes > 0.0 then ttlMilliseconds trimIdleMinutes else 0L

    let drainReleasedSessions () =
        lock releasedGate (fun () ->
            let survivors = ResizeArray<WeakReference>()
            let mutable weak = Unchecked.defaultof<WeakReference>

            while releasedSessions.TryDequeue(&weak) do
                if weak.IsAlive then
                    survivors.Add weak

            for survivor in survivors do
                releasedSessions.Enqueue survivor

            survivors.Count)

    let disposePendingCleanups () =
        let mutable work = Unchecked.defaultof<CleanupWork>
        let mutable drained = 0

        while pendingCleanups.TryDequeue(&work) do
            drained <- drained + 1

            match work.Session with
            | Some session ->
                let collectibleAssemblies =
                    try
                        session.DynamicAssemblies |> Array.filter (fun assembly -> assembly.IsCollectible)
                    with _ ->
                        [||]

                detachSession session
                retireSessionHandlers work.Registration work.Handlers

                lock releasedGate (fun () ->
                    releasedSessions.Enqueue(WeakReference(session))

                    for assembly in collectibleAssemblies do
                        releasedSessions.Enqueue(WeakReference(assembly)))

                try
                    (session :> IDisposable).Dispose()
                with _ ->
                    ()

                restoreGlobalState daemonBaselineGlobalState
            | None -> retireSessionHandlers work.Registration work.Handlers

        drained

    let completeUnloadSweep (forceSweep: bool) =
        let isQuietNow () = forceSweep || (isClaimWaiterFree () && processState.IsQuiet 500L)
        let phase1 = Interlocked.Exchange(&pendingUnloadPhase1, 0)

        if phase1 > 0 then
            if isQuietNow () then
                GC.Collect(2, GCCollectionMode.Forced, true, false)
                GC.WaitForPendingFinalizers()
                restoreGlobalState daemonBaselineGlobalState
                Interlocked.Add(&pendingUnloadPhase2, phase1) |> ignore
            else
                Interlocked.Add(&pendingUnloadPhase1, phase1) |> ignore

        let phase2 = Interlocked.Exchange(&pendingUnloadPhase2, 0)

        if phase2 > 0 then
            if isQuietNow () then
                // Avoid LOH compaction during short 500ms quiet windows (causes 200-800ms STW spikes on ~500MB heaps);
                // LOH compaction runs in TryTrimIdleWorkingSet after TrimIdleMinutes.
                GC.Collect(2, GCCollectionMode.Forced, true, false)
                let alive = drainReleasedSessions ()
                let cumulative = Interlocked.Add(&totalReleased, phase2)
                logDetail $"unload released={cumulative} alive={alive}"
            else
                Interlocked.Add(&pendingUnloadPhase2, phase2) |> ignore

    member _.EnqueueAndDrainIfCapped(claimed: WarmSession) =
        let work =
            try
                prepareCleanupWork claimed
            finally
                restoreGlobalState daemonBaselineGlobalState

        cleanupBackpressureGate.Wait()

        try
            if pendingCleanups.Count >= 15 then
                creationGate.Wait()

                try
                    pendingCleanups.Enqueue work
                    let drained = disposePendingCleanups ()

                    if drained > 0 then
                        Interlocked.Add(&pendingUnloadPhase1, drained) |> ignore
                finally
                    creationGate.Release() |> ignore

                completeUnloadSweep true
            else
                pendingCleanups.Enqueue work
        finally
            cleanupBackpressureGate.Release() |> ignore

    member this.ReleaseAfterRun(baseline: RunHandleBaseline, claimed: WarmSession) =
        try
            this.EnqueueAndDrainIfCapped claimed
            sweepTransientFinalizers baseline
        finally
            restoreGlobalState daemonBaselineGlobalState

    member this.Release(claimed: WarmSession) =
        this.ReleaseAfterRun(emptyBaseline, claimed)

    member _.DrainIfQuietOrCapped() =
        let mutable forceSweep = false

        if not pendingCleanups.IsEmpty then
            let acquired =
                if pendingCleanups.Count >= 16 then
                    creationGate.Wait()
                    true
                else
                    creationGate.Wait 0

            if acquired then
                try
                    if pendingCleanups.Count >= 16 then
                        forceSweep <- true
                        let drained = disposePendingCleanups ()

                        if drained > 0 then
                            Interlocked.Add(&pendingUnloadPhase1, drained) |> ignore
                    elif isClaimWaiterFree () && processState.IsQuiet 500L then
                        let drained = disposePendingCleanups ()

                        if drained > 0 then
                            Interlocked.Add(&pendingUnloadPhase1, drained) |> ignore
                finally
                    creationGate.Release() |> ignore

        if Volatile.Read(&pendingUnloadPhase1) > 0 || Volatile.Read(&pendingUnloadPhase2) > 0 then
            completeUnloadSweep forceSweep

    member _.DrainBlocking() =
        creationGate.Wait()

        try
            let drained = disposePendingCleanups ()

            if drained > 0 then
                Interlocked.Add(&pendingUnloadPhase1, drained) |> ignore
        finally
            creationGate.Release() |> ignore

        completeUnloadSweep true

    member _.TryTrimIdleWorkingSet() =
        if OperatingSystem.IsWindows() && trimIdleMs > 0L then
            let exitTick = processState.LastExitTick

            if
                exitTick <> lastTrimmedExitTick
                && processState.IsQuiet trimIdleMs
                && pendingCleanups.IsEmpty
                && isClaimWaiterFree ()
            then
                lastTrimmedExitTick <- exitTick

                try
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode <-
                        System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce

                    GC.Collect(2, GCCollectionMode.Forced, true, true)
                    emptyCurrentWorkingSet ()
                    logDetail "trimmed idle working set"
                with _ ->
                    ()

    member _.AliveDisposedCount() = drainReleasedSessions ()

type NamedSessionEntry() =
    let gate = new SemaphoreSlim(1, 1)
    member val Session: WarmSession option = None with get, set
    member val SavedHandlers: HookSnapshot option = None with get, set
    member val LastUsedMs = Environment.TickCount64 with get, set
    member val Evicted = false with get, set
    member _.Gate = gate

let endpointTombstoneDirectory (endpointName: string) =
    let identity = Fsion.Ipc.endpointDisplay { Name = endpointName }

    let hash =
        (if Fsion.Ipc.isWindows then identity.ToLowerInvariant() else identity)
        |> Encoding.UTF8.GetBytes
        |> SHA256.HashData
        |> Convert.ToHexString
        |> fun value -> value.Substring(0, 16).ToLowerInvariant()

    Path.Combine(Fsion.Ipc.runtimeStateDirectory (), hash)

type NamedSessionStore
    (
        endpointName: string,
        generationId: string,
        sessionTtlMinutes: float,
        cleaner: SessionCleaner,
        daemonBaselineGlobalState: GlobalStateSnapshot,
        onEvicted: unit -> unit,
        logError: string -> unit
    ) =
    let sessionTtlMs =
        if sessionTtlMinutes <= 0.0 then 0L else ttlMilliseconds sessionTtlMinutes
    let namedGate = obj ()
    let tombstoneGate = obj ()
    let namedSessions = Dictionary<string, NamedSessionEntry>()

    let tombstoneDirectory = endpointTombstoneDirectory endpointName

    let reportTombstoneError (context: string) (ex: exn) =
        logError ("named-session tombstone " + context + ": " + ex.Message)

    let tryDeleteEmptyTombstoneDirectoryLocked () =
        try
            if Directory.Exists tombstoneDirectory && Directory.EnumerateFileSystemEntries tombstoneDirectory |> Seq.isEmpty then
                Directory.Delete tombstoneDirectory
        with ex ->
            reportTombstoneError ("directory cleanup failed for " + tombstoneDirectory) ex

    do
        let threshold = max sessionTtlMs 86400000L

        lock tombstoneGate (fun () ->
            try
                if Directory.Exists tombstoneDirectory then
                    let now = DateTime.UtcNow

                    for file in Directory.EnumerateFiles(tombstoneDirectory, "*.gen") do
                        try
                            if (now - File.GetLastWriteTimeUtc file).TotalMilliseconds > float threshold then
                                File.Delete file
                        with ex ->
                            reportTombstoneError ("stale prune failed for " + file) ex

                    tryDeleteEmptyTombstoneDirectoryLocked ()
            with ex ->
                reportTombstoneError "startup prune failed" ex)

    let tombstonePath (sessionId: string) =
        let hash =
            SHA256.HashData(Encoding.UTF8.GetBytes sessionId)
            |> Convert.ToHexString
            |> fun s -> s.ToLowerInvariant()

        Path.Combine(tombstoneDirectory, hash + ".gen")

    let readTombstone (sessionId: string) : string option =
        lock tombstoneGate (fun () ->
            try
                let p = tombstonePath sessionId
                if File.Exists p then Some(File.ReadAllText(p).Trim()) else None
            with ex ->
                reportTombstoneError ("read failed for session " + sessionId) ex
                None)

    let deleteTombstoneIfCurrentGen (sessionId: string) =
        lock tombstoneGate (fun () ->
            let mutable deleted = false
            try
                let p = tombstonePath sessionId
                if File.Exists p && File.ReadAllText(p).Trim() = generationId then
                    File.Delete p
                    deleted <- true
            with ex ->
                reportTombstoneError ("delete failed for session " + sessionId) ex

            if deleted then
                tryDeleteEmptyTombstoneDirectoryLocked ())

    let getOrCreate (sessionId: string) =
        lock namedGate (fun () ->
            match namedSessions.TryGetValue sessionId with
            | true, entry -> entry
            | _ ->
                let entry = NamedSessionEntry()
                namedSessions.[sessionId] <- entry
                entry)

    member _.TtlMs = sessionTtlMs

    member _.Count = lock namedGate (fun () -> namedSessions.Count)

    member _.GenerationLostMessage(sessionId: string) =
        "fsion: named session '"
        + sessionId
        + "' was lost when fsiond restarted; pass --session "
        + sessionId
        + " --reset to start a fresh session"
        + Environment.NewLine

    member _.IsGenerationLostBeforeAcquire(sessionId: string, reset: bool) =
        if reset then
            false
        else
            lock namedGate (fun () ->
                match namedSessions.TryGetValue sessionId with
                | true, existing when existing.Session.IsSome -> false
                | _ ->
                    match readTombstone sessionId with
                    | Some previousGen when previousGen <> generationId -> true
                    | _ -> false)

    member _.IsGenerationLostAfterAcquire(sessionId: string, reset: bool, entry: NamedSessionEntry) =
        if reset || entry.Session.IsSome then
            false
        else
            match readTombstone sessionId with
            | Some previousGen when previousGen <> generationId -> true
            | _ -> false

    member _.WriteTombstone(sessionId: string) =
        lock tombstoneGate (fun () ->
            try
                Directory.CreateDirectory tombstoneDirectory |> ignore
                try
                    File.WriteAllText(tombstonePath sessionId, generationId)
                with :? DirectoryNotFoundException ->
                    // A draining predecessor generation can prune an empty endpoint directory between
                    // CreateDirectory and WriteAllText; recreate once and retry.
                    Directory.CreateDirectory tombstoneDirectory |> ignore
                    File.WriteAllText(tombstonePath sessionId, generationId)
            with ex ->
                reportTombstoneError ("write failed for session " + sessionId) ex)

    member _.DeleteTombstone(sessionId: string) =
        lock tombstoneGate (fun () ->
            let mutable deleted = false
            try
                let p = tombstonePath sessionId
                if File.Exists p then
                    File.Delete p
                    deleted <- true
            with ex ->
                reportTombstoneError ("delete failed for session " + sessionId) ex

            if deleted then
                tryDeleteEmptyTombstoneDirectoryLocked ())

    member _.ClearEndpointTombstones() =
        lock tombstoneGate (fun () ->
            try
                if Directory.Exists tombstoneDirectory then
                    for file in Directory.EnumerateFiles(tombstoneDirectory, "*.gen") do
                        try
                            File.Delete file
                        with ex ->
                            reportTombstoneError ("shutdown delete failed for " + file) ex

                    tryDeleteEmptyTombstoneDirectoryLocked ()
            with ex ->
                reportTombstoneError "shutdown cleanup failed" ex)

    member this.Acquire(sessionId: string, remainingGateMs: unit -> int, disconnectToken: CancellationToken) : NamedSessionEntry option =
        let entry = getOrCreate sessionId

        if not (entry.Gate.Wait(remainingGateMs (), disconnectToken)) then
            None
        elif entry.Evicted then
            entry.Gate.Release() |> ignore
            this.Acquire(sessionId, remainingGateMs, disconnectToken)
        else
            Some entry

    member this.AcquireReset(sessionId: string, remainingGateMs: unit -> int, disconnectToken: CancellationToken) : NamedSessionEntry option =
        match this.Acquire(sessionId, remainingGateMs, disconnectToken) with
        | None -> None
        | Some entry ->
            match entry.Session with
            | Some warm ->
                try
                    removeOwnedHandlers warm |> ignore
                with _ ->
                    ()

                cleaner.Release warm
            | None -> ()

            entry.Session <- None
            entry.SavedHandlers <- None
            Some entry

    member _.SweepExpired() =
        if sessionTtlMs > 0L then
            let snapshot =
                lock namedGate (fun () -> [ for KeyValue(sessionId, entry) in namedSessions -> sessionId, entry ])

            let mutable evictedAny = false

            for sessionId, entry in snapshot do
                let expired () =
                    not entry.Evicted && Environment.TickCount64 - entry.LastUsedMs >= sessionTtlMs

                if expired () && entry.Gate.Wait 0 then
                    try
                        if expired () then
                            entry.Evicted <- true
                            evictedAny <- true

                            lock namedGate (fun () ->
                                match namedSessions.TryGetValue sessionId with
                                | true, existing when Object.ReferenceEquals(existing, entry) ->
                                    namedSessions.Remove sessionId |> ignore
                                    deleteTombstoneIfCurrentGen sessionId
                                | _ -> ())

                            match entry.Session with
                            | Some warm ->
                                try
                                    removeOwnedHandlers warm |> ignore
                                with _ ->
                                    ()

                                cleaner.EnqueueAndDrainIfCapped warm
                            | None -> ()

                            entry.Session <- None
                            entry.SavedHandlers <- None
                    finally
                        entry.Gate.Release() |> ignore

            if evictedAny then
                onEvicted ()
