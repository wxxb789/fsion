module endpoint {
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
  pure val CONN_PENDING = 2
  pure val CONN_INFLIGHT = 3
  pure val CONN_DRAINING = 4
  pure val CONN_RESPONDED = 5
  pure val CONN_CLOSED = 6
  pure val CONN_DONE = 7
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
  pure val NAMED_CHECKED = 1
  pure val NAMED_ACQUIRED = 2
  pure val NAMED_LOST = 3
  pure val NAMED_RESET = 4
  pure val NAMED_LIVE1 = 5
  pure val NAMED_LIVE = 6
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
  pure val ONESHOT_OWNER = 1
  pure val BATCH_OFF = 0
  pure val BATCH_SENT_FRESH = 1
  pure val BATCH_SENT_REUSED = 2
  pure val BATCH_INFLIGHT = 3
  pure val BATCH_DELIVERED = 4
  pure val BATCH_STALE_EOF = 5
  pure val BATCH_NO_RESPONSE = 6
  pure val BATCH_DEADLINE = 7
  pure val BATCH_NOT_DELIVERED = 8
  pure val BATCH_KILLED = 9
  pure val BATCH_RECONNECTED = 10
  pure val BATCH_FAILED = 11
  pure val BATCH_OUTCOME_UNKNOWN = 12
  pure val BATCH_POLICY_REPLAYABLE = 0
  pure val BATCH_POLICY_NON_REPLAYABLE = 1
  pure val RETRY_NONE = 0
  pure val RETRY_NOT_DELIVERED = 1
  pure val RETRY_REUSED_EOF = 2
  pure val STREAM_OFF = 0
  pure val STREAM_OPEN = 1
  pure val STREAM_CHUNKING = 2
  pure val STREAM_TERMINAL = 3
  pure val STREAM_DISCONNECTED = 4
  pure val STAGE_COLD = 0
  pure val STAGE_SERVE = 1
  pure val STAGE_RETIRE = 2
  pure val STAGE_NAMED = 3
  pure val STAGE_ONESHOT = 4
  pure val STAGE_BATCH = 5
  pure val STAGE_DONE = 6
  pure val STAGE_STREAM = 7

  type State = {
    stage: int, probeFirst: int, probeBatch: int, busyAttach: int, lease: int, leaseExpired: int,
    spawns: int, spawnLease: int, generation: int, hostReady: int, owner: int,
    listening: int, socket: int, stopCalls: int, lateStopped: int,
    connA: int, connB: int, pendingClosed: int, activeExec: int, pullDetached: int, stdinPhase: int,
    stdinChunks: int, lateRouted: int, lateDiscards: int, execA: int, execB: int, respA: int, respB: int,
    retireCause: int, wedged: int, tainted: int, respawned: int, hardKilled: int,
    crashKilled: int, siblingDrained: int, cooperative: int,
    named: int, tombstone: int, clearedBy: int, resetUsed: int, checkedGen: int,
    sweep: int, ttlDeletedGen: int,
    oneshot: int, oneshotSpawns: int, oneshotOwner: int,
    batch: int, batchExecs: int, batchResps: int, batchRetries: int, batchPolicy: int,
    batchReused: int, batchAliveProbe: int, batchKilledInFlight: int,
    retryCause: int, retryFrom: int,
    stream: int, streamChunks: int, streamTerminal: int, streamDisconnected: int,
    finished: int,
  }

  var st: State

  pure def isWedgedCause(v: int): bool =
    v == RETIRE_WEDGED_TIMEOUT or v == RETIRE_WEDGED_DISCONNECT
  pure def keepsTombstone(v: int): bool =
    v == RETIRE_WEDGED_TIMEOUT or v == RETIRE_WEDGED_DISCONNECT or v == RETIRE_TAINTED
      or v == RETIRE_IDLE or v == RETIRE_CRASH
  pure def keepAlive(v: int): bool =
    v == CONN_IDLE or v == CONN_RESPONDED
  pure def retireConn(v: int): int =
    if (v == CONN_INFLIGHT) CONN_DRAINING
    else if (keepAlive(v)) CONN_CLOSED
    else v
  pure def closeConn(v: int): int =
    if (v == CONN_ABSENT or v == CONN_CLOSED or v == CONN_DONE) v else CONN_CLOSED
  pure def terminalBatch(v: int): bool =
    v == BATCH_NO_RESPONSE or v == BATCH_DEADLINE or v == BATCH_RECONNECTED
      or v == BATCH_FAILED or v == BATCH_DELIVERED or v == BATCH_OUTCOME_UNKNOWN
  pure def tombstoneAfterRetirement(namedState: int, cause: int, current: int): int =
    if ((namedState == NAMED_LIVE1 or namedState == NAMED_LIVE) and keepsTombstone(cause)) GEN1
    else if (cause == RETIRE_SHUTDOWN) NONE
    else current

  def retiringState(cause: int, triggerA: int, a: int, b: int): State =
    st
      .with("retireCause", cause)
      .with("connA", if (triggerA == 1) CONN_CLOSED else retireConn(a))
      .with("connB", if (triggerA == 1) retireConn(b) else CONN_CLOSED)   // mutant:sibling-idle-close
      .with("tombstone", tombstoneAfterRetirement(st.named, cause, st.tombstone))

  action init = all {
    st' = {
      stage: STAGE_COLD, probeFirst: PROBE_UNKNOWN, probeBatch: PROBE_UNKNOWN, busyAttach: 0,
      lease: NONE, leaseExpired: 0, spawns: 0, spawnLease: NONE, generation: NONE,
      hostReady: NONE, owner: NONE, listening: NONE, socket: NONE, stopCalls: 0,
      lateStopped: 0, connA: CONN_ABSENT, connB: CONN_ABSENT, activeExec: EXEC_NONE,
      pendingClosed: 0,
      pullDetached: 0, stdinPhase: STDIN_NONE, stdinChunks: 0, lateRouted: 0, lateDiscards: 0,
      execA: 0, execB: 0, respA: 0, respB: 0, retireCause: RETIRE_NONE,
      wedged: 0, tainted: 0, respawned: 0, hardKilled: 0, crashKilled: 0,
      siblingDrained: 0, cooperative: 0, named: NAMED_FREE, tombstone: NONE,
      clearedBy: CLEAR_NONE, resetUsed: 0, checkedGen: NONE, sweep: SWEEP_NONE,
      ttlDeletedGen: NONE, oneshot: ONESHOT_OFF, oneshotSpawns: 0, oneshotOwner: 0,
      batch: BATCH_OFF, batchExecs: 0, batchResps: 0, batchPolicy: BATCH_POLICY_REPLAYABLE,
      batchRetries: 0, batchReused: 0,
      batchAliveProbe: 0, batchKilledInFlight: 0, retryCause: RETRY_NONE,
      retryFrom: BATCH_OFF,
      stream: STREAM_OFF, streamChunks: 0, streamTerminal: 0, streamDisconnected: 0,
      finished: 0,
    },
  }

  action probeFirstNotFound = all {
    st.stage == STAGE_COLD, st.probeFirst == PROBE_UNKNOWN, st.listening == NONE,
    st' = st.with("probeFirst", PROBE_NOT_FOUND) }
  action probeFirstBusy = all {
    st.stage == STAGE_COLD, st.probeFirst == PROBE_UNKNOWN, st.listening != NONE,
    st' = st.with("probeFirst", PROBE_BUSY) }
  action probeBatchNotFound = all {
    st.stage == STAGE_COLD, st.probeBatch == PROBE_UNKNOWN, st.listening == NONE,
    st' = st.with("probeBatch", PROBE_NOT_FOUND) }
  action probeBatchBusy = all {
    st.stage == STAGE_COLD, st.probeBatch == PROBE_UNKNOWN, st.listening != NONE,
    st' = st.with("probeBatch", PROBE_BUSY).with("busyAttach", 1) }
  action probeRejected = all {
    st.stage == STAGE_COLD, st.probeFirst == PROBE_UNKNOWN,
    st.probeBatch == PROBE_UNKNOWN, st.listening == NONE,
    st' = st.with("probeFirst", PROBE_REJECTED).with("probeBatch", PROBE_REJECTED) }
  action acquireLeaseFirst = all {
    st.stage == STAGE_COLD, st.lease == NONE, st.leaseExpired == 0,
    st.probeFirst == PROBE_NOT_FOUND, st.probeBatch != PROBE_REJECTED,
    st.generation == NONE,
    st' = st.with("lease", C_FIRST) }
  action acquireLeaseBatch = all {
    st.stage == STAGE_COLD, st.lease == NONE, st.leaseExpired == 0,
    st.probeBatch == PROBE_NOT_FOUND, st.probeFirst != PROBE_REJECTED,
    st.generation == NONE,
    st' = st.with("lease", C_BATCH) }
  action leaseWaiterTimeout = all {
    st.stage == STAGE_COLD, st.lease == C_FIRST, st.leaseExpired == 0,
    st' = st.with("leaseExpired", 1) }
  action reprobeFirst = all {
    st.stage == STAGE_COLD, st.lease == C_FIRST, st.probeFirst == PROBE_NOT_FOUND,
    st.listening != NONE, st' = st.with("probeFirst", PROBE_CONNECTED) }
  action reprobeBatch = all {
    st.stage == STAGE_COLD, st.lease == C_BATCH, st.probeBatch == PROBE_NOT_FOUND,
    st.listening != NONE, st' = st.with("probeBatch", PROBE_CONNECTED) }
  action spawnGen1 = all {
    st.stage == STAGE_COLD, st.generation == NONE, st.listening == NONE,
    st.probeFirst != PROBE_REJECTED, st.probeBatch != PROBE_REJECTED,
    st.lease != NONE and ((st.lease == C_FIRST and st.probeFirst == PROBE_NOT_FOUND) or (st.lease == C_BATCH and st.probeBatch == PROBE_NOT_FOUND)),   // mutant:cold-start-lease
    st' = st.with("spawns", 1).with("generation", GEN1).with("spawnLease", st.lease) }
  action acquireOwnerGen1 = all {
    st.stage == STAGE_COLD, st.generation == GEN1, st.owner == NONE,
    st' = st.with("owner", GEN1) }
  action initializeHostGen1 = all {
    st.stage == STAGE_COLD, st.owner == GEN1, st.hostReady == NONE,
    st' = st.with("hostReady", GEN1) }
  action bindListenerGen1 = all {
    st.stage == STAGE_COLD, st.owner == GEN1,
    st.hostReady == GEN1,   // mutant:bind-after-init
    st.listening == NONE, st' = st.with("listening", GEN1).with("socket", GEN1) }
  action connectExistingFirst = all {
    st.stage == STAGE_COLD, st.listening == GEN1, st.lease == C_FIRST,
    st.probeFirst == PROBE_CONNECTED, st' = st.with("lease", NONE) }
  action connectExistingBatch = all {
    st.stage == STAGE_COLD, st.listening == GEN1, st.lease == C_BATCH,
    st.probeBatch == PROBE_CONNECTED, st' = st.with("lease", NONE) }
  action connectBusyBatch = all {
    st.stage == STAGE_COLD, st.listening == GEN1, st.busyAttach == 1,
    st.probeBatch == PROBE_BUSY, st' = st.with("probeBatch", PROBE_CONNECTED) }
  action releaseLease = all {
    st.stage == STAGE_COLD, st.lease != NONE, st.spawns == 1, st.listening == GEN1,
    st' = st.with("lease", NONE) }
  action beginServe = all {
    st.stage == STAGE_COLD, st.generation == GEN1, st.owner == GEN1,
    st.hostReady == GEN1, st.listening == GEN1,
    st.probeFirst != PROBE_REJECTED, st.probeBatch != PROBE_REJECTED,
    st' = st.with("stage", STAGE_SERVE) }
  action finishRejected = all {
    st.stage == STAGE_COLD,
    st.probeFirst == PROBE_REJECTED or st.probeBatch == PROBE_REJECTED,
    st' = st.with("stage", STAGE_ONESHOT) }

  action openA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_ABSENT, st.retireCause == RETIRE_NONE,
    st' = st.with("connA", CONN_IDLE) }
  action openB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_ABSENT, st.retireCause == RETIRE_NONE,
    st' = st.with("connB", CONN_IDLE) }
  action namedClaim = all {
    st.stage == STAGE_SERVE, st.named == NAMED_FREE, st.listening == GEN1,
    st.retireCause == RETIRE_NONE,
    st' = st.with("named", NAMED_LIVE1).with("tombstone", GEN1) }
  action takeRequestA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_IDLE, st.retireCause == RETIRE_NONE,
    st' = st.with("connA", CONN_PENDING) }
  action takeRequestB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_IDLE, st.retireCause == RETIRE_NONE,
    st' = st.with("connB", CONN_PENDING) }
  action admitA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_PENDING, st.retireCause == RETIRE_NONE,
    st.activeExec == EXEC_NONE,
    st' = st.with("connA", CONN_INFLIGHT).with("activeExec", EXEC_A)
      .with("stdinPhase", STDIN_ACTIVE).with("pullDetached", 0) }
  action admitB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_PENDING, st.retireCause == RETIRE_NONE,
    st.activeExec == EXEC_NONE,
    st' = st.with("connB", CONN_INFLIGHT).with("activeExec", EXEC_B)
      .with("stdinPhase", STDIN_ACTIVE).with("pullDetached", 0) }
  action admitSiblingB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_PENDING, st.retireCause == RETIRE_NONE,
    st.activeExec != EXEC_NONE, st' = st.with("connB", CONN_INFLIGHT) }
  action requestStdin = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE, st.stdinPhase == STDIN_ACTIVE,
    st' = st.with("stdinPhase", STDIN_REQUESTED) }
  action routeStdinChunk = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE, st.stdinPhase == STDIN_REQUESTED,
    st' = st.with("stdinPhase", STDIN_ROUTED).with("stdinChunks", st.stdinChunks + 1) }
  action detachPull = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE,
    st.stdinPhase != STDIN_DETACHED, st.stdinPhase != STDIN_EXECUTED,
    st' = st.with("stdinPhase", STDIN_DETACHED).with("pullDetached", 1) }
  action finishExecA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,   // mutant:duplicate-execution
    st.pullDetached == 1,   // mutant:detach-before-executed
    st' = st.with("connA", CONN_RESPONDED).with("execA", st.execA + 1)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED) }
  action finishExecB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_INFLIGHT, st.pullDetached == 1,
    st' = if (st.activeExec == EXEC_B)
      st.with("connB", CONN_RESPONDED).with("execB", st.execB + 1)
        .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED)
      else st.with("connB", CONN_RESPONDED).with("execB", st.execB + 1) }
  action sendResponseA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_RESPONDED, st.respA == 0,   // mutant:duplicate-response
    st' = st.with("respA", st.respA + 1).with("connA", CONN_DONE) }
  action sendResponseB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_RESPONDED, st.respB == 0,
    st' = st.with("respB", 1).with("connB", CONN_DONE) }
  action lateStdinChunk = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE,
    st.stdinPhase == STDIN_EXECUTED, st.lateRouted == 0, st.lateDiscards == 0,
    st' = st.with("lateRouted", 0).with("lateDiscards", st.lateDiscards + 1),   // mutant:late-chunk-discard
  }
  action cooperativeTimeout = all {
    st.stage == STAGE_SERVE, st.activeExec != EXEC_NONE, st.pullDetached == 1,
    st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st
      .with("connA", if (st.activeExec == EXEC_A) CONN_DONE else st.connA)
      .with("connB", if (st.activeExec == EXEC_B) CONN_DONE else st.connB)
      .with("execA", if (st.activeExec == EXEC_A) 1 else st.execA)
      .with("execB", if (st.activeExec == EXEC_B) 1 else st.execB)
      .with("respA", if (st.activeExec == EXEC_A) 1 else st.respA)
      .with("respB", if (st.activeExec == EXEC_B) 1 else st.respB)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED)
      .with("cooperative", 1).with("retireCause", RETIRE_NONE) }   // mutant:cooperative-not-retire
  action finishCooperative = all {
    st.stage == STAGE_SERVE, st.cooperative == 1, st.retireCause == RETIRE_NONE,
    st' = st.with("stage", STAGE_DONE).with("finished", 1) }

  action triggerWedgeTimeoutA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_WEDGED_TIMEOUT, 1, st.connA, st.connB)
      .with("wedged", 1).with("tainted", 1).with("execA", 1).with("respA", 1)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED) }
  action triggerWedgeDisconnectA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_WEDGED_DISCONNECT, 1, st.connA, st.connB)
      .with("wedged", 1).with("tainted", 1).with("execA", 1).with("respA", 1)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED) }
  action triggerTaintedA = all {
    st.stage == STAGE_SERVE, st.connA == CONN_INFLIGHT, st.activeExec == EXEC_A,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_TAINTED, 1, st.connA, st.connB)
      .with("tainted", 1).with("execA", 1).with("respA", 1)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED) }
  action triggerWedgeTimeoutB = all {
    st.stage == STAGE_SERVE, st.connB == CONN_INFLIGHT, st.activeExec == EXEC_B,
    st.pullDetached == 1, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = retiringState(RETIRE_WEDGED_TIMEOUT, 0, st.connA, st.connB)
      .with("wedged", 1).with("tainted", 1).with("execB", 1).with("respB", 1)
      .with("activeExec", EXEC_NONE).with("stdinPhase", STDIN_EXECUTED) }
  action explicitShutdown = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE,
    st.connA != CONN_INFLIGHT, st.connB != CONN_INFLIGHT,
    st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("retireCause", RETIRE_SHUTDOWN)
      .with("connA", closeConn(st.connA)).with("connB", closeConn(st.connB))
      .with("tombstone", NONE).with("clearedBy", CLEAR_SHUTDOWN) }
  action idleTtlStop = all {
    st.stage == STAGE_SERVE, st.activeExec == EXEC_NONE,
    st.connA != CONN_INFLIGHT, st.connB != CONN_INFLIGHT,
    st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("retireCause", RETIRE_IDLE)
      .with("connA", closeConn(st.connA)).with("connB", closeConn(st.connB))
      .with("tombstone", tombstoneAfterRetirement(st.named, RETIRE_IDLE, st.tombstone)) }   // mutant:tombstone-only-shutdown
  action crashStop = all {
    st.stage == STAGE_SERVE, st.retireCause == RETIRE_NONE, st.cooperative == 0,
    st' = st.with("retireCause", RETIRE_CRASH)
      .with("connA", closeConn(st.connA)).with("connB", closeConn(st.connB))
      .with("crashKilled", 1).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_DETACHED).with("pullDetached", 1)
      .with("tombstone", tombstoneAfterRetirement(st.named, RETIRE_CRASH, st.tombstone))
      .with("batch", if (st.batch == BATCH_INFLIGHT) BATCH_KILLED else st.batch)
      .with("batchKilledInFlight", if (st.batch == BATCH_INFLIGHT) 1 else st.batchKilledInFlight) }
  action beginRetire = all {
    st.stage == STAGE_SERVE, st.retireCause != RETIRE_NONE, st.cooperative == 0,
    st' = st.with("stage", STAGE_RETIRE) }

  action closePendingA = all {
    st.stage == STAGE_RETIRE, st.connA == CONN_PENDING,
    st' = st.with("connA", CONN_CLOSED).with("pendingClosed", 1) }   // mutant:pending-exit1
  action closePendingB = all {
    st.stage == STAGE_RETIRE, st.connB == CONN_PENDING,
    st' = st.with("connB", CONN_CLOSED).with("pendingClosed", 1) }
  action detachDrainingSiblingB = all {
    st.stage == STAGE_RETIRE, st.connB == CONN_DRAINING, st.activeExec == EXEC_B,
    st.stdinPhase != STDIN_DETACHED, st.stdinPhase != STDIN_EXECUTED,
    st' = st.with("stdinPhase", STDIN_DETACHED).with("pullDetached", 1) }
  action completeSiblingDrainingB = all {
    st.stage == STAGE_RETIRE, st.connB == CONN_DRAINING,
    st.activeExec != EXEC_B or (st.pullDetached == 1 and st.stdinPhase == STDIN_DETACHED),
    st' = st.with("connB", CONN_DONE).with("execB", 1)
      .with("respB", 1).with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_EXECUTED).with("siblingDrained", 1) }
  action hardKillDrain = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.hardKilled == 0,
    st' = st.with("hardKilled", 1)
      .with("connA", if (st.connA == CONN_ABSENT) CONN_ABSENT else CONN_CLOSED)
      .with("connB", if (st.connB == CONN_ABSENT) CONN_ABSENT else CONN_CLOSED)
      .with("activeExec", EXEC_NONE)
      .with("stdinPhase", STDIN_DETACHED).with("pullDetached", 1)
      .with("batch", if (st.batch == BATCH_INFLIGHT) BATCH_KILLED else st.batch)
      .with("batchKilledInFlight", if (st.batch == BATCH_INFLIGHT) 1 else st.batchKilledInFlight) }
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
  action lateStopGen1 = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE, st.stopCalls == 1,
    st.socket == GEN2, st.lateStopped == 0,
    st' = st.with("lateStopped", 1).with("stopCalls", 2).with("socket", st.socket) }   // mutant:idempotent-socket
  action beginNamedStage = all {
    st.stage == STAGE_RETIRE, st.retireCause != RETIRE_NONE,
    (st.retireCause != RETIRE_WEDGED_TIMEOUT and st.retireCause != RETIRE_WEDGED_DISCONNECT
      and st.retireCause != RETIRE_TAINTED and st.owner == NONE)
      or (st.respawned == 1 and st.generation == GEN2 and st.owner == GEN2
        and st.listening == GEN2),
    st' = st.with("stage", STAGE_NAMED) }

  action namedCheck = all {
    st.stage == STAGE_NAMED,
    st.named == NAMED_FREE or st.named == NAMED_LIVE1,
    st.tombstone == GEN1,
    st' = st.with("named", NAMED_CHECKED).with("checkedGen", GEN1) }
  action namedAcquire = all {
    st.stage == STAGE_NAMED, st.named == NAMED_CHECKED,
    st' = st.with("named", NAMED_ACQUIRED) }
  action concurrentReset = all {
    st.stage == STAGE_NAMED,
    st.named == NAMED_CHECKED or st.named == NAMED_ACQUIRED,
    st.tombstone != NONE, st.resetUsed == 0,
    st' = st.with("tombstone", GEN2).with("clearedBy", CLEAR_RESET)
      .with("resetUsed", 1).with("sweep", SWEEP_NONE) }
  action namedReset = all {
    st.stage == STAGE_NAMED,
    st.named == NAMED_CHECKED or st.named == NAMED_ACQUIRED,
    st.resetUsed == 0, st' = st.with("tombstone", NONE).with("clearedBy", CLEAR_RESET)
      .with("resetUsed", 1).with("named", NAMED_RESET).with("sweep", SWEEP_NONE) }
  action namedResetLive = all {
    st.stage == STAGE_NAMED, st.named == NAMED_RESET,
    st' = st.with("named", NAMED_LIVE).with("tombstone", GEN2).with("generation", GEN2)
      .with("checkedGen", GEN2) }
  action namedAttach = all {
    st.stage == STAGE_NAMED, st.named == NAMED_ACQUIRED,
    st' = if (st.generation == GEN2 and st.checkedGen == st.generation
      and st.tombstone == st.generation)
      st.with("named", NAMED_LIVE).with("tombstone", GEN2)
      else st.with("named", NAMED_LOST) }   // mutant:generation-loss-before-acquire
  action namedFresh = all {
    st.stage == STAGE_NAMED, st.named == NAMED_FREE, st.tombstone == NONE,
    st.generation == GEN2,
    st' = st.with("named", NAMED_LIVE).with("tombstone", GEN2).with("checkedGen", GEN2) }
  action ttlSweepStale = all {
    st.stage == STAGE_NAMED, st.generation == GEN2, st.tombstone == GEN1,
    st.sweep == SWEEP_NONE,
    st' = st.with("sweep", SWEEP_STALE) }   // mutant:ttl-stale-delete
  action ttlSweepCurrent = all {
    st.stage == STAGE_NAMED, st.generation == GEN2,
    st.tombstone == GEN2,   // mutant:ttl-current-generation-only
    st' = st.with("tombstone", NONE).with("clearedBy", CLEAR_TTL_CURRENT)
      .with("ttlDeletedGen", st.tombstone).with("named", NAMED_FREE)
      .with("sweep", SWEEP_CURRENT) }
  action finishNamedStage = all {
    st.stage == STAGE_NAMED,
    st.named == NAMED_LOST or st.named == NAMED_RESET or st.named == NAMED_LIVE
      or st.named == NAMED_LIVE1
      or st.named == NAMED_FREE,
    st' = st.with("stage", STAGE_ONESHOT) }

  action oneshotCollision = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_OFF, st.listening != NONE,
    st' = st.with("oneshot", ONESHOT_COLLISION) }
  action oneshotPrivateSpawn = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_OFF, st.listening == NONE,
    st.oneshotOwner == 0,
    st' = st.with("oneshot", ONESHOT_RUNNING).with("oneshotSpawns", 1)
      .with("oneshotOwner", ONESHOT_OWNER) }   // mutant:oneshot-isolation
  action oneshotServe = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_RUNNING,
    st.oneshotOwner == ONESHOT_OWNER, st' = st.with("oneshot", ONESHOT_SERVED) }
  action oneshotStop = all {
    st.stage == STAGE_ONESHOT, st.oneshot == ONESHOT_SERVED,
    st' = st.with("oneshot", ONESHOT_STOPPED).with("oneshotOwner", 0) }
  pure val freshBatchTransition: State = {
    stage: STAGE_BATCH, probeFirst: PROBE_UNKNOWN, probeBatch: PROBE_UNKNOWN, busyAttach: 0,
    lease: NONE, leaseExpired: 0, spawns: 1, spawnLease: C_FIRST,
    generation: GEN2, hostReady: GEN2, owner: GEN2, listening: GEN2, socket: GEN2,
    stopCalls: 0, lateStopped: 0, connA: CONN_ABSENT, connB: CONN_ABSENT,
    pendingClosed: 0,
    activeExec: EXEC_NONE, pullDetached: 0, stdinPhase: STDIN_NONE,
    stdinChunks: 0, lateRouted: 0, lateDiscards: 0, execA: 0, execB: 0, respA: 0, respB: 0,
    retireCause: RETIRE_NONE, wedged: 0, tainted: 0, respawned: 0,
    hardKilled: 0, crashKilled: 0, siblingDrained: 0, cooperative: 0,
    named: NAMED_FREE, tombstone: NONE, clearedBy: CLEAR_NONE, resetUsed: 0,
    checkedGen: NONE, sweep: SWEEP_NONE, ttlDeletedGen: NONE,
    oneshot: ONESHOT_OFF, oneshotSpawns: 0, oneshotOwner: 0,
    batch: BATCH_OFF, batchExecs: 0, batchResps: 0, batchRetries: 0,
    batchPolicy: BATCH_POLICY_REPLAYABLE, batchReused: 0, batchAliveProbe: 0,
    batchKilledInFlight: 0, retryCause: RETRY_NONE, retryFrom: BATCH_OFF,
    stream: STREAM_OFF, streamChunks: 0, streamTerminal: 0, streamDisconnected: 0,
    finished: 0,
  }

  action beginBatchStage = all {
    st.stage == STAGE_ONESHOT,
    st.oneshot == ONESHOT_COLLISION or st.oneshot == ONESHOT_STOPPED,
    st' = freshBatchTransition
      .with("oneshot", st.oneshot)
      .with("oneshotSpawns", if (st.oneshot == ONESHOT_COLLISION) 0 else 1) }

  action batchStartFresh = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_OFF,
    st' = st.with("batch", BATCH_SENT_FRESH) }
  action batchUseNonReplayablePolicy = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_OFF,
    st.batchPolicy == BATCH_POLICY_REPLAYABLE,
    st' = st.with("batchPolicy", BATCH_POLICY_NON_REPLAYABLE) }
  action batchStartReused = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_OFF,
    st.batchReused == 0, st.batchAliveProbe == 1,   // mutant:batch-reuse-without-probe
    st' = st.with("batch", BATCH_SENT_REUSED).with("batchReused", 1) }
  action batchProbeAlive = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_OFF, st.batchAliveProbe == 0,
    st' = st.with("batchAliveProbe", 1) }
  action batchExecute = all {
    st.stage == STAGE_BATCH,
    st.batch == BATCH_SENT_FRESH or st.batch == BATCH_SENT_REUSED,
    st.batchExecs == 0,
    st' = st.with("batch", BATCH_INFLIGHT).with("batchExecs", 1) }
  action batchDeliver = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_INFLIGHT,
    st' = st.with("batch", BATCH_DELIVERED).with("batchResps", 1) }
  action batchStaleEof = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_STALE_EOF) }
  action batchFreshEof = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_SENT_FRESH,
    st.batchPolicy == BATCH_POLICY_REPLAYABLE,
    st' = st.with("batch", BATCH_FAILED) }
  action batchNoResponse = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_SENT_REUSED,
    st.batchPolicy == BATCH_POLICY_REPLAYABLE,
    st' = st.with("batch", BATCH_NO_RESPONSE) }
  action batchDeadline = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_DEADLINE) }
  action batchNotDelivered = all {
    st.stage == STAGE_BATCH,
    st.batch == BATCH_SENT_FRESH or st.batch == BATCH_SENT_REUSED,
    st' = st.with("batch", BATCH_NOT_DELIVERED) }
  action batchKilled = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_INFLIGHT, st.batchKilledInFlight == 0,
    st' = st.with("batch", BATCH_KILLED).with("batchKilledInFlight", 1) }
  action batchRetryOnce = all {
    st.stage == STAGE_BATCH,
    st.batchPolicy == BATCH_POLICY_REPLAYABLE,   // mutant:batch-non-replayable-retry
    (st.batch == BATCH_KILLED and st.batchReused == 1) or st.batch == BATCH_STALE_EOF,   // mutant:batch-retry-cause
    st.batchRetries == 0,
    st' = st.with("batch", BATCH_RECONNECTED).with("batchRetries", 1)
      .with("retryFrom", st.batch)
      .with("retryCause", RETRY_REUSED_EOF) }
  action batchRetryNotDelivered = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_NOT_DELIVERED,
    st.batchRetries == 0,
    st' = st.with("batch", BATCH_RECONNECTED).with("batchRetries", 1)
      .with("retryFrom", BATCH_NOT_DELIVERED).with("retryCause", RETRY_NOT_DELIVERED) }
  action batchRetryExec = all {
    st.stage == STAGE_BATCH, st.batch == BATCH_RECONNECTED,
    st.batchResps == 0,
    st' = st.with("batch", BATCH_DELIVERED).with("batchResps", 1)
      .with("batchExecs", st.batchExecs + 1) }
  action batchRetryImpossible = all {
    st.stage == STAGE_BATCH,
    (st.batchPolicy == BATCH_POLICY_REPLAYABLE
      and ((st.batch == BATCH_KILLED and (st.batchReused == 0 or st.listening != GEN2))
        or ((st.batch == BATCH_STALE_EOF) and st.listening != GEN2)))
      or (st.batch == BATCH_NOT_DELIVERED and st.listening != GEN2),
    st.batchRetries == 0,
    st' = st.with("batch", BATCH_FAILED) }
  action batchOutcomeUnknown = all {
    st.stage == STAGE_BATCH,
    st.batchPolicy == BATCH_POLICY_NON_REPLAYABLE,
    st.batchRetries == 0,
    st.batch == BATCH_SENT_FRESH or st.batch == BATCH_SENT_REUSED
      or st.batch == BATCH_KILLED or st.batch == BATCH_STALE_EOF
      or st.batch == BATCH_NO_RESPONSE,
    st' = st.with("batch", BATCH_OUTCOME_UNKNOWN) }
  action finishBatchStage = all {
    st.stage == STAGE_BATCH, terminalBatch(st.batch),
    st' = freshBatchTransition
      .with("stage", STAGE_STREAM)
      .with("batch", BATCH_DELIVERED).with("batchExecs", 1).with("batchResps", 1) }

  // Protocol v8 streaming lane. Entered from any terminal batch state with a
  // canonical reset so the earlier phases do not multiply the stream graph.
  action streamStart = all {
    st.stage == STAGE_STREAM, st.stream == STREAM_OFF,
    st' = st.with("stream", STREAM_OPEN) }
  action streamChunk = all {
    st.stage == STAGE_STREAM,
    (st.stream == STREAM_OPEN or st.stream == STREAM_CHUNKING),
    st.streamTerminal == 0, st.streamChunks < 2,   // mutant:stream-chunk-bound
    st' = st.with("stream", STREAM_CHUNKING).with("streamChunks", st.streamChunks + 1) }
  action streamTerminalFrame = all {
    st.stage == STAGE_STREAM,
    (st.stream == STREAM_OPEN or st.stream == STREAM_CHUNKING),
    st.streamTerminal == 0,
    st' = st.with("stream", STREAM_TERMINAL).with("streamTerminal", 1) }   // mutant:stream-terminal-state
  action streamDisconnectMid = all {
    st.stage == STAGE_STREAM,
    (st.stream == STREAM_OPEN or st.stream == STREAM_CHUNKING),
    st.streamTerminal == 0, st.streamDisconnected == 0,
    st' = st.with("stream", STREAM_DISCONNECTED).with("streamDisconnected", 1) }
  action finishStreamStage = all {
    st.stage == STAGE_STREAM,
    st.stream == STREAM_TERMINAL or st.stream == STREAM_DISCONNECTED,
    st' = st.with("stage", STAGE_DONE).with("finished", 1) }

  action step = any {
    probeFirstNotFound, probeFirstBusy, probeBatchNotFound, probeBatchBusy, probeRejected,
    acquireLeaseFirst, acquireLeaseBatch, leaseWaiterTimeout, reprobeFirst, reprobeBatch,
    spawnGen1, acquireOwnerGen1, initializeHostGen1, bindListenerGen1,
    connectExistingFirst, connectExistingBatch, connectBusyBatch, releaseLease, beginServe, finishRejected,
    openA, openB, namedClaim, takeRequestA, takeRequestB, admitA, admitB, admitSiblingB,
    requestStdin, routeStdinChunk, detachPull, finishExecA, finishExecB,
    sendResponseA, sendResponseB, lateStdinChunk, cooperativeTimeout, finishCooperative,
    triggerWedgeTimeoutA, triggerWedgeDisconnectA, triggerTaintedA, triggerWedgeTimeoutB,
    explicitShutdown, idleTtlStop, crashStop, beginRetire, closePendingA, closePendingB,
    detachDrainingSiblingB, completeSiblingDrainingB, hardKillDrain, teardownGen1,
    releaseOwnerGen1, respawnGen2, acquireOwnerGen2, initializeHostGen2, bindListenerGen2,
    lateStopGen1, beginNamedStage, namedCheck, namedAcquire, concurrentReset,
    namedReset, namedResetLive, namedAttach, namedFresh, ttlSweepStale, ttlSweepCurrent,
    finishNamedStage, oneshotCollision, oneshotPrivateSpawn, oneshotServe, oneshotStop,
    beginBatchStage, batchStartFresh, batchUseNonReplayablePolicy, batchStartReused, batchProbeAlive, batchExecute, batchDeliver,
    batchStaleEof, batchFreshEof, batchNoResponse, batchDeadline, batchNotDelivered, batchKilled, batchRetryOnce,
    batchRetryNotDelivered, batchRetryExec, batchRetryImpossible, batchOutcomeUnknown, finishBatchStage,
    streamStart, streamChunk, streamTerminalFrame, streamDisconnectMid, finishStreamStage,
  }
  action stutter = all { st.stage == STAGE_DONE, st' = st }

  val endpointExclusive: bool = and {
    st.owner >= NONE, st.owner <= GEN2, st.listening >= NONE, st.listening <= GEN2,
    st.hostReady >= NONE, st.hostReady <= GEN2,
    st.listening == NONE or st.owner == st.listening,
    st.listening == NONE or st.hostReady == st.listening,
    st.owner == NONE implies st.listening == NONE,
    st.socket == NONE or st.socket == st.listening,
    st.lateStopped == 0 or st.socket == GEN2,
  }

  val coldStartSafe: bool = and {
    st.spawns >= 0, st.spawns <= 1,
    st.spawns == 0 or st.spawnLease != NONE,
    st.spawns == 0 or (st.probeFirst != PROBE_REJECTED and st.probeBatch != PROBE_REJECTED),
    st.lease >= NONE, st.lease <= C_BATCH,
    st.leaseExpired == 0 or (st.lease != C_BATCH and st.spawnLease != C_BATCH),
    st.busyAttach == 0 or st.probeBatch != PROBE_UNKNOWN,
  }

  val retirementSound: bool = and {
    st.wedged == 0 or st.tainted == 1,
    st.siblingDrained == 0 or (st.connB == CONN_DONE and st.retireCause != RETIRE_NONE)
      or st.hardKilled == 1,
    isWedgedCause(st.retireCause) implies (st.wedged == 1 and st.tainted == 1),
    st.retireCause == RETIRE_TAINTED implies (st.tainted == 1 and st.wedged == 0),
    st.respawned >= 0, st.respawned <= 1,
    st.respawned == 0 or isWedgedCause(st.retireCause) or st.retireCause == RETIRE_TAINTED,
    st.retireCause == RETIRE_SHUTDOWN or st.retireCause == RETIRE_IDLE
      or st.retireCause == RETIRE_CRASH implies st.respawned == 0,
    st.cooperative == 0
      or (st.retireCause == RETIRE_NONE and st.wedged == 0 and st.tainted == 0),
    st.hardKilled == 0 or st.retireCause != RETIRE_NONE,
    st.crashKilled == 0 or st.retireCause == RETIRE_CRASH,
  }

  val siblingClosure: bool = and {
    st.retireCause == RETIRE_NONE
      or (st.connA != CONN_IDLE and st.connA != CONN_RESPONDED
        and st.connA != CONN_INFLIGHT
        and st.connB != CONN_IDLE and st.connB != CONN_RESPONDED
        and st.connB != CONN_INFLIGHT),
    st.connA == CONN_DRAINING implies st.retireCause != RETIRE_NONE,
    st.connB == CONN_DRAINING implies st.retireCause != RETIRE_NONE,
    st.activeExec == EXEC_A implies st.connA == CONN_INFLIGHT or st.connA == CONN_DRAINING,
    st.activeExec == EXEC_B implies st.connB == CONN_INFLIGHT or st.connB == CONN_DRAINING,
  }

  val tombstoneSound: bool = and {
    st.tombstone >= NONE, st.tombstone <= GEN2,
    st.named == NAMED_LIVE1 implies (st.tombstone == GEN1 or st.clearedBy == CLEAR_SHUTDOWN),
    st.named == NAMED_LIVE implies
      ((st.tombstone == GEN2 and st.generation == GEN2 and st.checkedGen == GEN2)
        or st.clearedBy == CLEAR_SHUTDOWN),
    st.named == NAMED_LOST implies
      (st.checkedGen != st.generation or st.tombstone != st.generation or st.generation == GEN1),
    st.named == NAMED_RESET implies (st.resetUsed == 1 and st.tombstone == NONE),
    st.named == NAMED_CHECKED implies st.checkedGen == GEN1,
    st.clearedBy == CLEAR_SHUTDOWN implies st.retireCause == RETIRE_SHUTDOWN,
    st.clearedBy == CLEAR_RESET implies st.resetUsed == 1,
    st.clearedBy == CLEAR_TTL_CURRENT implies st.ttlDeletedGen == st.generation,
    st.ttlDeletedGen == NONE or st.ttlDeletedGen == st.generation,
    st.sweep == SWEEP_STALE implies (st.tombstone == GEN1 and st.ttlDeletedGen == NONE),
  }

  val multiplexSound: bool = and {
    st.activeExec == EXEC_NONE or st.activeExec == EXEC_A or st.activeExec == EXEC_B,
    st.stdinPhase == STDIN_EXECUTED implies (st.activeExec == EXEC_NONE and st.pullDetached == 1),
    st.stdinPhase == STDIN_REQUESTED implies st.activeExec != EXEC_NONE,
    st.stdinPhase == STDIN_ROUTED implies st.activeExec != EXEC_NONE,
    st.lateRouted == 0,
    st.pullDetached == 0 or st.stdinPhase == STDIN_DETACHED or st.stdinPhase == STDIN_EXECUTED,
    st.execA >= 0, st.execA <= 1, st.respA >= 0, st.respA <= 1, st.respA <= st.execA,
    st.execB >= 0, st.execB <= 1, st.respB >= 0, st.respB <= 1, st.respB <= st.execB,
  }

  val oneshotIsolation: bool = and {
    st.oneshotSpawns >= 0, st.oneshotSpawns <= 1,
    st.oneshotOwner == 0 or (st.oneshotOwner == ONESHOT_OWNER and st.listening == NONE),
    st.oneshotOwner == ONESHOT_OWNER implies st.owner == NONE,
    st.oneshot == ONESHOT_COLLISION implies (st.oneshotSpawns == 0 and st.listening != NONE),
    (st.oneshot == ONESHOT_RUNNING or st.oneshot == ONESHOT_SERVED
      or st.oneshot == ONESHOT_STOPPED) implies st.oneshotSpawns == 1,
  }

  val batchRetrySound: bool = and {
    st.batchExecs >= 0, st.batchExecs <= 1 + st.batchKilledInFlight,
    st.batchPolicy == BATCH_POLICY_NON_REPLAYABLE implies st.batchExecs <= 1,
    st.batchResps >= 0, st.batchResps <= 1, st.batchResps <= st.batchExecs,
    st.batchRetries >= 0, st.batchRetries <= 1,
    st.batchReused == 0 or st.batchAliveProbe == 1,
    st.batchKilledInFlight == 0 or st.batchRetries == 1 or st.batch == BATCH_KILLED
      or st.batch == BATCH_FAILED or st.batch == BATCH_OUTCOME_UNKNOWN,
    st.retryCause == RETRY_NONE or st.retryCause == RETRY_NOT_DELIVERED
      or st.retryCause == RETRY_REUSED_EOF,
    st.retryCause == RETRY_REUSED_EOF implies
      (st.batchReused == 1 and (st.retryFrom == BATCH_KILLED or st.retryFrom == BATCH_STALE_EOF)),
    st.retryFrom == BATCH_OFF or st.retryFrom == BATCH_KILLED
      or st.retryFrom == BATCH_STALE_EOF or st.retryFrom == BATCH_NOT_DELIVERED,
  }

  val batchOutcomeSound: bool = and {
    st.batchPolicy == BATCH_POLICY_REPLAYABLE
      or st.batchPolicy == BATCH_POLICY_NON_REPLAYABLE,
    st.batchPolicy == BATCH_POLICY_NON_REPLAYABLE implies st.batchExecs <= 1,
    st.batch == BATCH_OUTCOME_UNKNOWN implies
      (st.batchPolicy == BATCH_POLICY_NON_REPLAYABLE and st.batchRetries == 0),
    st.batchPolicy == BATCH_POLICY_REPLAYABLE implies st.batch != BATCH_OUTCOME_UNKNOWN,
  }

  val streamSound: bool = and {
    st.stream >= STREAM_OFF, st.stream <= STREAM_DISCONNECTED,
    st.streamChunks >= 0, st.streamChunks <= 2,
    st.streamTerminal >= 0, st.streamTerminal <= 1,
    st.streamDisconnected >= 0, st.streamDisconnected <= 1,
    st.streamChunks > 0 implies st.stream != STREAM_OFF,
    st.stream == STREAM_OPEN implies st.streamChunks == 0,
    st.stream == STREAM_TERMINAL implies st.streamTerminal == 1,
    st.stream == STREAM_DISCONNECTED implies st.streamDisconnected == 1,
    st.streamTerminal == 1 implies st.stream == STREAM_TERMINAL,
    st.streamDisconnected == 1 implies st.stream == STREAM_DISCONNECTED,
    not (st.streamTerminal == 1 and st.streamDisconnected == 1),
    st.stream == STREAM_TERMINAL implies st.streamChunks <= 2,
  }

  val safety: bool = and {
    endpointExclusive, coldStartSafe, retirementSound, siblingClosure,
    tombstoneSound, multiplexSound, oneshotIsolation, batchRetrySound,
    batchOutcomeSound, streamSound,
  }

  val observeColdLease: bool =
    st.stage == STAGE_COLD and st.spawns == 1 and st.spawnLease != NONE and st.lease != NONE
  val observeBusyAttach: bool =
    st.busyAttach == 1 and st.probeBatch == PROBE_CONNECTED
      and st.listening == GEN1 and st.spawns == 1
  val observeEndpointOwner: bool =
    st.owner == GEN1 and st.listening == GEN1 and st.hostReady == GEN1 and st.socket == GEN1
  val observeRetirementPending: bool =
    st.pendingClosed == 1 and st.connB == CONN_CLOSED and st.respB == 0
      and st.retireCause != RETIRE_NONE
      and st.lateRouted == 0
  val observeSiblingIdleClosed: bool =
    (isWedgedCause(st.retireCause) or st.retireCause == RETIRE_TAINTED)
      and st.connA == CONN_CLOSED and st.connB == CONN_CLOSED
      and st.siblingDrained == 0 and st.pendingClosed == 0
  val observeSiblingDraining: bool =
    st.retireCause != RETIRE_NONE and st.connB == CONN_DRAINING
  val observeSiblingDrained: bool =
    st.siblingDrained == 1 and st.connB == CONN_DONE and st.activeExec == EXEC_NONE
      and st.respB == 1
  val observeWedgeTimeout: bool =
    st.retireCause == RETIRE_WEDGED_TIMEOUT and st.wedged == 1 and st.tainted == 1
  val observeWedgeDisconnect: bool =
    st.retireCause == RETIRE_WEDGED_DISCONNECT and st.wedged == 1 and st.tainted == 1
  val observeTaintedDrain: bool =
    st.retireCause == RETIRE_TAINTED and st.tainted == 1 and st.wedged == 0 and st.respawned == 1
  val observeCooperativeTimeout: bool =
    st.cooperative == 1 and st.retireCause == RETIRE_NONE and st.wedged == 0
      and st.respA + st.respB == 1
  val observeShutdownNoRespawn: bool =
    st.retireCause == RETIRE_SHUTDOWN and st.respawned == 0
      and st.clearedBy == CLEAR_SHUTDOWN and st.stage == STAGE_NAMED
  val observeIdempotentStop: bool =
    st.lateStopped == 1 and st.socket == GEN2 and st.listening == GEN2 and st.stopCalls == 2
  val observeOneshotCollision: bool =
    st.oneshot == ONESHOT_COLLISION and st.oneshotSpawns == 0 and st.listening != NONE
  val observeOneshotIsolated: bool =
    st.oneshot == ONESHOT_STOPPED and st.oneshotSpawns == 1 and st.oneshotOwner == 0
      and st.owner == NONE and st.listening == NONE
  val observeNamedLoss: bool =
    st.named == NAMED_LOST and st.checkedGen == GEN1 and st.tombstone == GEN1
  val observeNamedReset: bool =
    st.named == NAMED_RESET and st.tombstone == NONE and st.resetUsed == 1
  val observeGenerationResetRace: bool =
    st.named == NAMED_LOST and st.checkedGen == GEN1 and st.tombstone == GEN2
      and st.clearedBy == CLEAR_RESET
  val observeGenerationTtlRace: bool =
    st.named == NAMED_LOST and st.checkedGen == GEN1 and st.sweep == SWEEP_STALE
      and st.tombstone == GEN1
  val observeTtlStale: bool =
    st.sweep == SWEEP_STALE and st.tombstone == GEN1 and st.generation == GEN2
  val observeTtlCurrent: bool =
    st.sweep == SWEEP_CURRENT and st.ttlDeletedGen == GEN2 and st.tombstone == NONE
  val observeStdinDetached: bool =
    st.pullDetached == 1 and st.stdinPhase == STDIN_DETACHED and st.activeExec != EXEC_NONE
  val observeStdinRouting: bool =
    st.stdinChunks > 0 and st.stdinPhase == STDIN_ROUTED and st.activeExec != EXEC_NONE
  val observeLateDiscard: bool =
    st.lateDiscards > 0 and st.lateRouted == 0 and st.activeExec == EXEC_NONE and st.stdinPhase == STDIN_EXECUTED
      and st.stdinChunks > 0
  val observeBatchStaleRetry: bool =
    st.batch == BATCH_DELIVERED and st.batchRetries == 1
      and st.retryCause == RETRY_REUSED_EOF and st.retryFrom == BATCH_STALE_EOF
      and st.batchExecs == 1
  val observeBatchHardkillRetry: bool =
    st.batch == BATCH_DELIVERED and st.batchKilledInFlight == 1
      and st.batchExecs == 2 and st.batchResps == 1 and st.batchRetries == 1
  val observeBatchNoRetry: bool =
    st.batch == BATCH_NO_RESPONSE and st.batchRetries == 0 and st.batchReused == 1
  val observeBatchDeadline: bool =
    st.batch == BATCH_DEADLINE and st.batchRetries == 0 and st.batchReused == 1
  val observeBatchFreshEof: bool =
    st.batch == BATCH_FAILED and st.retryCause == RETRY_NONE and st.batchReused == 0
  val observeBatchOutcomeUnknown: bool =
    st.batch == BATCH_OUTCOME_UNKNOWN and st.batchPolicy == BATCH_POLICY_NON_REPLAYABLE
      and st.batchExecs == 1 and st.batchRetries == 0 and st.batchResps == 0
  val observeStreamChunks: bool =
    st.stream == STREAM_TERMINAL and st.streamTerminal == 1 and st.streamChunks >= 1
      and st.streamDisconnected == 0
  val observeStreamDisconnect: bool =
    st.stream == STREAM_DISCONNECTED and st.streamDisconnected == 1
      and st.streamTerminal == 0 and st.streamChunks >= 1
}
