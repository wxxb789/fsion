module Fsion.Tests.FormalTraceReplayTests
// Code conformance for specs/quint/reactor.qnt: every state of a real `quint run --out-itf`
// trace is replayed against the production fsiond admission types. The model's safety
// invariants are recomputed from the trace, then the same abstract configuration is driven
// through ProcessStateGate (including real FIFO waiters, file-prelude exclusion, cancellation,
// queue timeout and wedged abort/drain), NamedSessionEntry (SavedHandlers re-attachment) and
// SessionPool (EnsureWarm, Claim, Publishing and two-slot eviction).
// `dotnet fsi build.fsx -- formal` regenerates traces into artifacts/formal/traces and points
// FSION_FORMAL_TRACE_DIR here; the checked-in fixtures under specs/quint/traces are the
// standalone fallback.
open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Xunit
open Fsion.Protocol
open Fsion.Tests.TestInfra
open Fsiond.GlobalHooks
open Fsiond.Prelude
open Fsiond.ProcessStateGate
open Fsiond.RuntimeGuards
open Fsiond.SessionLifecycle
open Fsiond.SessionPool

type private ItfValue =
    | Int of int64
    | Bool of bool
    | Text of string
    | Values of ItfValue list
    | Pairs of (ItfValue * ItfValue) list
    | Record of Map<string, ItfValue>

type private ModelState =
    { HookReaders: int
      HookWriter: int
      ActiveRuns: int
      ActiveEpoch: int
      FilePrelude: int
      Queue: int list
      Wedged: int
      Status: int list
      Token: int list
      Budget: int list
      NamedGate: int
      NamedSaved: int
      Attached: int
      NamedClaim: int
      CreationGate: int
      Publishing: int
      Replenisher: int
      CreationStale: int
      Warm: int
      SessionsCreated: int
      Claimers: int
      Slots: int
      ClaimedSlotPresent: int
      PoolTag: int
      EnsureState: int
      DemandedTag: int
      AbortDrain: int
      Finished: int }

module private FormalModel =
    let Idle = 0
    let HookWait = 1
    let EpochWait = 2
    let Admitted = 3
    let ReleaseOk = 4
    let ReleaseCanceled = 5
    let ReleaseTimeout = 6
    let ReleaseAborted = 7
    let ReleaseInvalidCwd = 8
    let DoneOk = 9
    let DoneCanceled = 10
    let DoneTimeout = 11
    let DoneAborted = 12
    let DoneInvalidCwd = 13
    let DoneNested = 14
    let ClaimWait = 15
    let FileWaiter = 4
    let NoToken = 0
    let ReadToken = 1
    let WriteToken = 2
    let NamedTurn = 1
    let NestedTurn = 2
    let TurnCount = 3
    let BudgetInf = 0
    let BudgetFull = 1
    let BudgetShared = 2
    let TargetWarm = 2
    let MaxSessions = 4
    let TagBuiltin = 0
    let TagFileV1 = 1
    let TagFileV2 = 2
    let EpochMarker = "FSION_FORMAL_EPOCH"
    let RelativeSource = "specs/quint/reactor.qnt"
    let epochOf (turn: int) = if turn <= 1 then 1 else 2
    let rec parseValue (element: JsonElement) : ItfValue =
        match element.ValueKind with
        | JsonValueKind.True -> Bool true
        | JsonValueKind.False -> Bool false
        | JsonValueKind.String -> Text(element.GetString())
        | JsonValueKind.Array -> Values [ for item in element.EnumerateArray() -> parseValue item ]
        | JsonValueKind.Object ->
            let mutable bigint = Unchecked.defaultof<JsonElement>
            let mutable map = Unchecked.defaultof<JsonElement>
            if element.TryGetProperty("#bigint", &bigint) then
                Int(Int64.Parse(bigint.GetString()))
            elif element.TryGetProperty("#map", &map) then
                Pairs
                    [ for pair in map.EnumerateArray() ->
                          let items = pair.EnumerateArray() |> Seq.toArray
                          parseValue items.[0], parseValue items.[1] ]
            else
                Record(Map.ofSeq [ for property in element.EnumerateObject() -> property.Name, parseValue property.Value ])
        | kind -> failwithf "unsupported ITF value kind: %A" kind
    let recordOf (value: ItfValue) (context: string) : Map<string, ItfValue> =
        match value with
        | Record entries -> entries
        | _ -> failwithf "%s is not an ITF record" context
    let stateOf (entries: Map<string, ItfValue>) : ModelState =
        let number (name: string) =
            match entries.TryFind name with
            | Some(Int value) -> int value
            | Some other -> failwithf "ITF field %s is not an integer: %A" name other
            | None -> failwithf "ITF state is missing the field %s" name
        let mapping (name: string) =
            match entries.TryFind name with
            | Some(Pairs pairs) ->
                pairs
                |> List.map (fun (key, value) ->
                    match key, value with
                    | Int key, Int value -> int key, int value
                    | _ -> failwithf "ITF field %s is not an int -> int map" name)
                |> List.sortBy fst
                |> fun sorted ->
                    let expectedKeys = [ 0 .. TurnCount - 1 ]
                    let actualKeys = sorted |> List.map fst
                    if actualKeys <> expectedKeys then
                        failwithf "ITF field %s has keys %A, expected %A" name actualKeys expectedKeys
                    sorted |> List.map snd
            | Some other -> failwithf "ITF field %s is not a map: %A" name other
            | None -> failwithf "ITF state is missing the field %s" name
        let listing (name: string) =
            match entries.TryFind name with
            | Some(Values values) ->
                values
                |> List.map (function
                    | Int value -> int value
                    | other -> failwithf "ITF list %s holds a non-integer: %A" name other)
            | Some other -> failwithf "ITF field %s is not a list: %A" name other
            | None -> failwithf "ITF state is missing the field %s" name
        { HookReaders = number "hookReaders"
          HookWriter = number "hookWriter"
          ActiveRuns = number "activeRuns"
          ActiveEpoch = number "activeEpoch"
          FilePrelude = number "filePrelude"
          Queue = listing "queue"
          Wedged = number "wedged"
          Status = mapping "status"
          Token = mapping "token"
          Budget = mapping "budget"
          NamedGate = number "namedGate"
          NamedSaved = number "namedSaved"
          Attached = number "attached"
          NamedClaim = number "namedClaim"
          CreationGate = number "creationGate"
          Publishing = number "publishing"
          Replenisher = number "replenisher"
          CreationStale = number "creationStale"
          Warm = number "warm"
          SessionsCreated = number "sessionsCreated"
          Claimers = number "claimers"
          Slots = number "slots"
          ClaimedSlotPresent = number "claimedSlotPresent"
          PoolTag = number "poolTag"
          EnsureState = number "ensureState"
          DemandedTag = number "demandedTag"
          AbortDrain = number "abortDrain"
          Finished = number "finished" }
    /// The F# port of every `val` in specs/quint/reactor.qnt.
    let violations (state: ModelState) : string list =
        let status turn = state.Status.[turn]
        let token turn = state.Token.[turn]
        let budget turn = state.Budget.[turn]
        let turns = [ 0 .. TurnCount - 1 ]
        let terminal value = value >= DoneOk && value <= DoneNested
        let claiming value =
            value = ClaimWait
            || value = HookWait
            || value = EpochWait
            || value = Admitted
            || (value >= ReleaseOk && value <= ReleaseInvalidCwd)
        let admitted = turns |> List.filter (fun turn -> status turn = Admitted)
        let waiting = turns |> List.filter (fun turn -> status turn = EpochWait)
        let claimWaiting = turns |> List.filter (fun turn -> status turn = ClaimWait)
        let hookWaiting = turns |> List.filter (fun turn -> status turn = HookWait)
        let inFlight =
            turns
            |> List.filter (fun turn -> status turn >= EpochWait && status turn <= ReleaseInvalidCwd)
        let idle = turns |> List.filter (fun turn -> status turn = Idle)
        let doneTurns = turns |> List.filter (fun turn -> terminal (status turn))
        let readHolders = turns |> List.filter (fun turn -> token turn = ReadToken)
        let writeHolders = turns |> List.filter (fun turn -> token turn = WriteToken)
        let fileWaiters = state.Queue |> List.filter ((=) FileWaiter) |> List.length
        let queuedTurns = state.Queue |> List.filter ((<>) FileWaiter)
        let queueHas entry = state.Queue |> List.contains entry
        let checks =
            [ "hookMutualExclusion", (state.HookWriter = 0 || state.HookReaders = 0)
              "hookAccounting",
              (state.HookReaders = readHolders.Length
               && state.HookWriter = writeHolders.Length
               && state.HookWriter >= 0
               && state.HookWriter <= 1
               && state.HookReaders >= 0)
              "epochAccounting",
              (state.ActiveRuns = admitted.Length
               && state.ActiveRuns >= 0
               && (state.ActiveRuns <> 0 || state.ActiveEpoch = 0)
               && (state.ActiveRuns = 0 || state.ActiveEpoch <> 0)
               && admitted |> List.forall (fun turn -> epochOf turn = state.ActiveEpoch))
              "filePreludeExclusive",
              (state.FilePrelude >= 0
               && state.FilePrelude <= 1
               && (state.FilePrelude = 0 || state.ActiveRuns = 0)
               && (state.FilePrelude = 0 || state.Claimers >= 1)
               && (state.FilePrelude = 0 || claimWaiting.Length = 1 || state.Replenisher = 1))
              "queueAccounting",
              (state.Queue.Length = waiting.Length + fileWaiters
               && state.Queue.Length - fileWaiters = waiting.Length
               && waiting |> List.forall (fun turn -> state.Queue |> List.filter ((=) turn) |> List.length = 1)
               && fileWaiters <= 1
               && queuedTurns |> List.forall (fun turn -> status turn = EpochWait)
               && queuedTurns |> List.forall (fun turn -> token turn <> 0)
               && (fileWaiters = 0
                   || (state.Claimers >= 1
                       && state.Wedged = 0
                       && state.CreationGate = 0
                       && state.FilePrelude = 0
                       && claimWaiting.Length = 1)))
              "inFlightHoldsToken", (inFlight |> List.forall (fun turn -> token turn <> 0))
              "doneHoldsNoClaim",
              (doneTurns |> List.forall (fun turn -> token turn = 0)
               && doneTurns |> List.forall (fun turn -> not (queueHas turn))
               && doneTurns.Length + inFlight.Length + idle.Length + hookWaiting.Length + claimWaiting.Length = TurnCount
               && turns |> List.forall (fun turn -> status turn >= 0 && status turn <= ClaimWait))
              "namedOwnership",
              (state.NamedGate >= 0
               && state.NamedGate <= 1
               && state.NamedClaim >= 0
               && state.NamedClaim <= 1
               && (state.Attached = 0 || state.HookWriter = 1)
               && (state.Attached = 0 || state.HookReaders = 0)
               && (state.Attached = 0 || state.NamedGate = 1)
               && (state.Attached = 0 || status NamedTurn = Admitted || status NamedTurn = ReleaseOk)
               && (state.Attached = 0 || status NamedTurn <> Admitted || state.ActiveRuns = 1)
               && state.Attached + state.NamedSaved <= 1
               && (state.NamedClaim = 0 || state.NamedGate = 0)
               && (state.NamedClaim = 0 || terminal (status NamedTurn)))
              "claimAccounting",
              (state.Claimers >= 0
               && state.Claimers <= TurnCount + 1
               && state.Claimers =
                  (turns |> List.filter (fun turn -> claiming (status turn)) |> List.length)
                  + state.NamedClaim
                  + state.Replenisher
               && state.CreationGate >= 0
               && state.CreationGate <= 1
               && state.Publishing >= 0
               && state.Publishing <= 1
               && state.Replenisher >= 0
               && state.Replenisher <= 1
               && (state.CreationGate = 0
                   || (state.Claimers >= 1 && state.Publishing = 0 && (claimWaiting.Length = 1 || state.Replenisher = 1)))
               && (state.Publishing = 0 || (state.Claimers >= 1 && state.Replenisher = 1))
               && (state.Publishing = 0 || state.CreationGate = 0))
              "poolAccounting",
              (state.Warm >= 0
               && state.Warm <= TargetWarm
               && state.SessionsCreated >= 0
               && state.SessionsCreated <= MaxSessions
               && state.SessionsCreated >= state.Warm + state.Claimers
               && state.Slots >= 0
               && state.Slots <= 3
               && state.ClaimedSlotPresent >= 0
               && state.ClaimedSlotPresent <= 1
               && (state.ClaimedSlotPresent = 0 || state.Slots >= 1))
              "retentionProtectsClaimers", (state.Claimers = 0 || state.ClaimedSlotPresent = 1)
              "ensureTagSound",
              (state.EnsureState >= 0
               && state.EnsureState <= 3
               && (state.EnsureState <> 2 || state.PoolTag = state.DemandedTag)
               && state.DemandedTag >= TagBuiltin
               && state.DemandedTag <= TagFileV2)
              "nestedRejectBeforeWait",
              (status NestedTurn <> DoneNested
               || (token NestedTurn = 0
                   && not (queueHas NestedTurn)
                   && budget NestedTurn = BudgetInf))
              "budgetAccounting",
              (turns |> List.forall (fun turn -> budget turn >= BudgetInf && budget turn <= BudgetShared)
               && turns
                  |> List.forall (fun turn ->
                      budget turn <> BudgetShared
                      || (status turn <> Idle && status turn <> HookWait && status turn <> ClaimWait))
               && turns
                  |> List.forall (fun turn ->
                      budget turn <> BudgetFull
                      || (status turn = HookWait
                          || status turn = ClaimWait
                          || status turn = DoneTimeout
                          || status turn = DoneCanceled
                          || status turn = DoneAborted
                          || status turn = ReleaseAborted))
               && turns
                  |> List.forall (fun turn -> status turn <> ReleaseTimeout || budget turn = BudgetShared)
               && turns |> List.forall (fun turn -> status turn <> DoneTimeout || budget turn <> BudgetInf))
              "wedgedNoWaiters", (state.Wedged = 0 || (state.Queue.IsEmpty && waiting.IsEmpty))
              "wedgedStopsAdmission", (state.Wedged = 0 || (waiting.IsEmpty && hookWaiting.IsEmpty))
              "wedgeDrainSound",
              (state.AbortDrain >= 0
               && state.AbortDrain <= 2
               && (state.AbortDrain <> 0 || state.Wedged = 0)
               && (state.AbortDrain = 0 || state.Wedged = 1)) ]
        [ for name, holds in checks do
              if not holds then
                  yield name ]
    let canonical (state: ModelState) =
        String.concat
            "/"
            ([ state.HookReaders
               state.HookWriter
               state.ActiveRuns
               state.ActiveEpoch
               state.FilePrelude
               state.Wedged
               state.NamedGate
               state.NamedSaved
               state.Attached
               state.NamedClaim
               state.CreationGate
               state.Publishing
               state.Replenisher
               state.CreationStale
               state.Warm
               state.SessionsCreated
               state.Slots
               state.ClaimedSlotPresent
               state.EnsureState
               state.AbortDrain ]
             |> List.map string)
        + "/"
        + (state.Status |> List.map string |> String.concat ",")
        + "/"
        + (state.Token |> List.map string |> String.concat ",")
        + "/"
        + (state.Budget |> List.map string |> String.concat ",")
        + "/"
        + (state.Queue |> List.map string |> String.concat ",")
    let environmentSnapshot =
        lazy
            ([ for entry in Environment.GetEnvironmentVariables() do
                   let pair = entry :?> System.Collections.DictionaryEntry
                   let key = pair.Key :?> string
                   if key.Length > 0 && key.IndexOf '=' < 0 then
                       yield key, pair.Value :?> string ]
             |> List.filter (fun (key, _) ->
                 not (String.Equals(key, EpochMarker, StringComparison.OrdinalIgnoreCase))
                 && not (String.Equals(key, ParentEndpointEnvironmentVariable, StringComparison.OrdinalIgnoreCase))
                 && not (String.Equals(key, ParentRunIdEnvironmentVariable, StringComparison.OrdinalIgnoreCase))))
    let environmentFor (epoch: int) =
        Array.append (environmentSnapshot.Force() |> Array.ofList) [| EpochMarker, string epoch |]
    let withParentTags (endpoint: string) (environment: (string * string)[]) =
        Array.append environment [| ParentEndpointEnvironmentVariable, endpoint; ParentRunIdEnvironmentVariable, "1" |]
    let require (context: string) (condition: bool) =
        if not condition then
            failwith context
    // ReaderWriterLockSlim is thread-affine, and Task.Wait can inline an unstarted task on the
    // waiting thread; dedicated threads keep every acquisition/release pair on one thread.
    let dedicated (work: unit -> bool) =
        Task.Factory.StartNew(work, TaskCreationOptions.LongRunning).Result
    let probeHooks (state: ModelState) (context: string) =
        let token = CancellationToken.None
        let write () = tryEnterHookIsolation true 500 token
        let read () = tryEnterHookIsolation false 500 token
        if state.HookWriter = 1 then
            require (context + ": write isolation must be obtainable") (write ())
            try
                Assert.False(dedicated (fun () -> tryEnterHookIsolation false 40 token), context + ": an exclusive holder must exclude readers")
                Assert.False(dedicated (fun () -> tryEnterHookIsolation true 40 token), context + ": one exclusive holder at a time")
            finally
                exitHookIsolation true
        elif state.HookReaders > 0 then
            require (context + ": read isolation must be obtainable") (read ())
            try
                Assert.False(dedicated (fun () -> tryEnterHookIsolation true 40 token), context + ": readers must exclude an exclusive holder")
                let shared =
                    dedicated (fun () ->
                        let acquired = tryEnterHookIsolation false 500 token
                        if acquired then
                            exitHookIsolation false
                        acquired)
                Assert.True(shared, context + ": reader turns must share the read side")
            finally
                exitHookIsolation false
        else
            require (context + ": idle read side") (read ())
            exitHookIsolation false
            require (context + ": idle write side") (write ())
            exitHookIsolation true
    let traceDirectory () =
        match Environment.GetEnvironmentVariable "FSION_FORMAL_TRACE_DIR" |> Option.ofObj with
        | Some directory when directory.Length > 0 -> directory
        | _ -> Path.Combine(repoRoot, "specs", "quint", "traces")
    let expectations : Map<string, ModelState list -> bool> =
        [ "epoch-overlap", (fun states -> states |> List.exists (fun state -> state.ActiveRuns = 2))
          "file-prelude", (fun states -> states |> List.exists (fun state -> state.FilePrelude = 1 && state.ActiveRuns = 0))
          "named-handlers",
          (fun states -> states |> List.exists (fun state -> state.Attached = 1 && state.HookWriter = 1))
          "abort-drain",
          (fun states ->
              states |> List.exists (fun state -> state.Wedged = 1 && state.AbortDrain = 1 && state.ActiveRuns > 0)
              && states
                 |> List.exists (fun state ->
                     state.Wedged = 1
                     && state.AbortDrain = 1
                     && state.ActiveRuns = 0
                     && state.Queue.IsEmpty
                     && state.Status |> List.forall (fun value -> value >= DoneOk && value <= DoneNested)))
          "nested-reject",
          (fun states ->
              states
              |> List.exists (fun state -> state.Status.[NestedTurn] = DoneNested && state.Budget.[NestedTurn] = BudgetInf))
          "publishing", (fun states -> states |> List.exists (fun state -> state.Publishing = 1 && state.Replenisher = 1))
          "timeout-queue",
          (fun states ->
              // The turn must be observed sitting in the gate queue with its shared budget and
              // later leave that queue through timeoutQueued (RELEASE_TIMEOUT), never hookTimeout.
              let queuedWithBudget =
                  states
                  |> List.exists (fun state ->
                      [ 0 .. TurnCount - 1 ]
                      |> List.exists (fun turn ->
                          state.Status.[turn] = EpochWait
                          && state.Budget.[turn] = BudgetShared
                          && state.Queue |> List.contains turn))
              let timedOutInQueue =
                  states
                  |> List.exists (fun state -> state.Status |> List.contains ReleaseTimeout)
              queuedWithBudget && timedOutInQueue)
          "fifo-queue",
          (fun states -> states |> List.exists (fun state -> state.Queue.Length >= 2 && state.Status.[state.Queue.Head] = EpochWait))
          "toctou-balance",
          (fun states ->
              states
              |> List.exists (fun state ->
                  state.ActiveRuns = 0 && state.Status |> List.contains DoneInvalidCwd))
          "retention", (fun states -> states |> List.exists (fun state -> state.Slots = 3 && state.Claimers > 0))
          "ensure-warm", (fun states -> states |> List.exists (fun state -> state.EnsureState = 2 && state.Warm = TargetWarm)) ]
        |> Map.ofList
    let loadTrace (path: string) : ModelState list =
        use stream = File.OpenRead path
        use document = JsonDocument.Parse stream
        let root = document.RootElement
        let mutable meta = Unchecked.defaultof<JsonElement>
        require (path + ": missing #meta") (root.TryGetProperty("#meta", &meta))
        let mutable format = Unchecked.defaultof<JsonElement>
        let mutable source = Unchecked.defaultof<JsonElement>
        require (path + ": missing #meta.format") (meta.TryGetProperty("format", &format))
        require (path + ": missing #meta.source") (meta.TryGetProperty("source", &source))
        require (path + ": not an ITF trace") (format.GetString() = "ITF")
        require
            (path + ": #meta.source must be the repo-relative spec path")
            (source.GetString() = RelativeSource)
        let mutable states = Unchecked.defaultof<JsonElement>
        require (path + ": missing states") (root.TryGetProperty("states", &states))
        let parsed =
            [ for entry in states.EnumerateArray() do
                  let mutable state = Unchecked.defaultof<JsonElement>
                  require (path + ": state without st") (entry.TryGetProperty("st", &state))
                  yield stateOf (recordOf (parseValue state) (path + " st")) ]
        require (path + ": empty trace") (not parsed.IsEmpty)
        parsed
    // ------------------------------------------------------------ gate replay
    type WaiterMode =
        | WaiterAdmit
        | WaiterCancel
        | WaiterTimeout
        | WaiterAbort
    type GateReplay(traceName: string) =
        let directory = Directory.GetCurrentDirectory()
        let missing = Path.Combine(Path.GetTempPath(), "fsion-formal-missing-" + Guid.NewGuid().ToString("N"))
        let endpoint = "fsion-formal-" + Guid.NewGuid().ToString("N")
        let gate = ProcessStateGate(endpoint)
        let queued = Dictionary<int, Task<bool> * CancellationTokenSource * WaiterMode>()
        let mutable heldRuns = 0
        let mutable fileHeld = false
        let mutable fileTask: Task option = None
        let mutable disposed = false
        let waitTask (task: Task<bool>) (context: string) : bool =
            let settled =
                try
                    task.Wait 15000
                with :? AggregateException ->
                    true

            if not settled then
                failwithf "%s: the replayed gate waiter did not settle" context
            if task.IsFaulted then
                let inner = task.Exception.InnerException
                if inner :? OperationCanceledException then
                    failwithf "%s: waiter was canceled instead of admitted" context
                else
                    failwithf "%s: waiter failed: %s" context inner.Message
            task.Result
        let awaitFault (task: Task<bool>) (context: string) =
            try
                task.Wait 15000 |> ignore
            with :? AggregateException ->
                ()
            if not (task.IsFaulted && (task.Exception.InnerException :? OperationCanceledException)) then
                failwithf "%s: the waiter must be canceled by the wedge" context
        let startWaiter (context: string) (turn: int) (mode: WaiterMode) =
            let enqueued = new ManualResetEventSlim(false)
            let cts = new CancellationTokenSource()
            let task =
                Task.Factory.StartNew(
                    (fun () ->
                        gate.EnterQueued(
                            directory,
                            environmentFor (epochOf turn),
                            (mode = WaiterTimeout),
                            (if mode = WaiterTimeout then 750 else 0),
                            cts.Token,
                            (fun () -> enqueued.Set())
                        )),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            queued.[turn] <- (task, cts, mode)
            require (sprintf "%s: turn %d must join the FIFO queue" context turn) (enqueued.Wait 10000)
        let startFileWaiter () =
            let enqueued = new ManualResetEventSlim(false)
            let task =
                Task.Factory.StartNew(
                    (fun () -> gate.EnterFilePreludeBlockingQueued(fun () -> enqueued.Set())),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            fileTask <- Some task
            require "the file-prelude waiter must join the FIFO queue" (enqueued.Wait 10000)
        let nextOutcome (trace: ModelState list) (index: int) (turn: int) : WaiterMode =
            trace
            |> List.skip (index + 1)
            |> List.tryPick (fun state ->
                let value = state.Status.[turn]
                if value = EpochWait then
                    None
                else
                    Some(
                        if value = Admitted then WaiterAdmit
                        elif value = ReleaseCanceled then WaiterCancel
                        elif value = ReleaseTimeout then WaiterTimeout
                        else WaiterAbort
                    ))
            |> Option.defaultValue WaiterAbort
        let assertHeld (context: string) (state: ModelState) =
            if heldRuns <> state.ActiveRuns then
                failwithf "%s: real gate holds %d runs, the model declares %d" context heldRuns state.ActiveRuns
        member _.Apply (trace: ModelState list) (index: int) (previous: ModelState option) (current: ModelState) =
            let context = sprintf "trace state %d" index
            match previous with
            | None ->
                require (context + ": initial gate must be quiet") (gate.IsQuiet 0L)
            | Some before ->
                if before.Wedged = 0 && current.Wedged = 1 then
                    gate.AbortWedged()
                    for KeyValue(turn, (task, _, _)) in queued |> Seq.toArray do
                        awaitFault task (sprintf "%s turn %d" context turn)
                    queued.Clear()
                    match fileTask with
                    | Some task ->
                        try
                            task.Wait 15000 |> ignore
                        with :? AggregateException ->
                            ()
                        if not (task.IsFaulted && (task.Exception.InnerException :? OperationCanceledException)) then
                            failwithf "%s: the blocked file-prelude claimer must be canceled" context
                        fileTask <- None
                    | None -> ()
                if before.FilePrelude = 1 && current.FilePrelude = 0 then
                    gate.ExitFilePrelude()
                    fileHeld <- false
                // File waiters are enqueued before the prelude transition is observable.
                if
                    (before.Queue |> List.contains FileWaiter) = false
                    && (current.Queue |> List.contains FileWaiter)
                    && fileTask.IsNone
                then
                    startFileWaiter ()
                for turn in [ 0 .. TurnCount - 1 ] do
                    let oldStatus = before.Status.[turn]
                    let newStatus = current.Status.[turn]
                    if oldStatus <> newStatus then
                        if newStatus = EpochWait then
                            startWaiter context turn (nextOutcome trace index turn)
                        elif newStatus = Admitted && oldStatus = HookWait then
                            require
                                (sprintf "%s: direct gate entry must succeed" context)
                                (gate.Enter(directory, environmentFor (epochOf turn), false, Timeout.Infinite, CancellationToken.None))
                            heldRuns <- heldRuns + 1
                        elif newStatus = Admitted && oldStatus = EpochWait then
                            match queued.TryGetValue turn with
                            | true, (task, _, _) ->
                                require
                                    (context + ": queued waiter must be admitted")
                                    (waitTask task (sprintf "%s turn %d" context turn))
                                heldRuns <- heldRuns + 1
                                queued.Remove turn |> ignore
                            | _ -> failwithf "%s: admitted turn %d has no real waiter" context turn
                        elif newStatus = ReleaseCanceled then
                            match queued.TryGetValue turn with
                            | true, (task, cts, _) ->
                                cts.Cancel()
                                awaitFault task (sprintf "%s turn %d" context turn)
                                queued.Remove turn |> ignore
                            | _ -> failwithf "%s: canceled turn %d has no real waiter" context turn
                        elif newStatus = ReleaseTimeout then
                            match queued.TryGetValue turn with
                            | true, (task, _, mode) ->
                                require (sprintf "%s: turn %d is not a timeout waiter" context turn) (mode = WaiterTimeout)
                                if waitTask task (sprintf "%s turn %d" context turn) then
                                    failwithf "%s: a timing-out waiter must never enter" context
                                queued.Remove turn |> ignore
                            | _ -> failwithf "%s: timed-out turn %d has no real waiter" context turn
                        elif newStatus = ReleaseAborted && before.Wedged = 1 then
                            match queued.TryGetValue turn with
                            | true, (task, _, _) ->
                                awaitFault task (sprintf "%s turn %d" context turn)
                                queued.Remove turn |> ignore
                            | _ -> ()
                        elif newStatus = ReleaseInvalidCwd then
                            let thrown =
                                Assert.Throws<InvalidWorkingDirectoryException>(fun () ->
                                    gate.Enter(missing, environmentFor (epochOf turn), false, Timeout.Infinite, CancellationToken.None)
                                    |> ignore)
                            Assert.Equal(missing, thrown.Directory)
                        elif newStatus = ReleaseOk then
                            gate.Exit()
                            heldRuns <- heldRuns - 1
                        else
                            ()
                if before.FilePrelude = 0 && current.FilePrelude = 1 then
                    match fileTask with
                    | Some task ->
                        try
                            task.Wait 15000 |> ignore
                        with :? AggregateException ->
                            ()
                        if task.IsFaulted then
                            failwithf "%s: the file-prelude waiter failed: %s" context task.Exception.InnerException.Message
                        fileTask <- None
                    | None ->
                        require
                            (context + ": file prelude must be obtainable")
                            (gate.TryEnterFilePrelude())
                    fileHeld <- true
            assertHeld context current
            // A queued waiter may be admitted by the real gate as soon as the blocking run
            // exits, ahead of the model's next step; the reverse direction (a busy gate while
            // the model is idle) must never happen.
            if current.ActiveRuns = 0 && current.FilePrelude = 0 && current.Queue.IsEmpty then
                require (context + ": the real gate must be quiet") (gate.IsQuiet 0L)

            if current.ActiveRuns > 0 || current.FilePrelude = 1 then
                require (context + ": the real gate must hold a claim") (not (gate.CanEnterFilePreludeNow()))
            if current.ActiveRuns > 0 then
                let activeEpoch =
                    current.Status
                    |> List.indexed
                    |> List.find (fun (_, value) -> value = Admitted)
                    |> fst
                    |> epochOf
                let otherEpoch = if activeEpoch = 1 then 2 else 1
                require
                    (context + ": a conflicting nested call must be detected")
                    (gate.IsNestedConflict(directory, withParentTags endpoint (environmentFor otherEpoch)))
                require
                    (context + ": a same-epoch nested call is not a conflict")
                    (not (gate.IsNestedConflict(directory, withParentTags endpoint (environmentFor activeEpoch))))
        interface IDisposable with
            member _.Dispose() =
                if not disposed then
                    disposed <- true
                    gate.AbortWedged()
                    for KeyValue(_, (task, cts, _)) in queued do
                        cts.Cancel()
                        try
                            task.Wait 5000 |> ignore
                        with :? AggregateException ->
                            ()
                        // A waiter that won the admission race before the wedge still holds a
                        // run the trace never accounted for; release it before the quiet check.
                        if task.IsCompletedSuccessfully && task.Result then
                            gate.Exit()
                    queued.Clear()
                    match fileTask with
                    | Some task ->
                        try
                            task.Wait 5000 |> ignore
                        with :? AggregateException ->
                            ()
                    | None -> ()
                    if fileHeld then
                        gate.ExitFilePrelude()
                        fileHeld <- false
                    while heldRuns > 0 do
                        gate.Exit()
                        heldRuns <- heldRuns - 1
                    let deadline = Environment.TickCount64 + 5000L
                    while not (gate.IsQuiet 0L) && Environment.TickCount64 < deadline do
                        Thread.Sleep 5
                    Assert.True(
                        gate.IsQuiet 0L,
                        traceName + ": every replayed claim must be released (canEnter=" + string (gate.CanEnterFilePreludeNow()) + ")"
                    )
    let replayGate (_name: string) (trace: ModelState list) =
        use replay = new GateReplay(_name)
        let mutable previous = None
        for index, state in List.indexed trace do
            replay.Apply trace index previous state
            previous <- Some state
    // ------------------------------------------------ named-session conformance
    let probeNamedGate (state: ModelState) (context: string) =
        let entry = NamedSessionEntry()
        if state.NamedGate = 1 then
            require (context + ": named turn gate") (entry.Gate.Wait 0)
            try
                Assert.False(entry.Gate.Wait 0, context + ": one named session admits one turn at a time")
            finally
                entry.Gate.Release() |> ignore
        else
            Assert.True(entry.Gate.Wait 0, context + ": an idle named session admits its turn")
            entry.Gate.Release() |> ignore
    /// Replays NamedSessionEntry SavedHandlers re-attachment through the real GlobalHooks registry.
    let probeSavedHandlers () =
        let entry = NamedSessionEntry()
        let site = "ProcessExit"
        let handler = EventHandler(fun _ _ -> ())
        let saved = { Entries = [| site, [| handler :> Delegate |] |] }
        let countAttached () =
            handlersOf site (snapshot ()) |> Array.filter ((=) handler) |> Array.length
        let failIfAttached (expected: int) (context: string) =
            let actual = countAttached ()
            if actual <> expected then
                failwithf "%s: attached saved handlers = %d, expected %d" context actual expected
        entry.SavedHandlers <- Some saved
        failIfAttached 0 "before the turn"
        try
            match entry.SavedHandlers with
            | Some hooks ->
                add hooks
                entry.SavedHandlers <- None
            | None -> failwith "the named session lost its saved handlers"
            failIfAttached 1 "saved handlers must be re-attached at turn start"
            remove saved
            entry.SavedHandlers <- Some saved
            failIfAttached 0 "saved handlers must be detached at turn end"
            match entry.SavedHandlers with
            | Some hooks ->
                add hooks
                entry.SavedHandlers <- None
            | None -> failwith "the re-saved handlers were lost"
            failIfAttached 1 "a second turn must re-attach exactly one delegate"
        finally
            remove saved
            failIfAttached 0 "finally must detach the replayed handler"
[<Collection("Serial")>]

type FormalTraceReplayTests() =

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Model safety invariants hold on every generated ITF state``() =
        let traces = Directory.GetFiles(FormalModel.traceDirectory (), "*.itf.json") |> Array.sort
        Assert.NotEmpty traces
        let probedHooks = HashSet<string>()
        let probedNamed = HashSet<string>()
        let uniqueStates = HashSet<string>()
        let mutable states = 0
        let seenNames = HashSet<string>(StringComparer.Ordinal)
        for path in traces do
            let name = Path.GetFileName(path).Replace(".itf.json", String.Empty)
            seenNames.Add name |> ignore
            let trace = FormalModel.loadTrace path
            match FormalModel.expectations.TryFind name with
            | Some observation ->
                Assert.True(observation trace, sprintf "%s never reaches its registered observation" name)
            | None -> failwithf "no observation expectation is registered for %s" name
            for index, state in List.indexed trace do
                states <- states + 1
                let violated = FormalModel.violations state
                Assert.True(
                    violated.IsEmpty,
                    sprintf "%s state %d violates %s" name index (String.Join(", ", violated))
                )
                if uniqueStates.Add(FormalModel.canonical state) then
                    let context = sprintf "%s#%d" name index
                    if probedHooks.Add(sprintf "%A" (state.HookReaders, state.HookWriter)) then
                        FormalModel.probeHooks state context
                    if probedNamed.Add(sprintf "%A" (state.NamedGate, state.NamedClaim)) then
                        FormalModel.probeNamedGate state context
            FormalModel.replayGate name trace
        Assert.True(seenNames.Contains "named-handlers", "missing expected ITF trace named-handlers.itf.json")
        FormalModel.probeSavedHandlers ()
        Assert.True(states >= 100, sprintf "the trace corpus only holds %d states" states)
        Assert.True(uniqueStates.Count >= 50, sprintf "the trace corpus only holds %d distinct states" uniqueStates.Count)
        for KeyValue(expectedName, _) in FormalModel.expectations do
            Assert.True(seenNames.Contains expectedName, sprintf "missing expected ITF trace %s.itf.json" expectedName)

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Trace sources are repo relative and carry no host paths``() =
        let traces = Directory.GetFiles(FormalModel.traceDirectory (), "*.itf.json")
        for path in traces do
            let text = File.ReadAllText path
            use document = JsonDocument.Parse text
            let source = document.RootElement.GetProperty("#meta").GetProperty("source").GetString()
            Assert.Equal("specs/quint/reactor.qnt", source)
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, "(?<![A-Za-z])[A-Za-z]:[\\\\/]"), path + ": absolute host path leaked into the trace")
        Assert.NotEmpty traces

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``SessionPool drives publish claim ensure supersession and eviction``() =
        let traces = Directory.GetFiles(FormalModel.traceDirectory (), "*.itf.json")
        if traces.Length = 0 then
            failwith "run dotnet fsi build.fsx -- formal before the pool conformance replay"
        use creationGate = new SemaphoreSlim(1, 1)
        let processState = ProcessStateGate("fsion-formal-pool-" + Guid.NewGuid().ToString("N"))
        let snapshot = captureGlobalState()
        let cleaner = SessionCleaner(creationGate, processState, snapshot, (fun () -> true), 0.0, ignore)
        let pool = SessionPool(Spec.Builtin, 1, false, None, creationGate, processState, cleaner, ref 0, ignore)
        pool.StartBackgroundReplenisher()
        let waitUntil (context: string) (condition: unit -> bool) =
            let deadline = Environment.TickCount64 + 60000L
            while not (condition ()) && Environment.TickCount64 < deadline do
                Thread.Sleep 10
            Assert.True(condition (), context)
        let preludePath = Path.Combine(Path.GetTempPath(), "fsion-formal-prelude-" + Guid.NewGuid().ToString("N") + ".fsx")
        let secondPath = Path.Combine(Path.GetTempPath(), "fsion-formal-prelude-" + Guid.NewGuid().ToString("N") + ".fsx")
        try
            // EnsureWarm drives creationGate, the file-prelude fallback and the Publishing handoff.
            pool.EnsureWarm Spec.Builtin
            Assert.True(pool.IsWarm, "EnsureWarm must leave the builtin pool warm")
            Assert.True(pool.PoolCount() >= 1, "the warm session must be visible in the pool")
            // Claim takes the warm session and Release hands it to the cleaner; the replenisher refills.
            let claimed = pool.Claim(Spec.Builtin, CancellationToken.None)
            match claimed.Prelude with
            | Tag.Builtin -> ()
            | other -> failwithf "the claimed session must carry the builtin tag, found %A" other
            cleaner.Release claimed
            pool.SignalReplenish()
            waitUntil "the replenisher must republish a warm session after a claim" (fun () -> pool.IsWarm)
            // A held file prelude cannot warm; a disk change must fail fast, then warm on retry.
            File.WriteAllText(preludePath, "let formalPrelude = 1\n")
            Assert.True(processState.TryEnterFilePrelude(), "the test must hold the file prelude for the supersession race")
            let filePrelude = Spec.File preludePath
            let warmup = Task.Run(fun () -> pool.EnsureWarm filePrelude)
            Thread.Sleep 400
            File.WriteAllText(preludePath, "let formalPrelude = 2\n")
            let failed =
                try
                    warmup.Wait 30000 |> ignore
                    false
                with :? AggregateException as ex ->
                    ex.InnerExceptions
                    |> Seq.exists (fun inner -> inner.Message.Contains("configured prelude changed", StringComparison.Ordinal))
            Assert.True(failed, "EnsureWarm must fail fast when the disk prelude tag changes during warmup")
            processState.ExitFilePrelude()
            pool.EnsureWarm filePrelude
            Assert.True(pool.IsWarm, "the retried EnsureWarm must warm the new file prelude tag")
            // Three activations with no claims must trim to two retained slots.
            File.WriteAllText(secondPath, "let formalPrelude = 3\n")
            pool.ActivateSpec Spec.Builtin |> ignore
            pool.ActivateSpec filePrelude |> ignore
            pool.ActivateSpec(Spec.File secondPath) |> ignore
            Assert.Equal(2, pool.RetainedSlotCount)
            pool.EnsureWarm(Spec.File secondPath)
            Assert.Equal(2, pool.RetainedSlotCount)
            Assert.True(pool.IsWarm, "the newest spec must warm after the two-slot eviction")
        finally
            processState.AbortWedged()
            cleaner.DrainBlocking()
            for path in [ preludePath; secondPath ] do
                if File.Exists path then
                    File.Delete path

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``InvalidWorkingDirectory leaves waiters and active runs balanced``() =
        let directory = Directory.GetCurrentDirectory()
        let missing = Path.Combine(Path.GetTempPath(), "fsion-formal-missing-" + Guid.NewGuid().ToString("N"))
        let gate = ProcessStateGate("fsion-formal-cwd-" + Guid.NewGuid().ToString("N"))
        let environment = FormalModel.environmentFor 1
        try
            let raised =
                Assert.Throws<InvalidWorkingDirectoryException>(fun () ->
                    gate.Enter(missing, environment, false, Timeout.Infinite, CancellationToken.None) |> ignore)
            Assert.Equal(missing, raised.Directory)
            Assert.True(gate.IsQuiet 0L, "a failed applyRunEnvironment must not retain a gate claim")
            Assert.True(gate.CanEnterFilePreludeNow())
            Assert.True(gate.Enter(directory, environment, true, 500, CancellationToken.None))
            gate.Exit()
            Assert.True(gate.IsQuiet 0L)
        finally
            gate.AbortWedged()

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Queued cancellation cannot be admitted by a stale wake-up``() =
        let directory = Directory.GetCurrentDirectory()
        let gate = ProcessStateGate("fsion-formal-cancel-" + Guid.NewGuid().ToString("N"))
        let environmentA = FormalModel.environmentFor 1
        let environmentB = FormalModel.environmentFor 2
        use cancellation = new CancellationTokenSource()
        let enteredB = ref false
        let mutable a1Held = false
        let mutable a2Held = false
        let mutable waiterB: Task option = None
        let mutable queued = None
        let mutable a2Released = false
        try
            Assert.True(gate.Enter(directory, environmentA, true, 500, CancellationToken.None))
            a1Held <- true
            // Launch B only after A holds the epoch, then prove B actually joined the FIFO queue.
            let bEnqueued = new ManualResetEventSlim(false)
            let b =
                Task.Run(fun () ->
                    try
                        if
                            gate.EnterQueued(
                                directory,
                                environmentB,
                                false,
                                Timeout.Infinite,
                                cancellation.Token,
                                (fun () -> bEnqueued.Set())
                            )
                        then
                            enteredB.Value <- true
                            gate.Exit()
                    with :? OperationCanceledException ->
                        ())
            waiterB <- Some b
            FormalModel.require "the incompatible waiter must enqueue behind the blocker" (bEnqueued.Wait 5000)
            FormalModel.require "the incompatible waiter must be queued" (gate.QueuedWaiterCount >= 1)
            let a2Enqueued = new ManualResetEventSlim(false)
            let a2 =
                Task.Run(fun () ->
                    gate.EnterQueued(directory, environmentA, true, 5000, CancellationToken.None, (fun () -> a2Enqueued.Set())))
            queued <- Some a2
            FormalModel.require "the same-epoch caller must enqueue" (a2Enqueued.Wait 5000)
            FormalModel.require "the same-epoch caller must be queued" (gate.QueuedWaiterCount >= 2)
            Assert.False(a2.IsCompleted, "a same-epoch caller must queue behind an incompatible FIFO waiter")
            cancellation.Cancel()
            FormalModel.require "the canceled queued waiter must finish" (b.Wait 5000)
            Assert.False(enteredB.Value, "a canceled waiter must never be admitted")
            Assert.True(a2.Result, "the queued same-epoch caller must proceed after the incompatible waiter is canceled")
            a2Held <- true
            a2Held <- false
            a2Released <- true
            gate.Exit()
            a1Held <- false
            gate.Exit()
            Assert.True(gate.Enter(directory, environmentB, true, 500, CancellationToken.None))
            gate.Exit()
            Assert.True(gate.IsQuiet 0L)
        finally
            cancellation.Cancel()
            match queued with
            | Some task ->
                try
                    if task.Wait 5000 && task.IsCompletedSuccessfully && task.Result && not a2Held && not a2Released then
                        a2Held <- true
                with _ ->
                    ()
            | None -> ()
            if a2Held then
                gate.Exit()
            if a1Held then
                gate.Exit()
            match waiterB with
            | Some task -> task.Wait 5000 |> ignore
            | None -> ()
