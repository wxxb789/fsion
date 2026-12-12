module Fsion.Tests.FormalTraceReplayTests

// Code conformance for specs/quint/reactor.qnt: every state of a real `quint run --out-itf`
// trace is replayed against the production fsiond admission types. The model's safety
// invariants are recomputed from the trace, then the same abstract configuration is
// materialized with ProcessStateGate, GlobalHooks hook isolation, NamedSessionEntry and
// SessionPool, and the observed outcomes must match the model's allowed outcomes.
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
      NamedGate: int
      NamedSaved: int
      Attached: int
      CreationGate: int
      Publishing: int
      Warm: int
      Discarded: int
      SessionsCreated: int
      Claimers: int
      Retained: int
      PoolTag: int
      EnsureState: int
      DemandedTag: int
      Finished: int }

module private FormalModel =
    let Idle = 0
    let HookWait = 1
    let EpochWait = 2
    let Admitted = 3
    let ReleaseOk = 4
    let DoneOk = 9
    let DoneTimeout = 11
    let DoneInvalidCwd = 13
    let DoneNested = 14
    let FileWaiter = 4
    let NamedTurn = 1
    let NestedTurn = 2
    let TurnCount = 3
    let EpochMarker = "FSION_FORMAL_EPOCH"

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
          NamedGate = number "namedGate"
          NamedSaved = number "namedSaved"
          Attached = number "attached"
          CreationGate = number "creationGate"
          Publishing = number "publishing"
          Warm = number "warm"
          Discarded = number "discarded"
          SessionsCreated = number "sessionsCreated"
          Claimers = number "claimers"
          Retained = number "retained"
          PoolTag = number "poolTag"
          EnsureState = number "ensureState"
          DemandedTag = number "demandedTag"
          Finished = number "finished" }

    /// The F# port of every `val` in specs/quint/reactor.qnt.
    let violations (state: ModelState) : string list =
        let status turn = state.Status.[turn]
        let token turn = state.Token.[turn]
        let turns = [ 0 .. TurnCount - 1 ]
        let admitted = turns |> List.filter (fun turn -> status turn = Admitted)
        let waiting = turns |> List.filter (fun turn -> status turn = EpochWait)
        let inFlight = turns |> List.filter (fun turn -> status turn >= EpochWait && status turn <= 8)
        let idle = turns |> List.filter (fun turn -> status turn = Idle)
        let doneTurns = turns |> List.filter (fun turn -> status turn >= DoneOk)
        let hookWaiters = turns |> List.filter (fun turn -> status turn = HookWait)
        let readHolders = turns |> List.filter (fun turn -> token turn = 1)
        let writeHolders = turns |> List.filter (fun turn -> token turn = 2)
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
               && (state.FilePrelude = 0 || state.Claimers = 1))
              "queueAccounting",
              (state.Queue.Length = waiting.Length + fileWaiters
               && state.Queue.Length - fileWaiters = waiting.Length
               && waiting |> List.forall (fun turn -> state.Queue |> List.filter ((=) turn) |> List.length = 1)
               && fileWaiters <= 1
               && queuedTurns |> List.forall (fun turn -> status turn = EpochWait)
               && queuedTurns |> List.forall (fun turn -> token turn <> 0)
               && (not (queueHas FileWaiter) || (state.Claimers = 1 && state.FilePrelude = 0)))
              "inFlightHoldsToken", (inFlight |> List.forall (fun turn -> token turn <> 0))
              "doneHoldsNoClaim",
              (doneTurns |> List.forall (fun turn -> token turn = 0)
               && doneTurns |> List.forall (fun turn -> not (queueHas turn))
               && doneTurns.Length + inFlight.Length + idle.Length + hookWaiters.Length = TurnCount
               && turns |> List.forall (fun turn -> status turn >= 0 && status turn <= DoneNested))
              "namedOwnership",
              (state.NamedGate >= 0
               && state.NamedGate <= 1
               && (state.Attached = 0 || state.HookWriter = 1)
               && (state.Attached = 0 || state.HookReaders = 0)
               && (state.Attached = 0 || state.NamedGate = 1)
               && (state.Attached = 0 || status NamedTurn = Admitted || status NamedTurn = ReleaseOk)
               && (state.Attached = 0 || status NamedTurn <> Admitted || state.ActiveRuns = 1)
               && state.Attached + state.NamedSaved <= 1)
              "poolAccounting",
              (state.Warm >= 0
               && state.Warm <= 2
               && state.Discarded >= 0
               && state.Discarded <= 2
               && state.SessionsCreated = state.Warm + state.Discarded
               && state.SessionsCreated <= 2)
              "claimAccounting",
              (state.Claimers >= 0
               && state.Claimers <= 1
               && state.CreationGate >= 0
               && state.CreationGate <= 1
               && state.Publishing >= 0
               && state.Publishing <= 1
               && (state.CreationGate = 0 || state.Claimers = 1)
               && (state.Publishing = 0 || state.Claimers = 1)
               && (state.Publishing = 0 || state.CreationGate = 0))
              "retentionProtectsClaimers", (state.Claimers = 0 || state.Retained = 1)
              "ensureTagSound", (state.EnsureState <> 2 || state.PoolTag = state.DemandedTag)
              "nestedRejectBeforeWait",
              (status NestedTurn <> DoneNested || (token NestedTurn = 0 && not (queueHas NestedTurn)))
              "wedgedNoWaiters", (state.Wedged = 0 || (state.Queue.IsEmpty && waiting.IsEmpty))
              "wedgedStopsAdmission",
              (state.Wedged = 0 || (hookWaiters.IsEmpty && waiting.IsEmpty)) ]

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
               state.CreationGate
               state.Publishing
               state.Warm
               state.SessionsCreated
               state.Claimers
               state.Retained
               state.EnsureState ]
             |> List.map string)
        + "/"
        + (state.Status |> List.map string |> String.concat ",")
        + "/"
        + (state.Token |> List.map string |> String.concat ",")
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

    let probeGate (state: ModelState) (context: string) =
        let directory = Directory.GetCurrentDirectory()
        let endpoint = "fsion-formal-" + Guid.NewGuid().ToString("N")
        let gate = ProcessStateGate(endpoint)
        let entered = ResizeArray<unit -> unit>()
        let enter (epoch: int) (remainingMs: int) =
            gate.Enter(directory, environmentFor epoch, true, remainingMs, CancellationToken.None)

        let mutable fileHeld = false

        try
            if state.Wedged = 1 then
                gate.AbortWedged()

                Assert.ThrowsAny<OperationCanceledException>(fun () -> enter 1 40 |> ignore)
                |> ignore
            else
                let admitted = [ 0 .. TurnCount - 1 ] |> List.filter (fun turn -> state.Status.[turn] = Admitted)

                for turn in admitted do
                    require (sprintf "%s: admitted turn %d must enter" context turn) (enter (epochOf turn) 750)
                    entered.Add(fun () -> gate.Exit())

                if state.FilePrelude = 1 then
                    require (context + ": file prelude must be obtainable") (gate.TryEnterFilePrelude())
                    fileHeld <- true
                    Assert.False(gate.TryEnterFilePrelude(), context + ": a file prelude excludes another")
                    Assert.False(enter 1 40, context + ": a file prelude excludes admitted runs")
                elif state.Queue.IsEmpty then
                    let expectedFile = state.ActiveRuns = 0
                    Assert.Equal(expectedFile, gate.TryEnterFilePrelude())

                    if expectedFile then
                        gate.ExitFilePrelude()

                // The abstract queue has no real waiters here, so probe-only configurations with a
                // non-empty queue are covered by the explicit FIFO/cancellation test instead.
                if state.Queue.IsEmpty then
                    let mutable expectedRuns = state.ActiveRuns
                    let mutable expectedEpoch = state.ActiveEpoch

                    for epoch in [ 1; 2 ] do
                        let allowed = state.FilePrelude = 0 && (expectedRuns = 0 || expectedEpoch = epoch)
                        let observed = enter epoch 40
                        Assert.Equal(allowed, observed)

                        if observed then
                            expectedRuns <- expectedRuns + 1

                            if expectedRuns = 1 then
                                expectedEpoch <- epoch

                            entered.Add(fun () -> gate.Exit())

                    match admitted with
                    | [] -> ()
                    | turn :: _ ->
                        let activeEpoch = epochOf turn
                        let otherEpoch = if activeEpoch = 1 then 2 else 1

                        Assert.True(
                            gate.IsNestedConflict(directory, withParentTags endpoint (environmentFor otherEpoch)),
                            context + ": a conflicting nested call must be detected"
                        )

                        Assert.False(
                            gate.IsNestedConflict(directory, withParentTags endpoint (environmentFor activeEpoch)),
                            context + ": a same-epoch nested call is not a conflict"
                        )
        finally
            for exit in entered do
                exit ()

            if fileHeld then
                gate.ExitFilePrelude()

        Assert.True(gate.IsQuiet 0L, context + ": every replayed claim must be released")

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

    let traceDirectory () =
        match Environment.GetEnvironmentVariable "FSION_FORMAL_TRACE_DIR" |> Option.ofObj with
        | Some directory when directory.Length > 0 -> directory
        | _ -> Path.Combine(repoRoot, "specs", "quint", "traces")

    let expectations =
        [ "epoch-overlap", (fun (state: ModelState) -> state.ActiveRuns = 2)
          "file-prelude", (fun state -> state.FilePrelude = 1 && state.ActiveRuns = 0)
          "named-handlers", (fun state -> state.Attached = 1 && state.HookWriter = 1)
          "abort-drain",
          (fun state -> state.Wedged = 1 && state.ActiveRuns = 0 && state.Status |> List.forall (fun value -> value >= DoneOk))
          "nested-reject", (fun state -> state.Status.[NestedTurn] = DoneNested)
          "publishing", (fun state -> state.Publishing = 1 && state.Claimers = 1)
          "timeout-queue", (fun state -> state.Queue.IsEmpty && (state.Status |> List.contains DoneTimeout))
          "fifo-queue",
          (fun state -> state.Queue.Length >= 2 && state.Status.[state.Queue.Head] = EpochWait)
          "toctou-balance",
          (fun state -> state.ActiveRuns = 0 && (state.Status |> List.contains DoneInvalidCwd)) ]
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
            (path + ": not a reactor trace")
            (source.GetString().EndsWith("reactor.qnt", StringComparison.Ordinal))

        let mutable states = Unchecked.defaultof<JsonElement>
        require (path + ": missing states") (root.TryGetProperty("states", &states))

        let parsed =
            [ for entry in states.EnumerateArray() do
                  let mutable state = Unchecked.defaultof<JsonElement>
                  require (path + ": state without st") (entry.TryGetProperty("st", &state))
                  yield stateOf (recordOf (parseValue state) (path + " st")) ]

        require (path + ": empty trace") (not parsed.IsEmpty)
        parsed

[<Collection("Serial")>]
type FormalTraceReplayTests() =

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Model safety invariants hold on every generated ITF state``() =
        let traces = Directory.GetFiles(FormalModel.traceDirectory (), "*.itf.json") |> Array.sort
        Assert.NotEmpty traces
        let probedGate = HashSet<string>()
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
                Assert.True(trace |> List.exists observation, sprintf "%s never reaches its registered observation" name)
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

                    if
                        probedGate.Add(
                            sprintf
                                "%A"
                                (state.ActiveRuns, state.ActiveEpoch, state.FilePrelude, state.Wedged, state.Queue, state.Claimers)
                        )
                    then
                        FormalModel.probeGate state context

                    if probedHooks.Add(sprintf "%A" (state.HookReaders, state.HookWriter)) then
                        FormalModel.probeHooks state context

                    if probedNamed.Add(string state.NamedGate) then
                        FormalModel.probeNamedGate state context

        Assert.True(states >= 100, sprintf "the trace corpus only holds %d states" states)
        Assert.True(uniqueStates.Count >= 50, sprintf "the trace corpus only holds %d distinct states" uniqueStates.Count)

        for KeyValue(expectedName, _) in FormalModel.expectations do
            Assert.True(seenNames.Contains expectedName, sprintf "missing expected ITF trace %s.itf.json" expectedName)

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``SessionPool exposes the modelled target and tag surface``() =
        use creationGate = new SemaphoreSlim(1, 1)
        let processState = ProcessStateGate("fsion-formal-pool-" + Guid.NewGuid().ToString("N"))
        let snapshot = captureGlobalState()
        let cleaner = SessionCleaner(creationGate, processState, snapshot, (fun () -> true), 0.0, ignore)

        let pool =
            SessionPool(Spec.Builtin, 2, false, None, creationGate, processState, cleaner, ref 0, ignore)

        Assert.Equal(2, pool.TargetPoolSize)
        Assert.Equal(0, pool.PoolCount())
        Assert.False(pool.IsWarm)

        match pool.DesiredSpec with
        | Spec.Builtin -> ()
        | other -> failwithf "expected the builtin prelude pool, found %A" other

        match pool.ActivateSpec Spec.Builtin with
        | Tag.Builtin -> ()
        | other -> failwithf "expected the builtin tag, found %A" other

        Assert.Equal(0, pool.PoolCount())
        Assert.False(pool.IsWarm)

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
        use enqueued = new ManualResetEventSlim(false)
        let enteredB = ref false
        let mutable a1Held = false
        let mutable a2Held = false

        let waiterB =
            Task.Run(fun () ->
                try
                    enqueued.Set()

                    if gate.Enter(directory, environmentB, false, Timeout.Infinite, cancellation.Token) then
                        enteredB.Value <- true
                        gate.Exit()
                with :? OperationCanceledException ->
                    ())

        let mutable queued = None
        let mutable a2Released = false

        try
            Assert.True(gate.Enter(directory, environmentA, true, 500, CancellationToken.None))
            a1Held <- true
            FormalModel.require "the incompatible waiter must start" (enqueued.Wait 5000)
            Thread.Sleep 750

            let a2 = Task.Run(fun () -> gate.Enter(directory, environmentA, true, 5000, CancellationToken.None))
            queued <- Some a2
            Thread.Sleep 300
            Assert.False(a2.IsCompleted, "a same-epoch caller must queue behind an incompatible FIFO waiter")

            cancellation.Cancel()
            FormalModel.require "the canceled queued waiter must finish" (waiterB.Wait 5000)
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

            waiterB.Wait 5000 |> ignore
