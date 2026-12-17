module internal Fsiond.SessionPool

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Globalization
open System.Threading
open System.Threading.Tasks
open Fsion.Protocol
open Fsiond.FsiEvaluator
open Fsiond.ProcessStateGate
open Fsiond.SessionLifecycle

[<NoComparison; NoEquality>]
type WarmPoolPolicy =
    { MinDepth: int
      MaxDepth: int
      Adaptive: bool
      IdleDecayMs: int64 }

module WarmPoolPolicy =
    let fixedDepth (depth: int) =
        let clamped = max 0 depth

        { MinDepth = clamped
          MaxDepth = clamped
          Adaptive = false
          IdleDecayMs = 0L }

    let private parseNonNegative (raw: string) =
        match Int32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
        | true, value when value >= 0 -> Some value
        | _ -> None

    let private parseNonNegativeInt64 (raw: string) =
        match Int64.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
        | true, value when value >= 0L -> Some value
        | _ -> None

    let private envValue name =
        match Environment.GetEnvironmentVariable name with
        | null | "" -> None
        | value -> Some value

    let resolve (configuredMax: int) =
        let configuredMax = max 0 configuredMax

        if configuredMax = 0 then
            fixedDepth 0
        else
            match envValue WarmDepthEnvironmentVariable |> Option.bind parseNonNegative with
            | Some pinned -> fixedDepth pinned
            | None ->
                let maxDepth =
                    match envValue MaxWarmDepthEnvironmentVariable |> Option.bind parseNonNegative with
                    | Some value -> value
                    | None -> configuredMax

                let minDepth = if maxDepth > 0 then min DefaultMinWarmDepth maxDepth else 0

                let decayMs =
                    match envValue WarmDecayMillisecondsEnvironmentVariable |> Option.bind parseNonNegativeInt64 with
                    | Some value -> value
                    | None -> DefaultWarmDecayMs

                { MinDepth = minDepth
                  MaxDepth = maxDepth
                  Adaptive = maxDepth > minDepth
                  IdleDecayMs = decayMs }

type private PreludePool(spec: Prelude.Spec, tag: Prelude.Tag) =
    member _.Spec = spec
    member val Tag = tag with get, set
    member val Warm = Queue<WarmSession>()
    member val Failure: string option = None with get, set
    member val Claimers = 0 with get, set
    member val WarmupWaiters = 0 with get, set
    member val Publishing = false with get, set

type SessionPool
    (
        initialPrelude: Prelude.Spec,
        targetPoolSize: int,
        oneshot: bool,
        logPath: string option,
        creationGate: SemaphoreSlim,
        processState: ProcessStateGate,
        cleaner: SessionCleaner,
        claimWaiters: int ref,
        logDetail: string -> unit,
        ?warmPolicy: WarmPoolPolicy
    ) =
    let policy = defaultArg warmPolicy (WarmPoolPolicy.fixedDepth (max 0 targetPoolSize))
    let minWarmDepth = policy.MinDepth
    let maxWarmDepth = policy.MaxDepth
    let adaptiveWarmDepth = policy.Adaptive
    let idleDecayMs = policy.IdleDecayMs
    let poolGate = obj ()
    let pools = ResizeArray<PreludePool>()
    let discard = ConcurrentQueue<WarmSession>()
    let replenishSignal = new SemaphoreSlim(0)
    let mutable desiredSpec = initialPrelude
    let mutable ensureWarmActive = 0
    let mutable sessionsCreated = 0
    let coldClaims = ref 0
    let mutable warmTarget = minWarmDepth
    let lastDemandMs = ref (Environment.TickCount64)

    let createSession failedWarmOut spec =
        createWarmSession
            processState.EnsureBaselineWhenIdle
            (fun () ->
                let created = Interlocked.Increment(&sessionsCreated)
                logDetail ("session-created total=" + string created))
            failedWarmOut
            logPath
            spec

    let clearPool (slot: PreludePool) =
        while slot.Warm.Count > 0 do
            discard.Enqueue(slot.Warm.Dequeue())

    let refreshTagWith tag (slot: PreludePool) =
        if slot.Tag <> tag then
            clearPool slot
            slot.Tag <- tag
            slot.Failure <- None

        tag

    let trimExcessPools () =
        while pools.Count > 2 && pools.Exists(fun candidate -> candidate.Claimers = 0) do
            let mutable evictIdx = -1
            let mutable idx = 0

            while idx < pools.Count && evictIdx < 0 do
                if pools.[idx].Claimers = 0 && pools.[idx].Spec <> desiredSpec then
                    evictIdx <- idx

                idx <- idx + 1

            if evictIdx < 0 then
                evictIdx <- pools.FindIndex(fun candidate -> candidate.Claimers = 0)

            let evicted = pools.[evictIdx]
            clearPool evicted
            pools.RemoveAt evictIdx

    let promoteOrCreateSlotLocked (spec: Prelude.Spec) (tag: Prelude.Tag) (addClaimer: bool) =
        desiredSpec <- spec
        let index = pools.FindIndex(fun candidate -> candidate.Spec = spec)

        let slot =
            if index >= 0 then
                let existing = pools.[index]
                pools.RemoveAt index
                existing
            else
                PreludePool(spec, tag)

        pools.Add slot

        if addClaimer then
            slot.Claimers <- slot.Claimers + 1

        trimExcessPools ()
        slot

    let activateSpecInternal spec =
        let tag = Prelude.tagOfSpec spec

        lock poolGate (fun () ->
            let slot = promoteOrCreateSlotLocked spec tag false
            slot, refreshTagWith tag slot)

    let drainDiscarded () =
        let mutable stale = Unchecked.defaultof<WarmSession>

        while discard.TryDequeue(&stale) do
            cleaner.EnqueueAndDrainIfCapped stale

    let decayIdleTarget () =
        if
            adaptiveWarmDepth
            && idleDecayMs > 0L
            && Volatile.Read(&claimWaiters.contents) = 0
            && Volatile.Read(&ensureWarmActive) = 0
        then
            lock poolGate (fun () ->
                let idleLongEnough =
                    Environment.TickCount64 - Volatile.Read(&lastDemandMs.contents) >= idleDecayMs

                let hasActiveClaimers =
                    pools |> Seq.exists (fun slot -> slot.Claimers > 0 || slot.WarmupWaiters > 0)

                if warmTarget > minWarmDepth && idleLongEnough && not hasActiveClaimers then
                    warmTarget <- minWarmDepth

                    for slot in pools do
                        while slot.Warm.Count > warmTarget do
                            discard.Enqueue(slot.Warm.Dequeue())

                    true
                else
                    false)
        else
            false

    let waitForWarm timeoutMs failOnEvict (expectedTagOpt: Prelude.Tag voption) (slot: PreludePool) =
        let deadline = Environment.TickCount64 + timeoutMs
        let state () = lock poolGate (fun () -> slot.Warm.Count, slot.Failure, pools.Contains slot, slot.Tag, warmTarget)

        let matchesExpected tag =
            match expectedTagOpt with
            | ValueSome expected -> tag = expected
            | ValueNone -> true

        let mutable count, failure, retained, currentTag, target = state ()
        let mutable supersededTag: Prelude.Tag voption = ValueNone
        let mutable lastDiskCheckMs = Environment.TickCount64

        while (count < target || not (matchesExpected currentTag))
              && failure.IsNone
              && supersededTag.IsNone
              && retained
              && Environment.TickCount64 < deadline do
            let now = Environment.TickCount64

            let shouldCheckDisk =
                match expectedTagOpt with
                | ValueSome expected -> currentTag <> expected || now - lastDiskCheckMs >= 100L
                | ValueNone -> false

            if shouldCheckDisk then
                lastDiskCheckMs <- now

                match expectedTagOpt with
                | ValueSome expected ->
                    let diskTag = Prelude.tagOfSpec slot.Spec

                    if diskTag <> expected then
                        supersededTag <- ValueSome diskTag
                | ValueNone -> ()

            if supersededTag.IsNone then
                if count > 0 && not (matchesExpected currentTag) then
                    replenishSignal.Release() |> ignore

                Thread.Sleep 5
                let nextCount, nextFailure, nextRetained, nextTag, nextTarget = state ()
                count <- nextCount
                failure <- nextFailure
                retained <- nextRetained
                currentTag <- nextTag
                target <- nextTarget

        if not retained then
            if failOnEvict then
                Some "requested prelude pool was evicted during warmup"
            else
                None
        else
            match supersededTag with
            | ValueSome diskTag ->
                lock poolGate (fun () ->
                    if pools.Contains slot then
                        refreshTagWith diskTag slot |> ignore)

                replenishSignal.Release() |> ignore
                Some "configured prelude changed during warmup; retry warmup"
            | ValueNone ->
                match failure with
                | Some message -> Some message
                | None when count < lock poolGate (fun () -> warmTarget) || not (matchesExpected currentTag) ->
                    Some("timed out waiting for warm session pool to fill within " + string timeoutMs + " ms")
                | None ->
                    match expectedTagOpt with
                    | ValueSome expected ->
                        let finalDiskTag = Prelude.tagOfSpec slot.Spec

                        if finalDiskTag <> expected then
                            lock poolGate (fun () ->
                                if pools.Contains slot then
                                    refreshTagWith finalDiskTag slot |> ignore)

                            replenishSignal.Release() |> ignore
                            Some "configured prelude changed during warmup; retry warmup"
                        else
                            let stillRetained, finalTag =
                                lock poolGate (fun () -> pools.Contains slot, slot.Tag)

                            if not stillRetained then
                                if failOnEvict then
                                    Some "requested prelude pool was evicted during warmup"
                                else
                                    None
                            elif finalTag <> expected then
                                Some "configured prelude changed during warmup; retry warmup"
                            else
                                None
                    | ValueNone -> None

    let replenish () =
        while true do
            replenishSignal.Wait 125 |> ignore
            decayIdleTarget () |> ignore
            drainDiscarded ()
            cleaner.DrainIfQuietOrCapped()
            cleaner.TryTrimIdleWorkingSet()
            let mutable filling = maxWarmDepth > 0

            while filling
                  && Volatile.Read(&claimWaiters.contents) = 0
                  && (Volatile.Read(&ensureWarmActive) > 0 || processState.IsQuiet 250L) do
                let quietIdle = processState.IsQuiet 250L

                let next =
                    let snapshot =
                        lock poolGate (fun () ->
                            [| for candidate in pools do
                                   if quietIdle || candidate.WarmupWaiters > 0 then
                                       yield candidate |])

                    let tags = [| for candidate in snapshot -> candidate, Prelude.tagOfSpec candidate.Spec |]

                    lock poolGate (fun () ->
                        for candidate, tag in tags do
                            if pools.Contains candidate then
                                refreshTagWith tag candidate |> ignore

                        let quietNow = processState.IsQuiet 250L

                        let target = warmTarget

                        pools
                        |> Seq.rev
                        |> Seq.filter (fun slot ->
                            slot.Failure.IsNone
                            && slot.Warm.Count < target
                            && (quietNow || slot.WarmupWaiters > 0)
                            && (match slot.Spec with
                                | Prelude.Spec.File _ ->
                                    (slot.Spec = desiredSpec || slot.WarmupWaiters > 0)
                                    && processState.CanEnterFilePreludeNow()
                                | _ -> true))
                        |> Seq.sortBy (fun slot -> (if slot.WarmupWaiters > 0 then 0 else 1), slot.Warm.Count)
                        |> Seq.tryHead
                        |> Option.map (fun slot -> slot, slot.Tag))

                match next with
                | None -> filling <- false
                | Some (slot, _) ->
                    let slotEligible () =
                        processState.IsQuiet 250L || lock poolGate (fun () -> slot.WarmupWaiters > 0)

                    if
                        Volatile.Read(&claimWaiters.contents) > 0
                        || not (slotEligible ())
                        || not (creationGate.Wait 0)
                    then
                        filling <- false
                    else
                        let failedWarm = ref None
                        let mutable gateHeld = true
                        let mutable postCompileFailure: (Prelude.Tag voption * string) voption = ValueNone

                        let stillActive =
                            lock poolGate (fun () ->
                                if
                                    pools.Contains slot
                                    && slot.Failure.IsNone
                                    && slot.Warm.Count < warmTarget
                                    && (processState.IsQuiet 250L || slot.WarmupWaiters > 0)
                                then
                                    slot.Claimers <- slot.Claimers + 1
                                    true
                                else
                                    false)

                        let mutable createdWarm: WarmSession voption = ValueNone

                        try
                            try
                                if not stillActive || Volatile.Read(&claimWaiters.contents) > 0 then
                                    filling <- false
                                else
                                    let entered =
                                        match slot.Spec with
                                        | Prelude.Spec.File _ ->
                                            if processState.TryEnterFilePrelude() then ValueSome true else ValueNone
                                        | _ -> ValueSome false

                                    match entered with
                                    | ValueNone -> filling <- false
                                    | ValueSome isFile ->
                                        try
                                            try
                                                let warm = createSession failedWarm slot.Spec

                                                if processState.IsRunsQuiet 250L then
                                                    GC.Collect(1, GCCollectionMode.Optimized, false)

                                                createdWarm <- ValueSome warm
                                            with
                                            | PreludeEvaluationFailure (exactTag, inner) ->
                                                Log.error logPath ("replenisher could not create a warm session: " + inner.Message)
                                                postCompileFailure <- ValueSome(ValueSome exactTag, inner.Message)
                                            | ex ->
                                                Log.error logPath ("replenisher could not create a warm session: " + ex.Message)
                                                postCompileFailure <- ValueSome(ValueNone, ex.Message)
                                        finally
                                            if isFile then
                                                processState.ExitFilePrelude()

                                        match createdWarm with
                                        | ValueNone -> ()
                                        | ValueSome warm ->
                                            // ExitFilePrelude has already run above. Mark `slot.Publishing = true`
                                            // before releasing `creationGate` so unrelated cold claims never block
                                            // behind file-prelude tag hashing while same-pool claimants wait briefly
                                            // instead of doing duplicate cold compilation.
                                            lock poolGate (fun () -> slot.Publishing <- true)

                                            try
                                                if gateHeld then
                                                    gateHeld <- false
                                                    creationGate.Release() |> ignore

                                                let liveTag = Prelude.tagOfSpec slot.Spec

                                                lock poolGate (fun () ->
                                                    if pools.Contains slot && refreshTagWith liveTag slot = warm.Prelude then
                                                        slot.Warm.Enqueue warm
                                                    else
                                                        discard.Enqueue warm
                                                        replenishSignal.Release() |> ignore)
                                            finally
                                                lock poolGate (fun () -> slot.Publishing <- false)
                            finally
                                if gateHeld then
                                    gateHeld <- false
                                    creationGate.Release() |> ignore

                            match postCompileFailure with
                            | ValueNone -> ()
                            | ValueSome(ValueSome exactTag, message) ->
                                let currentTag = Prelude.tagOfSpec slot.Spec

                                lock poolGate (fun () ->
                                    if pools.Contains slot && refreshTagWith currentTag slot = exactTag then
                                        slot.Failure <- Some message
                                    else
                                        replenishSignal.Release() |> ignore)
                            | ValueSome(ValueNone, message) ->
                                let fallbackTag = Prelude.tagOfSpec slot.Spec

                                lock poolGate (fun () ->
                                    if pools.Contains slot && refreshTagWith fallbackTag slot = fallbackTag then
                                        slot.Failure <- Some message
                                    else
                                        replenishSignal.Release() |> ignore)
                        finally
                            if stillActive then
                                lock poolGate (fun () ->
                                    slot.Claimers <- slot.Claimers - 1
                                    trimExcessPools ())

                            match failedWarm.Value with
                            | Some failed ->
                                cleaner.EnqueueAndDrainIfCapped failed
                                replenishSignal.Release() |> ignore
                            | None -> ()

                drainDiscarded ()
                cleaner.DrainIfQuietOrCapped()

    member _.StartBackgroundReplenisher() =
        if not oneshot then
            activateSpecInternal initialPrelude |> ignore
            Task.Factory.StartNew(replenish, TaskCreationOptions.LongRunning) |> ignore
            replenishSignal.Release() |> ignore

    member _.SignalReplenish() =
        if not oneshot then
            replenishSignal.Release() |> ignore

    member _.DesiredSpec = lock poolGate (fun () -> desiredSpec)

    member _.TargetPoolSize = lock poolGate (fun () -> warmTarget)

    member _.MaxPoolSize = maxWarmDepth

    member _.ColdClaims = coldClaims.Value

    member _.PoolCount() =
        lock poolGate (fun () -> pools |> Seq.sumBy (fun slot -> slot.Warm.Count))

    /// Retained pool slots (the `pools` list length); testable view of trimExcessPools.
    member _.RetainedSlotCount = lock poolGate (fun () -> pools.Count)

    member _.IsWarm =
        lock poolGate (fun () ->
            match pools |> Seq.tryFind (fun slot -> slot.Spec = desiredSpec) with
            | Some slot -> slot.Warm.Count > 0
            | None -> false)

    member _.ActivateSpec(spec: Prelude.Spec) : Prelude.Tag =
        snd (activateSpecInternal spec)

    member _.Claim(spec: Prelude.Spec, cancelToken: CancellationToken) : WarmSession =
        let initialTag = Prelude.tagOfSpec spec
        let slot = lock poolGate (fun () -> promoteOrCreateSlotLocked spec initialTag true)

        try
            let tryClaimOutsideGate (knownTag: Prelude.Tag voption) =
                let hasCandidates = lock poolGate (fun () -> slot.Warm.Count > 0)

                if not hasCandidates then
                    None
                else
                    let tag =
                        match knownTag with
                        | ValueSome existing -> existing
                        | ValueNone -> Prelude.tagOfSpec slot.Spec

                    lock poolGate (fun () ->
                        refreshTagWith tag slot |> ignore
                        if slot.Warm.Count = 0 then None else Some(slot.Warm.Dequeue()))

            match tryClaimOutsideGate (ValueSome initialTag) with
            | Some warm ->
                Volatile.Write(&lastDemandMs.contents, Environment.TickCount64)
                warm
            | None ->
                let bumped =
                    lock poolGate (fun () ->
                        Volatile.Write(&lastDemandMs.contents, Environment.TickCount64)

                        if adaptiveWarmDepth && warmTarget < maxWarmDepth then
                            warmTarget <- warmTarget + 1
                            true
                        else
                            false)

                if bumped then replenishSignal.Release() |> ignore

                Interlocked.Increment(&claimWaiters.contents) |> ignore

                try
                    logDetail "session-claim waiting"
                    let mutable claimedOpt = None

                    while claimedOpt.IsNone do
                        match tryClaimOutsideGate ValueNone with
                        | Some warm -> claimedOpt <- Some warm
                        | None ->
                            let failedWarm = ref None

                            try
                                creationGate.Wait(cancelToken)
                                let mutable releaseCreationGate = true

                                try
                                    let hasWarmOrPublishing =
                                        lock poolGate (fun () -> slot.Warm.Count > 0 || slot.Publishing)

                                    if hasWarmOrPublishing then
                                        let waitPublishing =
                                            lock poolGate (fun () -> slot.Warm.Count = 0 && slot.Publishing)

                                        creationGate.Release() |> ignore
                                        releaseCreationGate <- false

                                        if waitPublishing then
                                            Thread.Sleep 5
                                    else
                                        let createCold (releaseFilePrelude: unit -> unit) =
                                            Interlocked.Increment(&coldClaims.contents) |> ignore
                                            let mutable coldOutcome: Choice<WarmSession, Prelude.Tag * exn, exn> voption = ValueNone

                                            try
                                                let warm = createSession failedWarm slot.Spec
                                                coldOutcome <- ValueSome(Choice1Of3 warm)
                                            with
                                            | PreludeEvaluationFailure (exactTag, inner) ->
                                                coldOutcome <- ValueSome(Choice2Of3(exactTag, inner))
                                            | ex -> coldOutcome <- ValueSome(Choice3Of3 ex)

                                            releaseFilePrelude ()
                                            creationGate.Release() |> ignore
                                            releaseCreationGate <- false

                                            match coldOutcome with
                                            | ValueNone -> ()
                                            | ValueSome(Choice1Of3 warm) ->
                                                lock poolGate (fun () ->
                                                    if refreshTagWith warm.Prelude slot = warm.Prelude then
                                                        slot.Failure <- None)

                                                claimedOpt <- Some warm
                                            | ValueSome(Choice2Of3(exactTag, inner)) ->
                                                let currentTag = Prelude.tagOfSpec slot.Spec

                                                lock poolGate (fun () ->
                                                    if refreshTagWith currentTag slot = exactTag then
                                                        slot.Failure <- Some inner.Message)

                                                raise inner
                                            | ValueSome(Choice3Of3 ex) ->
                                                let fallbackTag = Prelude.tagOfSpec slot.Spec

                                                lock poolGate (fun () ->
                                                    if refreshTagWith fallbackTag slot = fallbackTag then
                                                        slot.Failure <- Some ex.Message)

                                                raise ex

                                        let canCreateNow =
                                            match slot.Spec with
                                            | Prelude.Spec.File _ -> processState.TryEnterFilePrelude()
                                            | _ -> true

                                        let mutable filePreludeEntered = false

                                        let exitFilePreludeIfHeld () =
                                            if filePreludeEntered then
                                                filePreludeEntered <- false
                                                processState.ExitFilePrelude()

                                        if not canCreateNow then
                                            creationGate.Release() |> ignore
                                            releaseCreationGate <- false
                                            processState.EnterFilePreludeBlocking()
                                            filePreludeEntered <- true

                                            try
                                                creationGate.Wait(cancelToken)
                                                releaseCreationGate <- true

                                                if not (lock poolGate (fun () -> slot.Warm.Count > 0)) then
                                                    createCold exitFilePreludeIfHeld
                                            finally
                                                exitFilePreludeIfHeld ()
                                        else
                                            filePreludeEntered <-
                                                match slot.Spec with
                                                | Prelude.Spec.File _ -> true
                                                | _ -> false

                                            try
                                                createCold exitFilePreludeIfHeld
                                            finally
                                                exitFilePreludeIfHeld ()
                                finally
                                    if releaseCreationGate then
                                        creationGate.Release() |> ignore
                            finally
                                match failedWarm.Value with
                                | Some failed ->
                                    try
                                        cleaner.Release failed
                                    finally
                                        if not oneshot then
                                            replenishSignal.Release() |> ignore
                                | None -> ()

                    claimedOpt.Value
                finally
                    Interlocked.Decrement(&claimWaiters.contents) |> ignore
        finally
            lock poolGate (fun () ->
                slot.Claimers <- slot.Claimers - 1
                trimExcessPools ())

    member _.EnsureWarm(spec: Prelude.Spec) =
        if not oneshot then
            let slot, expectedTag = activateSpecInternal spec

            lock poolGate (fun () ->
                slot.Failure <- None
                Volatile.Write(&lastDemandMs.contents, Environment.TickCount64)

                if maxWarmDepth > 0 then
                    if adaptiveWarmDepth && warmTarget < maxWarmDepth then
                        warmTarget <- maxWarmDepth

                    slot.WarmupWaiters <- slot.WarmupWaiters + 1)

            if maxWarmDepth > 0 then
                Interlocked.Increment(&ensureWarmActive) |> ignore

                try
                    replenishSignal.Release() |> ignore

                    match waitForWarm 60000L true (ValueSome expectedTag) slot with
                    | Some message -> failwith message
                    | None -> ()
                finally
                    lock poolGate (fun () -> slot.WarmupWaiters <- slot.WarmupWaiters - 1)
                    Interlocked.Decrement(&ensureWarmActive) |> ignore
                    Volatile.Write(&lastDemandMs.contents, Environment.TickCount64)
            else
                match spec with
                | Prelude.Spec.File _ ->
                    let failedWarm = ref None
                    let mutable probeTag: Prelude.Tag voption = ValueNone

                    try
                        let probe =
                            processState.EnterFilePreludeBlocking()

                            try
                                creationGate.Wait()

                                try
                                    createSession failedWarm spec
                                finally
                                    creationGate.Release() |> ignore
                            finally
                                processState.ExitFilePrelude()

                        probeTag <- ValueSome probe.Prelude

                        try
                            cleaner.Release probe
                        finally
                            replenishSignal.Release() |> ignore
                    finally
                        match failedWarm.Value with
                        | Some failed ->
                            try
                                cleaner.Release failed
                            finally
                                replenishSignal.Release() |> ignore
                        | None -> ()

                    let finalDiskTag = Prelude.tagOfSpec spec

                    match probeTag with
                    | ValueSome evaluatedTag when evaluatedTag = expectedTag && finalDiskTag = expectedTag -> ()
                    | _ ->
                        lock poolGate (fun () ->
                            if pools.Contains slot then
                                refreshTagWith finalDiskTag slot |> ignore)

                        failwith "configured prelude changed during warmup; retry warmup"
                | _ -> ()

    member _.AwaitAllPoolsWarm(timeoutMs: int64) =
        if not oneshot && maxWarmDepth > 0 then
            let slots = lock poolGate (fun () -> pools.ToArray())
            replenishSignal.Release() |> ignore

            for slot in slots do
                waitForWarm timeoutMs false ValueNone slot |> ignore
