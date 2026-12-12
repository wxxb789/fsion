// Executable model of the fsion cross-process endpoint lifecycle: AutoStartLock cold start,
// single-owner bind/drain, Wedged/Tainted retirement, POSIX idempotent socket stop, strict
// --no-daemon isolation, named-session generation tombstones, multiplexed IPC stdin
// detachment, retiring-generation sibling keep-alive closure and fsion batch retry.
//
// OS locks, pipe/socket semantics, process scheduling and FCS are abstract; timeouts and
// disconnects are adversarial actions. The model claims finite-state safety over the
// endpoint boundary, not liveness. Stage sequencing keeps the TLC graph finite without
// enumerating unrelated sub-protocol products.

module endpoint {
  // ---------------------------------------------------------------- constants
  pure val NONE = 0
  pure val GEN1 = 1
  pure val GEN2 = 2
  pure val C_FIRST = 1
  pure val C_BATCH = 2
  pure val PROBE_UNKNOWN = 0
  pure val PROBE_NOT_FOUND = 1
  pure val PROBE_BUSY = 2
  pure val PROBE_CONNECTED = 3
  pure val PROBE_REJECTED = 4
  pure val CONN_ABSENT = 0
  pure val CONN_IDLE = 1
  pure val CONN_INFLIGHT = 2
  pure val CONN_DRAINING = 3
  pure val CONN_RESPONDED = 4
  pure val CONN_CLOSED = 5
  pure val CONN_DONE = 6
  pure val EXEC_NONE = 0
  pure val EXEC_A = 1
  pure val EXEC_B = 2
  pure val STDIN_NONE = 0
  pure val STDIN_ACTIVE = 1
  pure val STDIN_REQUESTED = 2
  pure val STDIN_ROUTED = 3
  pure val STDIN_DETACHED = 4
  pure val STDIN_EXECUTED = 5
  pure val RETIRE_NONE = 0
  pure val RETIRE_WEDGED_TIMEOUT = 1
  pure val RETIRE_WEDGED_DISCONNECT = 2
  pure val RETIRE_TAINTED = 3
  pure val RETIRE_SHUTDOWN = 4
  pure val RETIRE_IDLE = 5
  pure val RETIRE_CRASH = 6
  pure val NAMED_FREE = 0
  pure val NAMED_LIVE1 = 1
  pure val NAMED_LOST = 2
  pure val NAMED_RESET = 3
  pure val NAMED_LIVE2 = 4
  pure val CLEAR_NONE = 0
  pure val CLEAR_SHUTDOWN = 1
  pure val CLEAR_RESET = 2
  pure val CLEAR_TTL_CURRENT = 3
  pure val SWEEP_NONE = 0
  pure val SWEEP_STALE = 1
  pure val SWEEP_CURRENT = 2
  pure val ONESHOT_OFF = 0
  pure val ONESHOT_COLLISION = 1
  pure val ONESHOT_RUNNING = 2
  pure val ONESHOT_SERVED = 3
  pure val ONESHOT_STOPPED = 4
  pure val BATCH_OFF = 0
  pure val BATCH_SENT_FRESH = 1
  pure val BATCH_SENT_REUSED = 2
  pure val BATCH_DELIVERED = 3
  pure val BATCH_STALE_EOF = 4
  pure val BATCH_NO_RESPONSE = 5
  pure val BATCH_DEADLINE = 6
  pure val BATCH_NOT_DELIVERED = 7
  pure val BATCH_RECONNECTED = 8
  pure val BATCH_FAILED = 9
  pure val RETRY_NONE = 0
  pure val RETRY_NOT_DELIVERED = 1
  pure val RETRY_REUSED_EOF = 2
  pure val STAGE_COLD = 0
  pure val STAGE_SERVE = 1
  pure val STAGE_RETIRE = 2
  pure val STAGE_NAMED = 3
  pure val STAGE_ONESHOT = 4
  pure val STAGE_BATCH = 5
  pure val STAGE_DONE = 6

  // ------------------------------------------------------------------- state
  type State = {
    stage: int, probeFirst: int, probeBatch: int, lease: int, spawnLease: int, spawns: int,
    leaseExpired: int, generation: int, hostReady: int, owner: int, listening: int,
    socket: int, stopCalls: int, lateStopped: int, connA: int, connB: int, activeExec: int,
    pullDetached: int, stdinPhase: int, lateDiscarded: int, misroutedChunks: int,
    retireCause: int, wedged: int, tainted: int, respawned: int, hardKilled: int, siblingDrained: int,
    cooperative: int, named: int, tombstone: int, clearedBy: int, resetUsed: int, sweep: int,
    ttlDeletedGen: int, oneshot: int, oneshotSpawns: int, oneshotOwner: int,
    oneshotRespawns: int, oneshotShared: int, batch: int, batchRetries: int, batchReused: int,
    batchBadReuse: int, aliveProbe: int, retryCause: int, retryFrom: int, finished: int,
  }

  var st: State

  // ---------------------------------------------------------------- derived
  pure def isWedgedCause(v: int): bool =
    v == RETIRE_WEDGED_TIMEOUT or v == RETIRE_WEDGED_DISCONNECT
  pure def keepsTombstone(v: int): bool =
    v == RETIRE_WEDGED_TIMEOUT or v == RETIRE_WEDGED_DISCONNECT or v == RETIRE_TAINTED
      or v == RETIRE_IDLE or v == RETIRE_CRASH
  pure def keepAlive(v: int): bool = v == CONN_IDLE or v == CONN_RESPONDED
  pure def closeKeepAlive(v: int): int = if (keepAlive(v)) CONN_DONE else v
  pure def drainKeepAlive(v: int): int = if (v == CONN_INFLIGHT) CONN_DRAINING else closeKeepAlive(v)
  pure def terminalBatch(v: int): bool =
    v == BATCH_NO_RESPONSE or v == BATCH_DEADLINE or v == BATCH_RECONNECTED or v == BATCH_FAILED
  pure def tombstoneAfterRetirement(namedState: int, cause: int, current: int): int =
    if (namedState == NAMED_LIVE1 and keepsTombstone(cause)) GEN1
    else if (cause == RETIRE_SHUTDOWN) NONE
    else current

  // A retiring generation closes idle/post-response keep-alives immediately and lets a
  // sibling mid-Execute finish as a draining connection.
  def retiringState(cause: int, triggerA: int, a: int, b: int): State =
    st
      .with("retireCause", cause)
      .with("connA", if (triggerA == 1) CONN_DONE else drainKeepAlive(a))
      .with("connB", if (triggerA == 1) drainKeepAlive(b) else CONN_DONE)   // mutant:sibling-idle-close
      .with("tombstone", tombstoneAfterRetirement(st.named, cause, st.tombstone))

  // ---------------------------------------------------------------- init
  action init = all {
    st' = {
      stage: STAGE_COLD, probeFirst: PROBE_UNKNOWN, probeBatch: PROBE_UNKNOWN, lease: NONE,
      spawnLease: NONE, spawns: 0, leaseExpired: 0, generation: NONE, hostReady: NONE,
      owner: NONE, listening: NONE, socket: NONE, stopCalls: 0, lateStopped: 0,
      connA: CONN_ABSENT, connB: CONN_ABSENT, activeExec: EXEC_NONE, pullDetached: 0,
      stdinPhase: STDIN_NONE, lateDiscarded: 0, misroutedChunks: 0, retireCause: RETIRE_NONE,
      wedged: 0, tainted: 0, respawned: 0, hardKilled: 0, siblingDrained: 0, cooperative: 0, named: NAMED_FREE,
      tombstone: NONE, clearedBy: CLEAR_NONE, resetUsed: 0, sweep: SWEEP_NONE,
      ttlDeletedGen: NONE, oneshot: ONESHOT_OFF, oneshotSpawns: 0, oneshotOwner: 0,
      oneshotRespawns: 0, oneshotShared: 0, batch: BATCH_OFF, batchRetries: 0,
      batchReused: 0, batchBadReuse: 0, aliveProbe: 0, retryCause: RETRY_NONE,
      retryFrom: BATCH_OFF, finished: 0,
    },
  }

  // ---------------------------------------------------------------- cold start
  action probeFirstNotFound = all { st.stage == STAGE_COLD, st.probeFirst == PROBE_UNKNOWN,
    st' = st.with("probeFirst", PROBE_NOT_FOUND) }
  action probeFirstBusy = all { st.stage == STAGE_COLD, st.probeFirst == PROBE_UNKNOWN,
    st.listening != NONE, st' = st.with("probeFirst", PROBE_BUSY) }
  action probeBatchNotFound = all { st.stage == STAGE_COLD, st.probeBatch == PROBE_UNKNOWN,
    st' = st.with("probeBatch", PROBE_NOT_FOUND) }
  action probeBatchBusy = all { st.stage == STAGE_COLD, st.probeBatch == PROBE_UNKNOWN,
    st.listening != NONE, st' = st.with("probeBatch", PROBE_BUSY) }
  action probeRejected = all { st.stage == STAGE_COLD, st.probeFirst == PROBE_UNKNOWN,
    st.probeBatch == PROBE_UNKNOWN, st.spawns == 0,
    st' = st.with("probeFirst", PROBE_REJECTED).with("probeBatch", PROBE_REJECTED) }
  action acquireLeaseFirst = all {
    st.stage == STAGE_COLD, st.lease == NONE, st.spawns == 0,
    st.probeFirst == PROBE_NOT_FOUND, st.probeBatch != PROBE_REJECTED,
    st' = st.with("lease", C_FIRST) }
  action acquireLeaseBatch = all {
    st.stage == STAGE_COLD, st.lease == NONE, st.spawns == 0,
    st.probeBatch == PROBE_NOT_FOUND, st.probeFirst != PROBE_REJECTED,
    st' = st.with("lease", C_BATCH) }
  action leaseWaiterTimeout = all {
    st.stage == STAGE_COLD, st.lease != NONE, st.spawns == 0, st.leaseExpired == 0,
    st' = st.with("leaseExpired", 1) }
  action spawnGen1 = all {
    st.stage == STAGE_COLD, st.spawns == 0, st.generation == NONE, st.listening == NONE,
    st.lease != NONE,   // mutant:cold-start-lease
    st.probeFirst != PROBE_REJECTED, st.probeBatch != PROBE_REJECTED,
    st' = st.with("spawns", 1).with("generation", GEN1).with("spawnLease", st.lease) }
  action acquireOwnerGen1 = all {
    st.stage == STAGE_COLD, st.generation == GEN1, st.owner == NONE, st' = st.with("owner", GEN1) }
  action initializeHostGen1 = all {
    st.stage == STAGE_COLD, st.owner == GEN1, st.hostReady == NONE,
    st' = st.with("hostReady", GEN1) }
  action bindListenerGen1 = all {
    st.stage == STAGE_COLD, st.owner == GEN1,
    st.hostReady == GEN1,   // mutant:bind-after-init
    st.listening == NONE, st' = st.with("listening", GEN1).with("socket", GEN1) }
  action connectBusyBatch = all {
    st.stage == STAGE_COLD, st.probeBatch == PROBE_BUSY, st.listening == GEN1,
    st' = st.with("probeBatch", PROBE_CONNECTED) }
  action releaseLease = all {
    st.stage == STAGE_COLD, st.lease != NONE, st.spawns == 1, st' = st.with("lease", NONE) }
  action beginServe = all {
    st.stage == STAGE_COLD, st.spawns == 1, st.generation == GEN1, st.owner == GEN1,
    st.hostReady == GEN1, st.listening == GEN1, st.probeFirst != PROBE_REJECTED,
    st.probeBatch != PROBE_REJECTED, st' = st.with("stage", STAGE_SERVE) }
  action finishRejected = all {
    st.stage == STAGE_COLD, st.spawns == 0,
    st.probeFirst == PROBE_REJECTED or st.probeBatch == PROBE_REJECTED,
    st' = st.with("stage", STAGE_DONE).with("finished", 1) }

  // ---------------------------------------------------------------- multiplexed serving
  action openA = all { st.stage == STAGE_SERVE, st.connA == CONN_ABSENT,
    st.retireCause == RETIRE_NONE, st' = st.with("connA", CONN_IDLE) }
  action openB = all { st.stage == STAGE_SERVE, st.connB == CONN_ABSENT,
    st.retireCause == RETIRE_NONE, st' = st.with("connB", CONN_IDLE) }
  action startExecA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_IDLE, st.activeExec == EXEC_NONE,
    st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("connA", CONN_INFLIGHT).with("activeExec", EXEC_A)
      .with("stdinPhase", STDIN_ACTIVE).with("pullDetached", 0) }
  action startExecB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_IDLE, st.activeExec == EXEC_NONE,
    st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("connB", CONN_INFLIGHT).with("activeExec", EXEC_B)
      .with("stdinPhase", STDIN_ACTIVE).with("pullDetached", 0) }
  // A healthy sibling turn may already run while the future trigger connection executes;
  // the real daemon admits same-epoch runs concurrently.
  action startSiblingExecB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_IDLE, st.activeExec != EXEC_NONE,
    st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("connB", CONN_INFLIGHT) }
  action requestStdin = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE, st.stdinPhase == STDIN_ACTIVE,
    st' = st.with("stdinPhase", STDIN_REQUESTED) }
  action routeStdinChunk = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE, st.stdinPhase == STDIN_REQUESTED,
    st' = st.with("stdinPhase", STDIN_ROUTED) }
  action lateStdinChunk = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE, st.stdinPhase == STDIN_EXECUTED,
    st.lateDiscarded == 0,
    st' = st.with("lateDiscarded", 1)
      .with("misroutedChunks", 0),   // mutant:late-chunk-discard
  }
  action detachPull = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE,
    st.stdinPhase != STDIN_DETACHED, st.stdinPhase != STDIN_EXECUTED,
    st' = st.with("stdinPhase", STDIN_DETACHED).with("pullDetached", 1) }
  action executeA = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_A, st.connA == CONN_INFLIGHT,
    st.pullDetached == 1,   // mutant:detach-before-executed
    st' = st.with("connA", CONN_RESPONDED).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED) }
  action executeB = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_B, st.connB == CONN_INFLIGHT,
    st.pullDetached == 1, st' = st.with("connB", CONN_RESPONDED).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED) }
  action reuseA = all { st.stage == STAGE_SERVE, st.connA == CONN_RESPONDED,
    st.retireCause == RETIRE_NONE, st' = st.with("connA", CONN_IDLE) }
  action reuseB = all { st.stage == STAGE_SERVE, st.connB == CONN_RESPONDED,
    st.retireCause == RETIRE_NONE, st' = st.with("connB", CONN_IDLE) }
  action namedClaim = all {
    st.stage == STAGE_SERVE, st.named == NAMED_FREE, st.listening == GEN1,
    st.retireCause == RETIRE_NONE, st' = st.with("named", NAMED_LIVE1).with("tombstone", GEN1) }
  // Cooperative --timeout returns TimeoutExitCode but neither wedges nor taints.
  action cooperativeTimeout = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE, st.pullDetached == 1,
    st.stdinPhase == STDIN_DETACHED, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("connA", if (st.activeExec == EXEC_A) CONN_RESPONDED else st.connA)
      .with("connB", if (st.activeExec == EXEC_B) CONN_RESPONDED else st.connB)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED)
      .with("cooperative", 1)
      .with("retireCause", RETIRE_NONE),   // mutant:cooperative-not-retire
  }
  action finishCooperative = all {
    st.stage == STAGE_SERVE, st.cooperative == 1, st.retireCause == RETIRE_NONE,
    st' = st.with("stage", STAGE_DONE).with("finished", 1) }

  // ---------------------------------------------------------------- retirement triggers
  action triggerWedgeTimeoutA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_WEDGED_TIMEOUT, 1, st.connA, st.connB)
      .with("wedged", 1).with("tainted", 1).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED) }
  action triggerWedgeDisconnectA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_WEDGED_DISCONNECT, 1, st.connA, st.connB)
      .with("wedged", 1).with("tainted", 1).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED) }
  action triggerTaintedA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_TAINTED, 1, st.connA, st.connB).with("tainted", 1)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED) }
  action triggerWedgeTimeoutB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_INFLIGHT, st.activeExec == EXEC_B,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_WEDGED_TIMEOUT, 0, st.connA, st.connB)
      .with("wedged", 1).with("tainted", 1).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED) }
  action explicitShutdown = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE, st.connA != CONN_INFLIGHT,
    st.connB != CONN_INFLIGHT, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("retireCause", RETIRE_SHUTDOWN).with("connA", closeKeepAlive(st.connA))
      .with("connB", closeKeepAlive(st.connB)).with("tombstone", NONE)
      .with("clearedBy", CLEAR_SHUTDOWN) }
  action idleTtlStop = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE, st.connA != CONN_INFLIGHT,
    st.connB != CONN_INFLIGHT, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("retireCause", RETIRE_IDLE).with("connA", closeKeepAlive(st.connA))
      .with("connB", closeKeepAlive(st.connB))
      .with("tombstone", tombstoneAfterRetirement(st.named, RETIRE_IDLE, st.tombstone)),   // mutant:tombstone-only-shutdown
  }
  action crashStop = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE, st.connA != CONN_INFLIGHT,
    st.connB != CONN_INFLIGHT, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("retireCause", RETIRE_CRASH).with("connA", closeKeepAlive(st.connA))
      .with("connB", closeKeepAlive(st.connB))
      .with("tombstone", tombstoneAfterRetirement(st.named, RETIRE_CRASH, st.tombstone)) }
  action beginRetire = all {
    st.stage == STAGE_SERVE, st.retireCause != RETIRE_NONE, st.cooperative == 0,
    st' = st.with("stage", STAGE_RETIRE) }

  // ---------------------------------------------------------------- drain & replacement
  action detachDrainingSibling = all {
    st.stage == STAGE_RETIRE, st.connB == CONN_DRAINING, st.activeExec == EXEC_B,
    st.stdinPhase != STDIN_DETACHED, st.stdinPhase != STDIN_EXECUTED,
    st' = st.with("stdinPhase", STDIN_DETACHED).with("pullDetached", 1) }
  action completeSiblingDraining = all {
    st.stage == STAGE_RETIRE, st.connB == CONN_DRAINING, st.retireCause != RETIRE_NONE,
    st.activeExec != EXEC_B or (st.pullDetached == 1 and st.stdinPhase == STDIN_DETACHED),
    st' = st.with("connB", CONN_DONE).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED).with("siblingDrained", 1) }
  action teardownGen1 = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.owner == GEN1,
    st.listening == GEN1, st' = st.with("listening", NONE)
      .with("socket", if (st.socket == GEN1) NONE else st.socket).with("stopCalls", 1) }
  action releaseOwnerGen1 = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.owner == GEN1,
    st.listening == NONE,   // mutant:stop-before-release
    st' = st.with("owner", NONE) }
  action respawnGen2 = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.respawned == 0,
    st.generation == GEN1, st.owner == NONE,
    isWedgedCause(st.retireCause) or st.retireCause == RETIRE_TAINTED,   // mutant:respawn-only-retirement
    st' = st.with("respawned", 1).with("generation", GEN2) }
  action acquireOwnerGen2 = all {
    st.stage == STAGE_RETIRE, st.respawned == 1, st.generation == GEN2, st.owner == NONE,
    st' = st.with("owner", GEN2) }
  action initializeHostGen2 = all {
    st.stage == STAGE_RETIRE, st.owner == GEN2, st.hostReady == GEN1,
    st' = st.with("hostReady", GEN2) }
  action bindListenerGen2 = all {
    st.stage == STAGE_RETIRE, st.owner == GEN2, st.hostReady == GEN2, st.listening == NONE,
    st' = st.with("listening", GEN2).with("socket", GEN2) }
  // A second Stop() from the retiring generation must not unlink the replacement socket.
  action lateStopGen1 = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.stopCalls == 1,
    st.socket == GEN2, st.lateStopped == 0,
    st' = st.with("lateStopped", 1).with("stopCalls", 2).with("socket", st.socket) }   // mutant:idempotent-socket
  action hardKillDrain = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.connA != CONN_INFLIGHT,
    st.connA != CONN_DRAINING, st.connB != CONN_INFLIGHT, st.connB != CONN_DRAINING,
    st.hardKilled == 0, st' = st.with("hardKilled", 1) }
  action beginNamedStage = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE,
    (st.retireCause != RETIRE_WEDGED_TIMEOUT and st.retireCause != RETIRE_WEDGED_DISCONNECT
      and st.retireCause != RETIRE_TAINTED and st.owner == NONE)
      or (st.respawned == 1 and st.generation == GEN2 and st.owner == GEN2
        and st.listening == GEN2),
    st' = st.with("stage", STAGE_NAMED) }

  // ---------------------------------------------------------------- generation tombstones
  action claimBeforeReset = all {
    st.stage == STAGE_NAMED, st.generation == GEN2, st.tombstone == GEN1,
    st.resetUsed == 0, st.named != NAMED_LIVE2,
    st' = st.with("named", NAMED_LOST) }   // mutant:generation-loss-before-acquire
  action resetClaim = all {
    st.stage == STAGE_NAMED, st.generation == GEN2, st.tombstone != NONE,
    st.named != NAMED_LIVE2, st' = st.with("resetUsed", 1).with("tombstone", NONE)
      .with("clearedBy", CLEAR_RESET).with("named", NAMED_RESET) }
  action resetBecomeLive = all {
    st.stage == STAGE_NAMED, st.named == NAMED_RESET,
    st' = st.with("named", NAMED_LIVE2).with("tombstone", GEN2) }
  action claimFreshGen2 = all {
    st.stage == STAGE_NAMED, st.generation == GEN2, st.tombstone == NONE,
    st.named != NAMED_LIVE2, st' = st.with("named", NAMED_LIVE2).with("tombstone", GEN2) }
  action ttlSweepStale = all {
    st.stage == STAGE_NAMED, st.generation == GEN2, st.tombstone == GEN1, st.sweep == SWEEP_NONE,
    st' = st.with("sweep", SWEEP_STALE),   // mutant:ttl-stale-delete
  }
  action ttlSweepCurrent = all {
    st.stage == STAGE_NAMED, st.generation == GEN2,
    st.tombstone == GEN2,   // mutant:ttl-current-generation-only
    st' = st.with("tombstone", NONE).with("clearedBy", CLEAR_TTL_CURRENT)
      .with("ttlDeletedGen", st.tombstone).with("named", NAMED_FREE)
      .with("sweep", SWEEP_CURRENT) }
  action finishNamedStage = all {
    st.stage == STAGE_NAMED,
    st.generation != GEN2 or st.named == NAMED_LOST or st.named == NAMED_LIVE2,
    st' = st.with("stage", STAGE_ONESHOT) }

  // ---------------------------------------------------------------- --no-daemon one-shot
  action oneshotCollision = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_OFF, st.listening != NONE,
    st' = st.with("oneshot", ONESHOT_COLLISION) }
  action oneshotPrivateSpawn = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_OFF,
    st' = st.with("oneshot", ONESHOT_RUNNING).with("oneshotSpawns", 1)
      .with("oneshotOwner", 0).with("oneshotShared", 0),   // mutant:oneshot-isolation
  }
  action oneshotServe = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_RUNNING,
    st' = st.with("oneshot", ONESHOT_SERVED) }
  action oneshotStop = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_SERVED,
    st' = st.with("oneshot", ONESHOT_STOPPED) }
  action beginBatchStage = all {
    st.stage == STAGE_ONESHOT,
    st.oneshot == ONESHOT_COLLISION or st.oneshot == ONESHOT_STOPPED,
    st' = st.with("stage", STAGE_BATCH) }

  // ---------------------------------------------------------------- batch keep-alive retry
  action batchFreshSend = all { st.stage == STAGE_BATCH, st.batch == BATCH_OFF,
    st' = st.with("batch", BATCH_SENT_FRESH) }
  action batchFreshEof = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_FRESH,
    st' = st.with("batch", BATCH_FAILED) }
  action batchFreshNoResponse = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_FRESH,
    st' = st.with("batch", BATCH_NO_RESPONSE) }
  action batchFreshDeadline = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_FRESH,
    st' = st.with("batch", BATCH_DEADLINE) }
  action batchFreshDelivered = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_FRESH,
    st' = st.with("batch", BATCH_DELIVERED) }
  action batchWriteFailure = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_SENT_FRESH or st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_NOT_DELIVERED) }
  action batchAliveProbe = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_DELIVERED or st.batch == BATCH_NO_RESPONSE, st.aliveProbe == 0,
    st' = st.with("aliveProbe", 1) }
  action batchReuseSend = all {
    st.stage == STAGE_BATCH,
    st.batch == BATCH_DELIVERED,   // mutant:batch-reuse-bad-outcome
    st.aliveProbe == 1,             // mutant:batch-reuse-without-probe
    st' = st.with("batch", BATCH_SENT_REUSED).with("batchReused", 1)
      .with("batchBadReuse", if (st.batch == BATCH_DELIVERED) st.batchBadReuse else 1) }
  action batchStaleEof = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_STALE_EOF) }
  action batchReuseNoResponse = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_NO_RESPONSE) }
  action batchReuseDeadline = all { st.stage == STAGE_BATCH, st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_DEADLINE) }
  action batchRetryOnce = all {
    st.stage == STAGE_BATCH,
    st.batch == BATCH_STALE_EOF or st.batch == BATCH_NOT_DELIVERED,   // mutant:batch-retry-cause
    st.batchRetries == 0, st.listening == GEN2,
    st' = st.with("batch", BATCH_RECONNECTED).with("batchRetries", 1)
      .with("retryFrom", st.batch)
      .with("retryCause", if (st.batch == BATCH_STALE_EOF) RETRY_REUSED_EOF else RETRY_NOT_DELIVERED) }
  action batchRetryImpossible = all {
    st.stage == STAGE_BATCH,
    st.batch == BATCH_STALE_EOF or st.batch == BATCH_NOT_DELIVERED,
    st.batchRetries == 0, st.listening != GEN2, st' = st.with("batch", BATCH_FAILED) }
  action finishBatchStage = all {
    st.stage == STAGE_BATCH, terminalBatch(st.batch),
    st' = st.with("stage", STAGE_DONE).with("finished", 1) }

  action step = any {
    probeFirstNotFound, probeFirstBusy, probeBatchNotFound, probeBatchBusy, probeRejected,
    acquireLeaseFirst, acquireLeaseBatch, leaseWaiterTimeout, spawnGen1, acquireOwnerGen1,
    initializeHostGen1, bindListenerGen1, connectBusyBatch, releaseLease, beginServe,
    finishRejected, openA, openB, startExecA, startExecB, startSiblingExecB, requestStdin,
    routeStdinChunk, lateStdinChunk, detachPull, executeA, executeB, reuseA, reuseB,
    namedClaim, cooperativeTimeout, finishCooperative, triggerWedgeTimeoutA,
    triggerWedgeDisconnectA, triggerTaintedA, triggerWedgeTimeoutB, explicitShutdown,
    idleTtlStop, crashStop, beginRetire, detachDrainingSibling, completeSiblingDraining,
    teardownGen1, releaseOwnerGen1, respawnGen2, acquireOwnerGen2, initializeHostGen2,
    bindListenerGen2, lateStopGen1, hardKillDrain, beginNamedStage, claimBeforeReset,
    resetClaim, resetBecomeLive, claimFreshGen2, ttlSweepStale, ttlSweepCurrent,
    finishNamedStage, oneshotCollision, oneshotPrivateSpawn, oneshotServe, oneshotStop,
    beginBatchStage, batchFreshSend, batchFreshEof, batchFreshNoResponse,
    batchFreshDeadline, batchFreshDelivered, batchWriteFailure, batchAliveProbe,
    batchReuseSend, batchStaleEof, batchReuseNoResponse, batchReuseDeadline, batchRetryOnce,
    batchRetryImpossible, finishBatchStage,
  }
  action stutter = all { st.stage == STAGE_DONE, st' = st }

  // ---------------------------------------------------------------- safety
  // One effective owner; bind after SessionHost init; teardown before release; an
  // idempotent POSIX Stop never unlinks the successor's socket path.
  val endpointExclusive: bool = and {
    st.owner >= NONE, st.owner <= GEN2, st.listening >= NONE, st.listening <= GEN2,
    st.hostReady >= NONE, st.hostReady <= GEN2,
    st.listening == NONE or st.owner == st.listening,
    st.listening == NONE or st.hostReady == st.listening,
    st.owner == NONE implies st.listening == NONE,
    st.socket == NONE or st.socket == st.listening,
    st.lateStopped == 0 or st.socket == GEN2,
  }

  // No spawn without the lease, no duplicate while an endpoint answers, security
  // rejection fails closed, and a timed-out waiter only connects.
  val coldStartSafe: bool = and {
    st.spawns >= 0, st.spawns <= 1 + st.respawned,
    st.spawns == 0 or st.spawnLease != NONE,
    st.spawns == 0 or (st.probeFirst != PROBE_REJECTED and st.probeBatch != PROBE_REJECTED),
    st.lease >= NONE, st.lease <= C_BATCH,
    st.leaseExpired == 0 or st.spawns <= 1 + st.respawned,
  }

  // Wedged implies Tainted; only post-evaluation timeout/disconnect or non-wedged taint
  // retires; cooperative timeout stays healthy; Shutdown/idle/crash never respawn.
  val retirementSound: bool = and {
    st.wedged == 0 or st.tainted == 1,
    st.siblingDrained == 0 or (st.connB == CONN_DONE and st.retireCause != RETIRE_NONE),
    isWedgedCause(st.retireCause) implies (st.wedged == 1 and st.tainted == 1),
    st.retireCause == RETIRE_TAINTED implies (st.tainted == 1 and st.wedged == 0),
    st.respawned >= 0, st.respawned <= 1,
    st.respawned == 0 or isWedgedCause(st.retireCause) or st.retireCause == RETIRE_TAINTED,
    st.retireCause == RETIRE_SHUTDOWN or st.retireCause == RETIRE_IDLE
      or st.retireCause == RETIRE_CRASH implies st.respawned == 0,
    st.cooperative == 0
      or (st.retireCause == RETIRE_NONE and st.wedged == 0 and st.tainted == 0),
    st.hardKilled == 0
      or (st.connA != CONN_INFLIGHT and st.connA != CONN_DRAINING
        and st.connB != CONN_INFLIGHT and st.connB != CONN_DRAINING),
  }

  // Retirement closes idle/post-response siblings immediately, drains only an already
  // in-flight sibling, and never admits a post-boundary Execute on a live sibling.
  val siblingClosure: bool = and {
    st.retireCause == RETIRE_NONE
      or (st.connA != CONN_IDLE and st.connA != CONN_RESPONDED
        and st.connA != CONN_INFLIGHT and st.connB != CONN_IDLE
        and st.connB != CONN_RESPONDED and st.connB != CONN_INFLIGHT),
    st.connA == CONN_DRAINING implies st.retireCause != RETIRE_NONE,
    st.connB == CONN_DRAINING implies st.retireCause != RETIRE_NONE,
    st.activeExec == EXEC_A implies st.connA == CONN_INFLIGHT or st.connA == CONN_DRAINING,
    st.activeExec == EXEC_B implies st.connB == CONN_INFLIGHT or st.connB == CONN_DRAINING,
  }

  // Only explicit Shutdown clears endpoint tombstones; idle/wedged/tainted/crash
  // preserve them, --reset clears one, and TTL eviction only deletes the current
  // generation's tombstone.
  val tombstoneSound: bool = and {
    st.tombstone >= NONE, st.tombstone <= GEN2,
    st.named == NAMED_LIVE2 implies st.tombstone == GEN2,
    st.named == NAMED_LOST implies (st.tombstone == GEN1 and st.resetUsed == 0),
    st.named == NAMED_RESET implies (st.resetUsed == 1 and st.tombstone == NONE),
    st.named == NAMED_LIVE1 and st.retireCause != RETIRE_NONE
      and st.retireCause != RETIRE_SHUTDOWN implies st.tombstone == GEN1,
    st.clearedBy == CLEAR_SHUTDOWN implies st.retireCause == RETIRE_SHUTDOWN,
    st.clearedBy == CLEAR_TTL_CURRENT implies st.ttlDeletedGen == st.generation,
    st.ttlDeletedGen == NONE or st.ttlDeletedGen == st.generation,
  }

  // One Execute owns stdin, PullStdinStream detaches before Executed, a late chunk is
  // discarded, and a replayed Execute cannot produce a second terminal response.
  val multiplexSound: bool = and {
    st.activeExec == EXEC_NONE or st.activeExec == EXEC_A or st.activeExec == EXEC_B,
    st.stdinPhase == STDIN_EXECUTED implies (st.activeExec == EXEC_NONE and st.pullDetached == 1),
    st.stdinPhase == STDIN_REQUESTED implies st.activeExec != EXEC_NONE,
    st.stdinPhase == STDIN_ROUTED implies st.activeExec != EXEC_NONE,
    st.misroutedChunks == 0,
    st.pullDetached == 0 or st.stdinPhase == STDIN_DETACHED
      or st.stdinPhase == STDIN_EXECUTED,
  }

  // One-shot owns no shared endpoint, never joins the shared daemon, never respawns, and
  // a collision fails closed before spawn.
  val oneshotIsolation: bool = and {
    st.oneshotSpawns >= 0, st.oneshotSpawns <= 1, st.oneshotOwner == 0,
    st.oneshotRespawns == 0, st.oneshotShared == 0,
    st.oneshot == ONESHOT_COLLISION implies st.oneshotSpawns == 0,
    (st.oneshot == ONESHOT_RUNNING or st.oneshot == ONESHOT_SERVED
      or st.oneshot == ONESHOT_STOPPED) implies st.oneshotSpawns == 1,
  }

  // At most one retry, only for .not_delivered or a reused .eof_before_response;
  // .no_response/.deadline close the stream, and reuse requires an alive probe.
  val batchRetrySound: bool = and {
    st.batchRetries >= 0, st.batchRetries <= 1, st.batchReused >= 0, st.batchReused <= 1,
    st.batchBadReuse == 0,
    st.batchReused == 0 or st.aliveProbe == 1,
    st.retryCause == RETRY_NONE or st.retryCause == RETRY_NOT_DELIVERED
      or st.retryCause == RETRY_REUSED_EOF,
    st.retryCause == RETRY_REUSED_EOF implies st.batchReused == 1,
    st.batchRetries == 1 implies st.batch == BATCH_RECONNECTED,
    st.retryFrom == BATCH_OFF or st.retryFrom == BATCH_STALE_EOF
      or st.retryFrom == BATCH_NOT_DELIVERED,
  }

  val safety: bool = and {
    endpointExclusive, coldStartSafe, retirementSound, siblingClosure,
    tombstoneSound, multiplexSound, oneshotIsolation, batchRetrySound,
  }

  // ------------------------------------------------- reachability witnesses
  val observeColdLease: bool =
    st.stage == STAGE_COLD and st.spawns == 1 and st.spawnLease != NONE and st.lease != NONE
  val observeBusyAttach: bool =
    st.probeBatch == PROBE_CONNECTED and st.listening == GEN1 and st.spawns == 1
  val observeEndpointOwner: bool =
    st.owner == GEN1 and st.listening == GEN1 and st.hostReady == GEN1 and st.socket == GEN1
  val observeSiblingIdleClosed: bool =
    (isWedgedCause(st.retireCause) or st.retireCause == RETIRE_TAINTED)
      and st.connA == CONN_DONE and st.connB == CONN_DONE and st.siblingDrained == 0
  val observeSiblingDraining: bool =
    st.retireCause != RETIRE_NONE and st.connB == CONN_DRAINING
  val observeSiblingDrained: bool =
    st.siblingDrained == 1 and st.connB == CONN_DONE and st.activeExec == EXEC_NONE
  val observeWedgeTimeout: bool =
    st.retireCause == RETIRE_WEDGED_TIMEOUT and st.wedged == 1 and st.tainted == 1
  val observeWedgeDisconnect: bool =
    st.retireCause == RETIRE_WEDGED_DISCONNECT and st.wedged == 1 and st.tainted == 1
  val observeTaintedDrain: bool =
    st.retireCause == RETIRE_TAINTED and st.tainted == 1 and st.wedged == 0 and st.respawned == 1
  val observeCooperativeTimeout: bool =
    st.cooperative == 1 and st.retireCause == RETIRE_NONE and st.wedged == 0
  val observeShutdownNoRespawn: bool =
    st.retireCause == RETIRE_SHUTDOWN and st.respawned == 0
      and st.clearedBy == CLEAR_SHUTDOWN and st.stage == STAGE_NAMED
  val observeIdempotentStop: bool =
    st.lateStopped == 1 and st.socket == GEN2 and st.listening == GEN2 and st.stopCalls == 2
  val observeOneshotCollision: bool =
    st.oneshot == ONESHOT_COLLISION and st.oneshotSpawns == 0
  val observeOneshotIsolated: bool =
    st.oneshot == ONESHOT_STOPPED and st.oneshotSpawns == 1 and st.oneshotOwner == 0
      and st.oneshotShared == 0 and st.oneshotRespawns == 0
  val observeNamedLoss: bool =
    st.named == NAMED_LOST and st.tombstone == GEN1 and st.resetUsed == 0
  val observeNamedReset: bool =
    st.named == NAMED_RESET and st.tombstone == NONE and st.resetUsed == 1
  val observeTtlStale: bool =
    st.sweep == SWEEP_STALE and st.tombstone == GEN1 and st.generation == GEN2
  val observeTtlCurrent: bool =
    st.sweep == SWEEP_CURRENT and st.ttlDeletedGen == GEN2 and st.tombstone == NONE
  val observeStdinDetached: bool =
    st.pullDetached == 1 and st.stdinPhase == STDIN_DETACHED and st.activeExec != EXEC_NONE
  val observeLateDiscard: bool =
    st.lateDiscarded == 1 and st.activeExec == EXEC_NONE and st.stdinPhase == STDIN_EXECUTED and st.misroutedChunks == 0
  val observeBatchStaleRetry: bool =
    st.batch == BATCH_RECONNECTED and st.batchRetries == 1
      and st.retryCause == RETRY_REUSED_EOF and st.retryFrom == BATCH_STALE_EOF
  val observeBatchNoRetry: bool =
    st.batch == BATCH_NO_RESPONSE and st.batchRetries == 0 and st.batchReused == 1
  val observeBatchDeadline: bool =
    st.batch == BATCH_DEADLINE and st.batchRetries == 0 and st.batchReused == 1
  val observeBatchFreshEof: bool =
    st.batch == BATCH_FAILED and st.retryCause == RETRY_NONE and st.batchReused == 0
}
