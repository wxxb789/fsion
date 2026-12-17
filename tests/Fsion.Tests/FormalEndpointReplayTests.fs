module Fsion.Tests.FormalEndpointReplayTests
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Xunit
open Fsion
open Fsion.Ipc
open Fsion.Protocol
open Fsion.Tests.TestInfra
open Fsiond.ProcessStateGate
open Fsiond.RuntimeGuards
open Fsiond.SessionLifecycle

type private EndpointState =
    { Stage: int; ProbeFirst: int; ProbeBatch: int; BusyAttach: int; Lease: int; SpawnLease: int; Spawns: int
      LeaseExpired: int; Generation: int; HostReady: int; Owner: int; Listening: int; Socket: int
      StopCalls: int; LateStopped: int; ConnA: int; ConnB: int; PendingClosed: int; ActiveExec: int; PullDetached: int
      ExecA: int; ExecB: int; RespA: int; RespB: int
      StdinPhase: int; StdinChunks: int; LateRouted: int; LateDiscards: int; RetireCause: int; Wedged: int
      Tainted: int; Respawned: int; HardKilled: int; SiblingDrained: int; Cooperative: int; Named: int; Tombstone: int
      ClearedBy: int; ResetUsed: int; CheckedGen: int; Sweep: int; TtlDeletedGen: int
      Oneshot: int; OneshotSpawns: int; OneshotOwner: int; Batch: int
      BatchExecs: int; BatchResps: int; BatchRetries: int; BatchPolicy: int; BatchReused: int
      BatchAliveProbe: int; BatchKilledInFlight: int; RetryCause: int; RetryFrom: int
      Stream: int; StreamChunks: int; StreamTerminal: int; StreamDisconnected: int
      Finished: int }

module private EndpointModel =
    let NONE = 0
    let GEN1 = 1
    let GEN2 = 2
    let CONN_ABSENT = 0
    let CONN_IDLE = 1
    let CONN_PENDING = 2
    let CONN_INFLIGHT = 3
    let CONN_DRAINING = 4
    let CONN_RESPONDED = 5
    let CONN_CLOSED = 6
    let CONN_DONE = 7
    let EXEC_NONE = 0
    let EXEC_A = 1
    let EXEC_B = 2
    let STDIN_NONE = 0
    let STDIN_ACTIVE = 1
    let STDIN_REQUESTED = 2
    let STDIN_ROUTED = 3
    let STDIN_DETACHED = 4
    let STDIN_EXECUTED = 5
    let RETIRE_NONE = 0
    let RETIRE_WEDGED_TIMEOUT = 1
    let RETIRE_WEDGED_DISCONNECT = 2
    let RETIRE_TAINTED = 3
    let RETIRE_SHUTDOWN = 4
    let RETIRE_IDLE = 5
    let RETIRE_CRASH = 6
    let NAMED_FREE = 0
    let NAMED_CHECKED = 1
    let NAMED_ACQUIRED = 2
    let NAMED_LOST = 3
    let NAMED_RESET = 4
    let NAMED_LIVE1 = 5
    let NAMED_LIVE = 6
    let CLEAR_SHUTDOWN = 1
    let CLEAR_RESET = 2
    let CLEAR_TTL_CURRENT = 3
    let SWEEP_STALE = 1
    let SWEEP_CURRENT = 2
    let ONESHOT_OFF = 0
    let ONESHOT_COLLISION = 1
    let ONESHOT_RUNNING = 2
    let ONESHOT_SERVED = 3
    let ONESHOT_STOPPED = 4
    let ONESHOT_OWNER = 1
    let BATCH_OFF = 0
    let BATCH_SENT_FRESH = 1
    let BATCH_SENT_REUSED = 2
    let BATCH_INFLIGHT = 3
    let BATCH_DELIVERED = 4
    let BATCH_STALE_EOF = 5
    let BATCH_NO_RESPONSE = 6
    let BATCH_DEADLINE = 7
    let BATCH_NOT_DELIVERED = 8
    let BATCH_KILLED = 9
    let BATCH_RECONNECTED = 10
    let BATCH_FAILED = 11
    let BATCH_OUTCOME_UNKNOWN = 12
    let BATCH_POLICY_REPLAYABLE = 0
    let BATCH_POLICY_NON_REPLAYABLE = 1
    let RETRY_NONE = 0
    let RETRY_NOT_DELIVERED = 1
    let RETRY_REUSED_EOF = 2
    let STREAM_OFF = 0
    let STREAM_OPEN = 1
    let STREAM_CHUNKING = 2
    let STREAM_TERMINAL = 3
    let STREAM_DISCONNECTED = 4
    let STAGE_COLD = 0
    let STAGE_STREAM = 7
    let RELATIVE_SOURCE = "specs/quint/endpoint.qnt"
    let nl = Environment.NewLine

    let require (message: string) (condition: bool) =
        if not condition then failwith message

    let traceDirectory () =
        match Environment.GetEnvironmentVariable "FSION_FORMAL_ENDPOINT_TRACE_DIR" |> Option.ofObj with
        | Some directory when directory.Length > 0 -> directory
        | _ -> Path.Combine(repoRoot, "specs", "quint", "traces", "endpoint")

    let private number (entries: Map<string, JsonElement>) (name: string) =
        match entries.TryFind name with
        | Some element when element.ValueKind = JsonValueKind.Number -> element.GetInt32()
        | Some element when element.ValueKind = JsonValueKind.Object ->
            let mutable bigint = Unchecked.defaultof<JsonElement>
            if element.TryGetProperty("#bigint", &bigint) then
                Int32.Parse(bigint.GetString())
            else
                failwithf "ITF field %s is not an integer: %s" name (element.ToString())
        | Some element -> failwithf "ITF field %s is not an integer: %s" name (element.ToString())
        | None -> failwithf "ITF state is missing the field %s" name

    let private stateOf (entries: Map<string, JsonElement>) : EndpointState =
        { Stage = number entries "stage"
          ProbeFirst = number entries "probeFirst"
          ProbeBatch = number entries "probeBatch"
          BusyAttach = number entries "busyAttach"
          Lease = number entries "lease"
          SpawnLease = number entries "spawnLease"
          Spawns = number entries "spawns"
          LeaseExpired = number entries "leaseExpired"
          Generation = number entries "generation"
          HostReady = number entries "hostReady"
          Owner = number entries "owner"
          Listening = number entries "listening"
          Socket = number entries "socket"
          StopCalls = number entries "stopCalls"
          LateStopped = number entries "lateStopped"
          ConnA = number entries "connA"
          ConnB = number entries "connB"
          PendingClosed = number entries "pendingClosed"
          ActiveExec = number entries "activeExec"
          PullDetached = number entries "pullDetached"
          ExecA = number entries "execA"
          ExecB = number entries "execB"
          RespA = number entries "respA"
          RespB = number entries "respB"
          StdinPhase = number entries "stdinPhase"
          StdinChunks = number entries "stdinChunks"
          LateRouted = number entries "lateRouted"
          LateDiscards = number entries "lateDiscards"
          RetireCause = number entries "retireCause"
          Wedged = number entries "wedged"
          Tainted = number entries "tainted"
          Respawned = number entries "respawned"
          HardKilled = number entries "hardKilled"
          SiblingDrained = number entries "siblingDrained"
          Cooperative = number entries "cooperative"
          Named = number entries "named"
          Tombstone = number entries "tombstone"
          ClearedBy = number entries "clearedBy"
          ResetUsed = number entries "resetUsed"
          CheckedGen = number entries "checkedGen"
          Sweep = number entries "sweep"
          TtlDeletedGen = number entries "ttlDeletedGen"
          Oneshot = number entries "oneshot"
          OneshotSpawns = number entries "oneshotSpawns"
          OneshotOwner = number entries "oneshotOwner"
          Batch = number entries "batch"
          BatchExecs = number entries "batchExecs"
          BatchResps = number entries "batchResps"
          BatchRetries = number entries "batchRetries"
          BatchPolicy = number entries "batchPolicy"
          BatchReused = number entries "batchReused"
          BatchAliveProbe = number entries "batchAliveProbe"
          BatchKilledInFlight = number entries "batchKilledInFlight"
          RetryCause = number entries "retryCause"
          RetryFrom = number entries "retryFrom"
          Stream = number entries "stream"
          StreamChunks = number entries "streamChunks"
          StreamTerminal = number entries "streamTerminal"
          StreamDisconnected = number entries "streamDisconnected"
          Finished = number entries "finished" }

    let loadTrace (path: string) : EndpointState list =
        use document = JsonDocument.Parse(File.ReadAllText path)
        let root = document.RootElement
        let mutable meta = Unchecked.defaultof<JsonElement>
        require (path + ": missing #meta") (root.TryGetProperty("#meta", &meta))
        let mutable format = Unchecked.defaultof<JsonElement>
        let mutable source = Unchecked.defaultof<JsonElement>
        require (path + ": missing #meta.format") (meta.TryGetProperty("format", &format))
        require (path + ": missing #meta.source") (meta.TryGetProperty("source", &source))
        require (path + ": not an ITF trace") (format.GetString() = "ITF")
        require (path + ": #meta.source must be the repo-relative spec path")
            (source.GetString() = RELATIVE_SOURCE)
        let mutable states = Unchecked.defaultof<JsonElement>
        require (path + ": missing states") (root.TryGetProperty("states", &states))
        let parsed =
            [ for entry in states.EnumerateArray() do
                  let mutable state = Unchecked.defaultof<JsonElement>
                  require (path + ": state without st") (entry.TryGetProperty("st", &state))
                  yield stateOf (Map.ofSeq [ for property in state.EnumerateObject() -> property.Name, property.Value ]) ]
        require (path + ": empty trace") (not parsed.IsEmpty)
        parsed

    let isWedgedCause v = v = RETIRE_WEDGED_TIMEOUT || v = RETIRE_WEDGED_DISCONNECT

    let violations (s: EndpointState) : string list =
        [ if not (s.Owner >= NONE && s.Owner <= GEN2 && s.Listening >= NONE && s.Listening <= GEN2
                  && s.HostReady >= NONE && s.HostReady <= GEN2) then "endpointExclusive: owner bounds"
          if not (s.Listening = NONE || s.Owner = s.Listening) then "endpointExclusive: listener owner"
          if not (s.Listening = NONE || s.HostReady = s.Listening) then "endpointExclusive: bind after init"
          if not (s.Owner <> NONE || s.Listening = NONE) then "endpointExclusive: release before teardown"
          if s.PendingClosed <> 0 && (s.ConnA = CONN_PENDING || s.ConnB = CONN_PENDING) then
              "endpointExclusive: pending connection survived retirement"
          if not (s.Socket = NONE || s.Socket = s.Listening) then "endpointExclusive: socket identity"
          if not (s.LateStopped = 0 || s.Socket = GEN2) then "endpointExclusive: successor socket unlinked"
          if not (s.Spawns >= 0 && s.Spawns <= 1) then "coldStartSafe: duplicate spawn"
          if not (s.Spawns = 0 || s.SpawnLease <> NONE) then "coldStartSafe: spawn without lease"
          if not (s.Spawns = 0 || (s.ProbeFirst <> 4 && s.ProbeBatch <> 4)) then
              "coldStartSafe: security rejection spawned"
          if s.BusyAttach <> 0 && s.ProbeBatch = 0 then "coldStartSafe: busy attach without probe"
          if s.LeaseExpired <> 0 && (s.Lease = 2 || s.SpawnLease = 2) then
              "coldStartSafe: timed-out batch waiter acquired or spawned"
          if not (s.Wedged = 0 || s.Tainted = 1) then "retirementSound: wedged without taint"
          if s.SiblingDrained <> 0 && not ((s.ConnB = CONN_DONE && s.RetireCause <> RETIRE_NONE) || s.HardKilled = 1) then
              "retirementSound: drained sibling without completion"
          if isWedgedCause s.RetireCause && not (s.Wedged = 1 && s.Tainted = 1) then
              "retirementSound: wedged cause without flags"
          if s.RetireCause = RETIRE_TAINTED && not (s.Tainted = 1 && s.Wedged = 0) then
              "retirementSound: tainted cause mismatch"
          if not (s.Respawned >= 0 && s.Respawned <= 1) then "retirementSound: replacement bound"
          if s.Respawned = 1 && not (isWedgedCause s.RetireCause || s.RetireCause = RETIRE_TAINTED) then
              "retirementSound: replacement for non-retirement stop"
          if (s.RetireCause = RETIRE_SHUTDOWN || s.RetireCause = RETIRE_IDLE || s.RetireCause = RETIRE_CRASH)
             && s.Respawned <> 0 then "retirementSound: shutdown/idle/crash respawned"
          if s.Cooperative <> 0 && not (s.RetireCause = RETIRE_NONE && s.Wedged = 0 && s.Tainted = 0) then
              "retirementSound: cooperative timeout retired"
          if s.HardKilled <> 0 && s.RetireCause = RETIRE_NONE then
              "retirementSound: hard kill without retirement"
          if s.RetireCause <> RETIRE_NONE
             && (s.ConnA = CONN_IDLE || s.ConnA = CONN_RESPONDED || s.ConnA = CONN_INFLIGHT
                 || s.ConnB = CONN_IDLE || s.ConnB = CONN_RESPONDED
                 || s.ConnB = CONN_INFLIGHT) then
              "siblingClosure: sibling kept alive past retirement"
          if (s.ConnA = CONN_DRAINING || s.ConnB = CONN_DRAINING) && s.RetireCause = RETIRE_NONE then
              "siblingClosure: draining without retirement"
          if s.ActiveExec = EXEC_A && not (s.ConnA = CONN_INFLIGHT || s.ConnA = CONN_DRAINING) then
              "siblingClosure: active A lost"
          if s.ActiveExec = EXEC_B && not (s.ConnB = CONN_INFLIGHT || s.ConnB = CONN_DRAINING) then
              "siblingClosure: active B lost"
          if not (s.Tombstone >= NONE && s.Tombstone <= GEN2) then "tombstoneSound: tombstone bounds"
          if s.Named = NAMED_LIVE1 && not (s.Tombstone = GEN1 || s.ClearedBy = CLEAR_SHUTDOWN) then
              "tombstoneSound: live1 tombstone"
          if s.Named = NAMED_LIVE
             && not ((s.Tombstone = GEN2 && s.Generation = GEN2 && s.CheckedGen = GEN2)
                     || s.ClearedBy = CLEAR_SHUTDOWN) then
              "tombstoneSound: live tombstone"
          if s.Named = NAMED_LOST
             && not (s.CheckedGen <> s.Generation || s.Tombstone <> s.Generation || s.Generation = GEN1) then
              "tombstoneSound: loss tombstone"
          if s.Named = NAMED_RESET && not (s.ResetUsed = 1 && s.Tombstone = NONE) then
              "tombstoneSound: reset tombstone"
          if s.Named = NAMED_CHECKED && s.CheckedGen <> GEN1 then "tombstoneSound: checked generation"
          if s.ClearedBy = CLEAR_SHUTDOWN && s.RetireCause <> RETIRE_SHUTDOWN then
              "tombstoneSound: non-shutdown clear"
          if s.ClearedBy = CLEAR_RESET && s.ResetUsed <> 1 then "tombstoneSound: reset clear"
          if s.ClearedBy = CLEAR_TTL_CURRENT && s.TtlDeletedGen <> s.Generation then
              "tombstoneSound: TTL deleted a stale generation"
          if s.TtlDeletedGen <> NONE && s.TtlDeletedGen <> s.Generation then
              "tombstoneSound: TTL generation mismatch"
          if not (s.ActiveExec = EXEC_NONE || s.ActiveExec = EXEC_A || s.ActiveExec = EXEC_B) then
              "multiplexSound: active exec"
          if s.StdinPhase = STDIN_EXECUTED && not (s.ActiveExec = EXEC_NONE && s.PullDetached = 1) then
              "multiplexSound: Executed before detach"
          if (s.StdinPhase = STDIN_REQUESTED || s.StdinPhase = STDIN_ROUTED) && s.ActiveExec = EXEC_NONE then
              "multiplexSound: stdin routed without Execute"
          if s.LateRouted <> 0 then "multiplexSound: late chunk misrouted"
          if s.PullDetached <> 0 && not (s.StdinPhase = STDIN_DETACHED || s.StdinPhase = STDIN_EXECUTED) then
              "multiplexSound: detached phase"
          if s.ExecA < 0 || s.ExecA > 1 || s.RespA < 0 || s.RespA > 1 || s.RespA > s.ExecA then
              "multiplexSound: request A response/execution"
          if s.ExecB < 0 || s.ExecB > 1 || s.RespB < 0 || s.RespB > 1 || s.RespB > s.ExecB then
              "multiplexSound: request B response/execution"
          if not (s.OneshotSpawns >= 0 && s.OneshotSpawns <= 1) then "oneshotIsolation: spawns"
          if s.OneshotOwner = ONESHOT_OWNER
             && not (s.Listening = NONE && s.Owner = NONE) then "oneshotIsolation: private endpoint ownership"
          if s.OneshotOwner <> 0 && s.Oneshot = ONESHOT_COLLISION then "oneshotIsolation: owns collision"
          if s.Oneshot = ONESHOT_COLLISION && (s.OneshotSpawns <> 0 || s.Listening = NONE) then
              "oneshotIsolation: collision spawned or no target"
          if (s.Oneshot = ONESHOT_RUNNING || s.Oneshot = ONESHOT_SERVED || s.Oneshot = ONESHOT_STOPPED)
             && s.OneshotSpawns <> 1 then "oneshotIsolation: serving without a spawn"
          if not (s.BatchRetries >= 0 && s.BatchRetries <= 1) then "batchRetrySound: retry bound"
          if not (s.BatchReused >= 0 && s.BatchReused <= 1) then "batchRetrySound: reuse bound"
          if s.BatchExecs < 0 || s.BatchExecs > 1 + s.BatchKilledInFlight then "batchRetrySound: execution bound"
          if s.BatchResps < 0 || s.BatchResps > 1 || s.BatchResps > s.BatchExecs then
              "batchRetrySound: terminal response bound"
          if s.BatchReused <> 0 && s.BatchAliveProbe <> 1 then "batchRetrySound: reuse without alive probe"
          if
              s.BatchKilledInFlight <> 0
              && not (
                  s.BatchRetries = 1
                  || s.Batch = BATCH_KILLED
                  || s.Batch = BATCH_FAILED
                  || s.Batch = BATCH_OUTCOME_UNKNOWN
              )
          then
              "batchRetrySound: killed boundary"
          if s.RetryCause <> RETRY_NONE && s.RetryCause <> RETRY_NOT_DELIVERED && s.RetryCause <> RETRY_REUSED_EOF then
              "batchRetrySound: retry cause"
          if s.RetryCause = RETRY_REUSED_EOF
             && not (s.BatchReused = 1 && (s.RetryFrom = BATCH_KILLED || s.RetryFrom = BATCH_STALE_EOF)) then
              "batchRetrySound: stale EOF source"
          if s.RetryFrom <> BATCH_OFF && s.RetryFrom <> BATCH_KILLED && s.RetryFrom <> BATCH_STALE_EOF
             && s.RetryFrom <> BATCH_NOT_DELIVERED then "batchRetrySound: retry source"
          if s.BatchPolicy <> BATCH_POLICY_REPLAYABLE && s.BatchPolicy <> BATCH_POLICY_NON_REPLAYABLE then
              "batchOutcomeSound: policy bounds"
          if s.BatchPolicy = BATCH_POLICY_NON_REPLAYABLE && s.BatchExecs > 1 then
              "batchOutcomeSound: non-replayable item executed twice"
          if s.Batch = BATCH_OUTCOME_UNKNOWN
             && (s.BatchPolicy <> BATCH_POLICY_NON_REPLAYABLE || s.BatchRetries <> 0) then
              "batchOutcomeSound: outcomeUnknown without the non-replayable policy"
          if s.BatchPolicy = BATCH_POLICY_REPLAYABLE && s.Batch = BATCH_OUTCOME_UNKNOWN then
              "batchOutcomeSound: replayable item reported outcomeUnknown"
          if s.Stream < STREAM_OFF || s.Stream > STREAM_DISCONNECTED then "streamSound: stream state bounds"
          if s.StreamChunks < 0 || s.StreamChunks > 2 then "streamSound: chunk bound"
          if s.StreamTerminal < 0 || s.StreamTerminal > 1 then "streamSound: terminal bound"
          if s.StreamDisconnected < 0 || s.StreamDisconnected > 1 then "streamSound: disconnect bound"
          if s.StreamChunks > 0 && s.Stream = STREAM_OFF then "streamSound: chunk before start"
          if s.Stream = STREAM_OPEN && s.StreamChunks <> 0 then "streamSound: open with chunks"
          if s.Stream = STREAM_TERMINAL && s.StreamTerminal <> 1 then "streamSound: terminal state"
          if s.StreamTerminal = 1 && s.Stream <> STREAM_TERMINAL then "streamSound: terminal flag"
          if s.Stream = STREAM_DISCONNECTED && s.StreamDisconnected <> 1 then "streamSound: disconnect state"
          if s.StreamDisconnected = 1 && s.Stream <> STREAM_DISCONNECTED then "streamSound: disconnect flag"
          if s.StreamTerminal = 1 && s.StreamDisconnected = 1 then "streamSound: terminal after disconnect"
          if s.Stream = STREAM_TERMINAL && s.StreamChunks > 2 then "streamSound: terminal chunks" ]

    let anyState (predicate: EndpointState -> bool) (states: EndpointState list) = List.exists predicate states
    let lastState (predicate: EndpointState -> bool) (states: EndpointState list) = predicate (List.last states)
    let anyTransition (predicate: EndpointState -> EndpointState -> bool) (states: EndpointState list) =
        states |> List.pairwise |> List.exists (fun (before, after) -> predicate before after)

    let expectations : Map<string, EndpointState list -> bool> =
        [ "cold-start-lease", (fun states ->
              anyTransition (fun before after -> before.Lease = 0 && after.Lease <> 0) states
              && anyState (fun s -> s.Lease <> 0 && s.Spawns = 1 && s.SpawnLease = s.Lease) states)
          "busy-attach", (fun states ->
              anyState (fun s -> s.BusyAttach = 1 && s.ProbeBatch = 2 && s.Listening = GEN1 && s.Spawns = 1) states
              && anyTransition (fun before after -> before.ProbeBatch = 2 && after.ProbeBatch = 3 && after.BusyAttach = 1) states
              && lastState (fun s -> s.ProbeBatch = 3 && s.Listening = GEN1) states
              && not (anyState (fun s -> s.Spawns > 1) states))
          "endpoint-owner", (fun states ->
              anyTransition (fun before after -> before.Listening = NONE && after.Listening = GEN1 && after.HostReady = GEN1) states
              && lastState (fun s -> s.Owner = GEN1 && s.Listening = GEN1 && s.HostReady = GEN1 && s.Socket = GEN1) states)
          "retirement-pending", (fun states ->
              anyState (fun s -> s.RetireCause = RETIRE_NONE && s.ConnB = CONN_PENDING) states
              && anyTransition (fun before after ->
                  before.ConnB = CONN_PENDING
                  && after.ConnB = CONN_CLOSED
                  && after.RespB = 0 && after.PendingClosed = 1) states
              && lastState (fun s -> s.RetireCause <> RETIRE_NONE && s.ConnB = CONN_CLOSED
                                      && s.RespB = 0 && s.PendingClosed = 1) states)
          "sibling-idle-closed", (fun states ->
              anyState (fun s -> s.RetireCause = RETIRE_NONE
                                 && (s.ConnA = CONN_IDLE || s.ConnA = CONN_RESPONDED
                                     || s.ConnB = CONN_IDLE || s.ConnB = CONN_RESPONDED)) states
              && anyTransition (fun before after ->
                  before.RetireCause = RETIRE_NONE
                  && (isWedgedCause after.RetireCause || after.RetireCause = RETIRE_TAINTED)
                  && (((before.ConnB = CONN_IDLE || before.ConnB = CONN_RESPONDED) && after.ConnB = CONN_CLOSED)
                      || ((before.ConnA = CONN_IDLE || before.ConnA = CONN_RESPONDED) && after.ConnA = CONN_CLOSED))) states
              && lastState (fun s ->
                  (isWedgedCause s.RetireCause || s.RetireCause = RETIRE_TAINTED)
                  && s.ConnA = CONN_CLOSED && s.ConnB = CONN_CLOSED && s.SiblingDrained = 0) states)
          "sibling-draining", (fun states ->
              anyState (fun s -> s.RetireCause = RETIRE_NONE && s.ConnB = CONN_INFLIGHT) states
              && lastState (fun s -> s.RetireCause <> RETIRE_NONE && s.ConnB = CONN_DRAINING) states)
          "sibling-drained", (fun states ->
              anyState (fun s -> s.ConnB = CONN_DRAINING) states
              && lastState (fun s -> s.SiblingDrained = 1 && s.ConnB = CONN_DONE && s.ActiveExec = EXEC_NONE && s.RespB = 1) states)
          "wedge-timeout", (fun states ->
              anyState (fun s -> (s.ConnA = CONN_INFLIGHT || s.ConnB = CONN_INFLIGHT) && s.PullDetached = 1) states
              && lastState (fun s -> s.RetireCause = RETIRE_WEDGED_TIMEOUT && s.Wedged = 1 && s.Tainted = 1) states)
          "wedge-disconnect", (fun states ->
              anyState (fun s -> (s.ConnA = CONN_INFLIGHT || s.ConnB = CONN_INFLIGHT) && s.PullDetached = 1) states
              && lastState (fun s -> s.RetireCause = RETIRE_WEDGED_DISCONNECT && s.Wedged = 1 && s.Tainted = 1) states)
          "tainted-drain", (fun states ->
              anyState (fun s -> s.ConnA = CONN_INFLIGHT || s.ConnB = CONN_INFLIGHT) states
              && lastState (fun s -> s.RetireCause = RETIRE_TAINTED && s.Tainted = 1 && s.Wedged = 0 && s.Respawned = 1) states)
          "cooperative-timeout", (fun states ->
              anyState (fun s -> s.ActiveExec <> EXEC_NONE && s.PullDetached = 1) states
              && lastState (fun s -> s.Cooperative = 1 && s.RetireCause = RETIRE_NONE) states)
          "shutdown-no-respawn", (fun states ->
              anyTransition (fun before after -> before.RetireCause = RETIRE_NONE && after.RetireCause = RETIRE_SHUTDOWN) states
              && lastState (fun s ->
                  s.RetireCause = RETIRE_SHUTDOWN && s.Respawned = 0 && s.ClearedBy = CLEAR_SHUTDOWN && s.Owner = NONE && s.Stage = 3) states)
          "idempotent-stop", (fun states ->
              anyState (fun s -> s.Socket = GEN2 && s.Listening = GEN2 && s.LateStopped = 0) states
              && lastState (fun s -> s.LateStopped = 1 && s.Socket = GEN2 && s.Listening = GEN2 && s.StopCalls = 2) states)
          "oneshot-collision", (fun states ->
              anyState (fun s -> s.Listening <> NONE) states
              && lastState (fun s -> s.Oneshot = ONESHOT_COLLISION && s.OneshotSpawns = 0) states)
          "oneshot-isolated", (fun states ->
              anyState (fun s -> s.Oneshot = ONESHOT_RUNNING && s.OneshotSpawns = 1) states
              && lastState (fun s -> s.Oneshot = ONESHOT_STOPPED && s.OneshotOwner = 0 && s.Listening = NONE) states)
          "named-loss", (fun states ->
              anyState (fun s -> s.Named = NAMED_LIVE1 && s.Tombstone = GEN1) states
              && lastState (fun s -> s.Named = NAMED_LOST && s.Tombstone = GEN1 && s.CheckedGen = GEN1) states)
          "named-reset", (fun states ->
              anyState (fun s -> s.Tombstone = GEN1) states
              && lastState (fun s -> s.Named = NAMED_RESET && s.Tombstone = NONE && s.ResetUsed = 1) states)
          "generation-reset-race", (fun states ->
              anyState (fun s -> s.Named = NAMED_CHECKED && s.Tombstone = GEN1) states
              && lastState (fun s ->
                  s.Named = NAMED_LOST && s.CheckedGen = GEN1 && s.Tombstone = GEN2
                  && s.ClearedBy = CLEAR_RESET) states)
          "generation-ttl-race", (fun states ->
              anyState (fun s -> s.Named = NAMED_ACQUIRED && s.Tombstone = GEN1) states
              && lastState (fun s ->
                  s.Named = NAMED_LOST && s.CheckedGen = GEN1 && s.Sweep = SWEEP_STALE
                  && s.Tombstone = GEN1) states)
          "ttl-stale", (fun states ->
              anyState (fun s -> s.Named = NAMED_LIVE1 && s.Tombstone = GEN1) states
              && lastState (fun s -> s.Sweep = SWEEP_STALE && s.Tombstone = GEN1 && s.Generation = GEN2) states)
          "ttl-current", (fun states ->
              anyState (fun s -> s.Tombstone = GEN2) states
              && lastState (fun s -> s.Sweep = SWEEP_CURRENT && s.TtlDeletedGen = GEN2 && s.Tombstone = NONE) states)
          "stdin-detached", (fun states ->
              anyState (fun s -> s.StdinPhase = STDIN_ACTIVE && s.ActiveExec <> EXEC_NONE) states
              && lastState (fun s -> s.PullDetached = 1 && s.StdinPhase = STDIN_DETACHED && s.ActiveExec <> EXEC_NONE) states)
          "stdin-routing", (fun states ->
              anyTransition (fun before after -> before.StdinChunks = 0 && after.StdinChunks = 1) states
              && lastState (fun s -> s.StdinPhase = STDIN_ROUTED && s.StdinChunks = 1 && s.ActiveExec <> EXEC_NONE) states)
          "late-discard", (fun states ->
              anyState (fun s -> s.ActiveExec <> EXEC_NONE) states
              && anyTransition (fun before after ->
                  before.ActiveExec = EXEC_NONE && before.StdinPhase = STDIN_EXECUTED
                  && before.LateDiscards = 0 && after.LateDiscards = 1) states
              && lastState (fun s -> s.LateRouted = 0 && s.LateDiscards = 1 && s.ActiveExec = EXEC_NONE
                                      && s.StdinPhase = STDIN_EXECUTED && s.StdinChunks > 0) states)
          "batch-stale-retry", (fun states ->
              anyState (fun s -> s.Batch = BATCH_STALE_EOF) states
              && lastState (fun s -> s.Batch = BATCH_DELIVERED && s.BatchRetries = 1
                                      && s.RetryCause = RETRY_REUSED_EOF && s.RetryFrom = BATCH_STALE_EOF
                                      && s.BatchExecs = 1) states)
          "batch-hardkill-retry", (fun states ->
              anyState (fun s -> s.Batch = BATCH_KILLED && s.BatchKilledInFlight = 1) states
              && lastState (fun s ->
                  s.Batch = BATCH_DELIVERED && s.BatchKilledInFlight = 1 && s.BatchExecs = 2
                  && s.BatchResps = 1 && s.BatchRetries = 1) states)
          "batch-no-response", (fun states ->
              anyState (fun s -> s.Batch = BATCH_SENT_REUSED) states
              && lastState (fun s -> s.Batch = BATCH_NO_RESPONSE && s.BatchRetries = 0) states)
          "batch-deadline", (fun states ->
              anyState (fun s -> s.Batch = BATCH_SENT_REUSED) states
              && lastState (fun s -> s.Batch = BATCH_DEADLINE && s.BatchRetries = 0) states)
          "batch-fresh-eof", (fun states ->
              anyState (fun s -> s.Batch = BATCH_SENT_FRESH) states
              && lastState (fun s -> s.Batch = BATCH_FAILED && s.RetryCause = RETRY_NONE && s.BatchReused = 0) states)
          "batch-outcome-unknown", (fun states ->
              anyState (fun s -> s.Batch = BATCH_KILLED && s.BatchPolicy = BATCH_POLICY_NON_REPLAYABLE) states
              && lastState (fun s ->
                  s.Batch = BATCH_OUTCOME_UNKNOWN && s.BatchPolicy = BATCH_POLICY_NON_REPLAYABLE
                  && s.BatchExecs = 1 && s.BatchRetries = 0 && s.BatchResps = 0) states)
          "stream-chunks", (fun states ->
              anyState (fun s -> s.Stream = STREAM_CHUNKING) states
              && lastState (fun s ->
                  s.Stream = STREAM_TERMINAL && s.StreamTerminal = 1 && s.StreamChunks >= 1
                  && s.StreamDisconnected = 0) states)
          "stream-disconnect", (fun states ->
              anyState (fun s -> s.StreamChunks >= 1) states
              && lastState (fun s ->
                  s.Stream = STREAM_DISCONNECTED && s.StreamDisconnected = 1
                  && s.StreamTerminal = 0 && s.StreamChunks >= 1) states) ]
        |> Map.ofList

    let canonical (s: EndpointState) = sprintf "%A" s

    let endpointNameOf (context: FsionContext) =
        context.Environment |> List.pick (fun (key, value) -> if key = "FSION_PIPE" then Some value else None)

    let connect (endpointName: string) =
        match Ipc.tryConnect { Name = endpointName } (TimeSpan.FromSeconds 30.0) with
        | None -> failwith "daemon endpoint is not reachable"
        | Some stream -> stream

    let receiveWithTimeout (stream: Stream) (timeoutMs: int) =
        let task = Task.Run(fun () -> tryReceiveFrame stream)
        if not (task.Wait timeoutMs) then failwith "daemon did not answer within the timeout"
        task.GetAwaiter().GetResult()

    let executeRequest (directory: string) (source: string) (timeoutMs: int) =
        Execute
            { Mode = "eval"; Source = source; WorkingDirectory = directory; Args = [| "eval.fsx" |]
              Environment = environmentSnapshot (); IncludeDiagnostics = false; SessionId = None
              Reset = false; TimeoutMs = timeoutMs; PreludePath = None; NoPrelude = true; Defines = [||]; CheckOnly = false; StreamOutput = false }

    let expectExecuted (payload: byte[] option) (exitCode: int) (stdout: string) =
        match payload with
        | None -> failwith "daemon closed the connection before the result"
        | Some bytes ->
            match parseResponse bytes with
            | Executed result ->
                Assert.Equal(exitCode, result.ExitCode)
                Assert.Equal(stdout, result.StandardOut)
                result
            | other -> failwithf "unexpected response %A" other

    let tombstoneDirectory (endpointName: string) =
        Fsiond.SessionLifecycle.endpointTombstoneDirectory endpointName

    let tombstoneFile (endpointName: string) (sessionId: string) =
        let hash =
            SHA256.HashData(Encoding.UTF8.GetBytes sessionId) |> Convert.ToHexString
            |> fun value -> value.ToLowerInvariant()
        Path.Combine(tombstoneDirectory endpointName, hash + ".gen")

    let startBatch (environment: (string * string) list) (directory: string) (endpoint: string) (missingDaemon: string) =
        let startInfo = ProcessStartInfo(fsionBinary)
        startInfo.WorkingDirectory <- directory
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.StandardInputEncoding <- UTF8Encoding(false)
        startInfo.StandardOutputEncoding <- UTF8Encoding(false)
        startInfo.StandardErrorEncoding <- UTF8Encoding(false)
        startInfo.ArgumentList.Add "batch"
        for key, value in environment do
            if isNull value then startInfo.Environment.Remove key |> ignore
            else startInfo.Environment.[key] <- value
        startInfo.Environment.["FSION_PIPE"] <- endpoint
        startInfo.Environment.["FSIOND_PATH"] <- missingDaemon
        let child = Process.Start startInfo
        Assert.True(not (isNull child), "failed to start fsion batch")
        child

    let readLine (child: Process) =
        let task = child.StandardOutput.ReadLineAsync()
        if not (task.Wait 30000) then
            let stderr = if child.HasExited then (try child.StandardError.ReadToEnd() with _ -> "") else ""
            failwithf "fsion batch did not answer within 30s (exited=%b code=%A stderr=%s)"
                child.HasExited (if child.HasExited then Some child.ExitCode else None) stderr
        if isNull task.Result then failwith "fsion batch closed stdout early"
        task.Result

    let writeItem (child: Process) (id: string) (code: string) =
        child.StandardInput.WriteLine(JsonSerializer.Serialize {| id = id; code = code |})
        child.StandardInput.Flush()

[<Collection("Serial")>]
type FormalEndpointReplayTests() =

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Endpoint model safety invariants hold on every generated ITF state``() =
        let traces = Directory.GetFiles(EndpointModel.traceDirectory (), "*.itf.json") |> Array.sort
        Assert.NotEmpty traces
        let uniqueStates = HashSet<string>()
        let seenNames = HashSet<string>(StringComparer.Ordinal)
        let mutable stateCount = 0
        for path in traces do
            let name = Path.GetFileName(path).Replace(".itf.json", String.Empty)
            seenNames.Add name |> ignore
            let trace = EndpointModel.loadTrace path
            match EndpointModel.expectations.TryFind name with
            | None -> failwithf "no endpoint observation expectation is registered for %s" name
            | Some observation ->
                Assert.True(observation trace, sprintf "%s never exercises its registered transition" name)
            for index, state in List.indexed trace do
                stateCount <- stateCount + 1
                let violated = EndpointModel.violations state
                Assert.True(violated.IsEmpty, sprintf "%s state %d violates %s" name index (String.Join(", ", violated)))
                uniqueStates.Add(EndpointModel.canonical state) |> ignore
        Assert.True(stateCount >= 150, sprintf "the endpoint trace corpus only holds %d states" stateCount)
        Assert.True(uniqueStates.Count >= 100, sprintf "the endpoint trace corpus only holds %d distinct states" uniqueStates.Count)
        for KeyValue(expectedName, _) in EndpointModel.expectations do
            Assert.True(seenNames.Contains expectedName, sprintf "missing endpoint ITF trace %s.itf.json" expectedName)

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Endpoint trace sources are repo relative and carry no host paths``() =
        let traces = Directory.GetFiles(EndpointModel.traceDirectory (), "*.itf.json")
        Assert.NotEmpty traces
        for path in traces do
            let text = File.ReadAllText path
            use document = JsonDocument.Parse text
            let source = document.RootElement.GetProperty("#meta").GetProperty("source").GetString()
            Assert.Equal(EndpointModel.RELATIVE_SOURCE, source)
            Assert.False(
                Regex.IsMatch(text, "(?<![A-Za-z])[A-Za-z]:[\\\\/]"),
                path + ": absolute host path leaked into the trace"
            )

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Retiring generation closes an idle sibling keep-alive and batch reconnects without 60s drain``() =
        withContext "formal-endpoint-sibling-batch" (fun context directory ->
            let warm = context.Run([ "warmup" ], timeoutMs = 120000)
            Assert.True(warm.ExitCode = 0, warm.Stderr)
            let oldPid = context.DaemonPid()
            Assert.True(oldPid.IsSome, "the warmup daemon did not start")
            let endpoint = EndpointModel.endpointNameOf context
            let missingDaemon = Path.Combine(directory, "missing-fsiond")
            use child = EndpointModel.startBatch context.Environment directory endpoint missingDaemon
            let stderrTask = child.StandardError.ReadToEndAsync()
            try
                EndpointModel.writeItem child "first" "printfn \"FIRST\""
                let first = EndpointModel.readLine child
                use firstDoc = JsonDocument.Parse first
                Assert.Equal("first", firstDoc.RootElement.GetProperty("id").GetString())
                Assert.Equal(0, firstDoc.RootElement.GetProperty("exitCode").GetInt32())

                let wedge = context.Run([ "--timeout"; "300"; "-e"; "while true do ()" ], timeoutMs = 60000)
                Assert.Equal(TimeoutExitCode, wedge.ExitCode)

                let replacementDeadline = DateTime.UtcNow.AddSeconds 30.0
                let mutable newPid = context.DaemonPid()

                while (newPid.IsNone || newPid = oldPid) && DateTime.UtcNow < replacementDeadline do
                    Thread.Sleep 100
                    newPid <- context.DaemonPid()

                Assert.True(
                    newPid.IsSome && newPid <> oldPid,
                    "the replacement generation did not start before the batch reconnect"
                )
                let watch = Stopwatch.StartNew()
                EndpointModel.writeItem child "second" "printfn \"SECOND\""
                let second = EndpointModel.readLine child
                watch.Stop()
                use secondDoc = JsonDocument.Parse second
                Assert.Equal("second", secondDoc.RootElement.GetProperty("id").GetString())
                Assert.Equal(0, secondDoc.RootElement.GetProperty("exitCode").GetInt32())
                Assert.Equal("SECOND" + Environment.NewLine, secondDoc.RootElement.GetProperty("stdout").GetString())
                Assert.True(watch.Elapsed.TotalSeconds < 20.0, "batch reconnect waited for the 60s drain: " + string watch.Elapsed.TotalSeconds)

                child.StandardInput.Close()
                Assert.True(child.WaitForExit 60000, "fsion batch did not exit after stdin EOF")
                Assert.Equal(0, child.ExitCode)
                Assert.Equal("", stderrTask.Result.Trim())
            finally
                try child.Kill true with _ -> ()
                child.WaitForExit 5000 |> ignore)

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Healthy sibling turn finishes during wedged retirement and replacement serves``() =
        withContext "formal-endpoint-sibling-drain" (fun context directory ->
            let warm = context.Run([ "warmup" ], timeoutMs = 120000)
            Assert.True(warm.ExitCode = 0, warm.Stderr)
            let oldPid = context.DaemonPid()
            Assert.True(oldPid.IsSome)
            let endpoint = EndpointModel.endpointNameOf context
            let startedMarker = Path.Combine(directory, "sibling-started.flag")
            let releaseMarker = Path.Combine(directory, "sibling-release.flag")
            let siblingScript =
                "System.IO.File.WriteAllText(@\"" + startedMarker + "\", \"started\")\n"
                + "let deadline = System.DateTime.UtcNow.AddSeconds 30.0\n"
                + "while not (System.IO.File.Exists(@\"" + releaseMarker + "\")) && System.DateTime.UtcNow < deadline do\n"
                + "    System.Threading.Thread.Sleep 25\n"
                + "printfn \"sibling-ok\""
            use sibling = EndpointModel.connect endpoint
            use trigger = EndpointModel.connect endpoint
            sendRequest sibling (EndpointModel.executeRequest directory siblingScript 30000)
            let startedDeadline = DateTime.UtcNow.AddSeconds 20.0
            while not (File.Exists startedMarker) && DateTime.UtcNow < startedDeadline do
                Thread.Sleep 20
            Assert.True(File.Exists startedMarker, "healthy sibling turn never entered evaluation")
            sendRequest trigger (EndpointModel.executeRequest directory "while true do ()" 300)
            let wedgeResult = EndpointModel.expectExecuted (EndpointModel.receiveWithTimeout trigger 30000) TimeoutExitCode ""
            Assert.True(wedgeResult.TimedOut, "the trigger run must report a timeout")
            File.WriteAllText(releaseMarker, "go")
            let siblingResult =
                EndpointModel.expectExecuted (EndpointModel.receiveWithTimeout sibling 30000) 0 ("sibling-ok" + Environment.NewLine)
            Assert.False(siblingResult.TimedOut)
            let replacement = context.Run([ "-e"; "printfn \"replacement-ok\"" ], timeoutMs = 60000)
            Assert.True(replacement.ExitCode = 0, replacement.Stderr)
            Assert.Equal("replacement-ok" + Environment.NewLine, replacement.Stdout)
            let newPid = context.DaemonPid()
            Assert.True(newPid.IsSome)
            Assert.NotEqual(oldPid, newPid))

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Wedged retirement preserves a named-session tombstone until reset and shutdown clears it``() =
        withContext "formal-endpoint-tombstones" (fun context _ ->
            let first = context.Run([ "--session"; "genloss"; "-e"; "let value = 41\nprintfn \"%d\" value" ], timeoutMs = 120000)
            Assert.True(first.ExitCode = 0, first.Stderr)
            let wedge = context.Run([ "--timeout"; "300"; "-e"; "while true do ()" ], timeoutMs = 60000)
            Assert.Equal(TimeoutExitCode, wedge.ExitCode)
            let recovered = context.Run([ "-e"; "printfn \"recovered\"" ], timeoutMs = 60000)
            Assert.True(recovered.ExitCode = 0, recovered.Stderr)
            let lost = context.Run([ "--session"; "genloss"; "-e"; "value" ], timeoutMs = 60000)
            Assert.NotEqual(0, lost.ExitCode)
            Assert.Contains("was lost when fsiond restarted", lost.Stderr)
            Assert.Contains("--reset", lost.Stderr)
            let reset = context.Run([ "--session"; "genloss"; "--reset"; "-e"; "let value = 42\nprintfn \"%d\" value" ], timeoutMs = 60000)
            Assert.True(reset.ExitCode = 0, reset.Stderr)
            Assert.Equal("42" + Environment.NewLine, reset.Stdout)
            let retained = context.Run([ "--session"; "genloss"; "-e"; "printfn \"%d\" value" ], timeoutMs = 60000)
            Assert.True(retained.ExitCode = 0, retained.Stderr)
            Assert.Equal("42" + Environment.NewLine, retained.Stdout)

            let stop = context.Run([ "daemon"; "stop" ], timeoutMs = 30000)
            Assert.True(stop.ExitCode = 0, stop.Stderr)
            let fresh = context.Run([ "--session"; "genloss"; "-e"; "let value = 7\nprintfn \"%d\" value" ], timeoutMs = 60000)
            Assert.True(fresh.ExitCode = 0, fresh.Stderr)
            Assert.Equal("7" + Environment.NewLine, fresh.Stdout))

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Idle-TTL stop preserves a named-session tombstone until reset``() =
        withContext "formal-endpoint-idle-tombstone" (fun context _ ->
            let first = context.Run([ "--idle-ttl"; "0.05"; "--session"; "idleloss"; "-e"; "let value = 1\nprintfn \"%d\" value" ], timeoutMs = 120000)
            Assert.True(first.ExitCode = 0, first.Stderr)
            let deadline = DateTime.UtcNow.AddSeconds 30.0
            let mutable running = true
            while running && DateTime.UtcNow < deadline do
                Thread.Sleep 250
                running <- (context.DaemonPid()).IsSome
            Assert.False(running, "the idle-TTL daemon did not exit")
            let lost = context.Run([ "--session"; "idleloss"; "-e"; "value" ], timeoutMs = 60000)
            Assert.NotEqual(0, lost.ExitCode)
            Assert.Contains("was lost when fsiond restarted", lost.Stderr)
            let reset = context.Run([ "--session"; "idleloss"; "--reset"; "-e"; "let value = 2\nprintfn \"%d\" value" ], timeoutMs = 60000)
            Assert.True(reset.ExitCode = 0, reset.Stderr)
            Assert.Equal("2" + Environment.NewLine, reset.Stdout))

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``TTL eviction deletes only the current generation tombstone``() =
        let endpointName = "fsion-formal-ttl-" + Guid.NewGuid().ToString("N")
        let processState = ProcessStateGate(endpointName)
        use creationGate = new SemaphoreSlim(1, 1)
        let cleaner =
            SessionCleaner(creationGate, processState, captureGlobalState(), (fun () -> true), 0.0, ignore)
        let directory = EndpointModel.tombstoneDirectory endpointName
        try
            let gen1 = NamedSessionStore(endpointName, "gen1", 1.0, cleaner, captureGlobalState(), ignore, ignore)
            let gen2 = NamedSessionStore(endpointName, "gen2", 1.0, cleaner, captureGlobalState(), ignore, ignore)
            gen1.WriteTombstone "stale-session"
            let stalePath = EndpointModel.tombstoneFile endpointName "stale-session"
            Assert.True(File.Exists stalePath, "the generation-1 tombstone was not written")
            match gen2.Acquire("stale-session", (fun () -> 5000), CancellationToken.None) with
            | None -> failwith "the generation-2 named entry could not be acquired"
            | Some entry ->
                entry.LastUsedMs <- Environment.TickCount64 - 120000L
                entry.Gate.Release() |> ignore
                gen2.SweepExpired ()
            Assert.True(File.Exists stalePath, "TTL eviction deleted a stale-generation tombstone")

            gen2.WriteTombstone "current-session"
            let currentPath = EndpointModel.tombstoneFile endpointName "current-session"
            Assert.True(File.Exists currentPath, "the generation-2 tombstone was not written")
            match gen2.Acquire("current-session", (fun () -> 5000), CancellationToken.None) with
            | None -> failwith "the current named entry could not be acquired"
            | Some entry ->
                entry.LastUsedMs <- Environment.TickCount64 - 120000L
                entry.Gate.Release() |> ignore
                gen2.SweepExpired ()
            Assert.False(File.Exists currentPath, "TTL eviction kept the current-generation tombstone")
        finally
            processState.AbortWedged()
            cleaner.DrainBlocking()
            if Directory.Exists directory then
                try Directory.Delete(directory, true) with _ -> ()

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``No-daemon collides on a live shared endpoint and never joins it``() =
        withContext "formal-endpoint-oneshot" (fun context _ ->
            let shared = context.Run([ "-e"; "printfn \"shared\"" ], timeoutMs = 60000)
            Assert.True(shared.ExitCode = 0, shared.Stderr)
            let sharedPid = context.DaemonPid()
            Assert.True(sharedPid.IsSome)
            let before = context.MetricsOrFail().Executed
            let endpoint = EndpointModel.endpointNameOf context
            let refused =
                context.Run(
                    [ "--no-daemon"; "-e"; "printfn \"should-not-run\"" ],
                    timeoutMs = 60000,
                    extraEnv = [ "FSION_ONESHOT_PIPE", endpoint ]
                )
            Assert.NotEqual(0, refused.ExitCode)
            Assert.Contains("already served", refused.Stderr)
            Assert.Equal(sharedPid, context.DaemonPid())
            Assert.Equal(before, context.MetricsOrFail().Executed))

    [<Fact>]
    [<Trait("Category", "Formal")>]
    member _.``Batch retries a reused stale EOF once and never retries a post-frame EOF``() =
        let runScenario (endpointName: string) (retry: bool) =
            let directory = createTempDir "formal-endpoint-batch-io"
            let missingDaemon = Path.Combine(directory, "missing-fsiond")
            use listener = Ipc.createListener { Name = endpointName }
            let accepted = ref 0
            let reply text =
                Executed
                    { ExitCode = 0; StandardOut = text; StandardError = ""; Diagnostics = [||]
                      TimedOut = false }
            let server =
                Task.Run(fun () ->
                    let accept () =
                        Interlocked.Increment accepted |> ignore
                        listener.Accept().GetAwaiter().GetResult()
                    let first = accept ()
                    try
                        match tryReceiveFrame first with
                        | Some _ ->
                            sendResponse first (reply ("one" + EndpointModel.nl))
                            match tryReceiveFrame first with
                            | Some _ when retry ->
                                first.Dispose()
                                let second = accept ()
                                try
                                    match tryReceiveFrame second with
                                    | Some _ ->
                                        sendResponse second (reply ("two" + EndpointModel.nl))
                                    | None -> ()
                                finally second.Dispose()
                            | Some _ ->
                                first.Write([| 0uy; 0uy |], 0, 2)
                                first.Flush()
                            | None -> ()
                        | None -> ()
                    finally first.Dispose())
            let environment =
                [ "FSION_PRELUDE", null
                  "FSION_CONFIG_DIR", Path.Combine(directory, ".fsion-config")
                  "FSION_CACHE_DIR", Path.Combine(directory, ".fsion-cache") ]
            use child = EndpointModel.startBatch environment directory endpointName missingDaemon
            try
                EndpointModel.writeItem child "first" "printfn \"FIRST\""
                let firstLine = EndpointModel.readLine child
                use firstDoc = JsonDocument.Parse firstLine
                Assert.Equal("first", firstDoc.RootElement.GetProperty("id").GetString())
                Assert.Equal(0, firstDoc.RootElement.GetProperty("exitCode").GetInt32())
                EndpointModel.writeItem child "second" "printfn \"SECOND\""
                let secondLine = EndpointModel.readLine child
                use secondDoc = JsonDocument.Parse secondLine
                Assert.Equal("second", secondDoc.RootElement.GetProperty("id").GetString())
                if retry then
                    Assert.Equal(0, secondDoc.RootElement.GetProperty("exitCode").GetInt32())
                    Assert.Equal("two" + EndpointModel.nl, secondDoc.RootElement.GetProperty("stdout").GetString())
                    Assert.Equal(2, accepted.Value)
                else
                    Assert.Equal(1, secondDoc.RootElement.GetProperty("exitCode").GetInt32())
                    Assert.Contains("closed the connection without a response", secondDoc.RootElement.GetProperty("stderr").GetString())
                    let extra = listener.Accept()
                    Assert.False(extra.Wait 1500, "a post-frame EOF must not be retried")
                    Assert.Equal(1, accepted.Value)
                child.StandardInput.Close()
                Assert.True(child.WaitForExit 60000, "fsion batch did not exit after stdin EOF")
                Assert.Equal(0, child.ExitCode)
            finally
                try child.Kill true with _ -> ()
                child.WaitForExit 5000 |> ignore
                listener.Stop ()
                try server.Wait 5000 |> ignore with _ -> ()
                tryDeleteDirectory directory
        runScenario ("fsion-formal-batch-retry-" + Guid.NewGuid().ToString("N")) true
        runScenario ("fsion-formal-batch-eof-" + Guid.NewGuid().ToString("N")) false
