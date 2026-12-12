// Executable model of the fsiond in-process reactor admission path.
//
// Scope: GlobalHooks.hookIsolationGate (RW), ProcessStateGate (FIFO epochs, exclusive
// file-prelude entry, nested-conflict rejection, TOCTOU InvalidWorkingDirectory balance),
// SessionPool publication/retention counters, and the named-session turn gate with
// SavedHandlers re-attachment. CLR, FCS, filesystem hashing, NuGet and script effects are
// abstracted away; timeouts and disconnects are adversarial events, not clocks.
//
// Finite configuration (nothing to instantiate):
//   * three turns: t0/t1 share epoch A, t2 requests epoch B
//   * t1 is the named session (its script owns one process-wide handler)
//   * t0 carries --timeout, t2 is a nested same-daemon invocation without --timeout
//   * one file prelude, pool target two, one retained pool
// Every `val` safety property is checked by `quint verify --backend=tlc`.

module reactor {
  // ---------------------------------------------------------------- constants
  pure val TURN_COUNT = 3
  pure val NAMED_TURN = 1
  pure val NESTED_TURN = 2
  pure val EPOCH_NONE = 0
  pure val EPOCH_A = 1
  pure val EPOCH_B = 2
  pure val FILE_WAITER = 4
  pure val NO_TOKEN = 0
  pure val READ_TOKEN = 1
  pure val WRITE_TOKEN = 2
  pure val TAG_BUILTIN = 0
  pure val TAG_FILE_V1 = 1
  pure val TAG_FILE_V2 = 2

  pure val IDLE = 0
  pure val HOOK_WAIT = 1
  pure val EPOCH_WAIT = 2
  pure val ADMITTED = 3
  pure val RELEASE_OK = 4
  pure val RELEASE_CANCELED = 5
  pure val RELEASE_TIMEOUT = 6
  pure val RELEASE_ABORTED = 7
  pure val RELEASE_INVALID_CWD = 8
  pure val DONE_OK = 9
  pure val DONE_CANCELED = 10
  pure val DONE_TIMEOUT = 11
  pure val DONE_ABORTED = 12
  pure val DONE_INVALID_CWD = 13
  pure val DONE_NESTED = 14

  pure def turns: Set[int] = 0.to(TURN_COUNT - 1)

  // Turns 0 and 1 request epoch A, turn 2 requests epoch B. An epoch is the
  // (working directory, environment) identity ProcessStateGate admits as one run set.
  pure def epochOf(t: int): int = if (t <= 1) EPOCH_A else EPOCH_B

  pure def carriesTimeout(t: int): bool = t == 0

  pure def isNamedTurn(t: int): bool = t == NAMED_TURN

  pure def isNested(t: int): bool = t == NESTED_TURN

  // ------------------------------------------------------------------- state
  var st: {
    hookReaders: int,
    hookWriter: int,
    activeRuns: int,
    activeEpoch: int,
    filePrelude: int,
    queue: List[int],
    wedged: int,
    status: int -> int,
    token: int -> int,
    namedGate: int,
    namedSaved: int,
    attached: int,
    creationGate: int,
    publishing: int,
    warm: int,
    discarded: int,
    sessionsCreated: int,
    claimers: int,
    retained: int,
    poolTag: int,
    ensureState: int,
    demandedTag: int,
    finished: int,
  }

  // ---------------------------------------------------------------- derived
  def admittedTurns: Set[int] = turns.filter(t => st.status.get(t) == ADMITTED)

  def waitingTurns: Set[int] = turns.filter(t => st.status.get(t) == EPOCH_WAIT)

  def readHolders: Set[int] = turns.filter(t => st.token.get(t) == READ_TOKEN)

  def writeHolders: Set[int] = turns.filter(t => st.token.get(t) == WRITE_TOKEN)

  def inFlightTurns: Set[int] =
    turns.filter(t => st.status.get(t) >= EPOCH_WAIT and st.status.get(t) <= RELEASE_INVALID_CWD)

  def doneTurns: Set[int] = turns.filter(t => st.status.get(t) >= DONE_OK)

  def idleTurns: Set[int] = turns.filter(t => st.status.get(t) == IDLE)

  def fileWaiterCount: int = st.queue.select(x => x == FILE_WAITER).length()

  def queuedTurnCount: int = st.queue.length() - fileWaiterCount

  def queueEmpty: bool = st.queue.length() == 0

  def headIs(t: int): bool = st.queue.length() > 0 and st.queue.head() == t

  def headIsFileWaiter: bool = st.queue.length() > 0 and st.queue.head() == FILE_WAITER

  def secondInQueueIs(t: int): bool = st.queue.indices().exists(i => i == 1 and st.queue.nth(i) == t)

  def waitersBehindFileWaiter(t: int): bool =
    headIsFileWaiter and (st.queue.length() == 1 or secondInQueueIs(t))

  // ProcessStateGate compatibility: a file prelude excludes everything; runs overlap only
  // inside one already-active epoch.
  def compatible(t: int): bool =
    st.filePrelude == 0 and (st.activeRuns == 0 or st.activeEpoch == epochOf(t))   // mutant:epoch-consistency

  // A turn may enter now when it is fresh (empty queue), when it is the queue head, or when
  // it shares the already-active epoch with a queued file prelude it would otherwise deadlock
  // behind (ProcessStateGate.hasConflictingWaiterAhead). Every other waiter stays queued FIFO.
  def canAdmitNow(t: int): bool = and {
    st.wedged == 0,
    compatible(t),
    queueEmpty
      or headIs(t)
      or (waitersBehindFileWaiter(t) and st.activeRuns > 0 and st.activeEpoch == epochOf(t)),
  }

  def nestedConflictNow(t: int): bool =
    isNested(t) and not(carriesTimeout(t)) and st.activeRuns > 0 and st.activeEpoch != epochOf(t)

  def abortingTurns: Set[int] =
    turns.filter(t => st.status.get(t) == EPOCH_WAIT or (st.status.get(t) == HOOK_WAIT and st.token.get(t) != NO_TOKEN))

  def abortingIdleTurns: Set[int] =
    turns.filter(t => st.status.get(t) == EPOCH_WAIT or st.status.get(t) == HOOK_WAIT)

  def abortedStatusMap: int -> int =
    turns.fold(st.status, (acc, t) =>
      if (abortingTurns.contains(t)) acc.set(t, RELEASE_ABORTED)
      else if (abortingIdleTurns.contains(t)) acc.set(t, DONE_ABORTED)
      else acc
    )

  // ---------------------------------------------------------------- actions
  action init = all {
    st' = {
      hookReaders: 0,
      hookWriter: 0,
      activeRuns: 0,
      activeEpoch: EPOCH_NONE,
      filePrelude: 0,
      queue: List(),
      wedged: 0,
      status: turns.mapBy(t => IDLE),
      token: turns.mapBy(t => NO_TOKEN),
      namedGate: 0,
      namedSaved: 0,
      attached: 0,
      creationGate: 0,
      publishing: 0,
      warm: 0,
      discarded: 0,
      sessionsCreated: 0,
      claimers: 0,
      retained: 1,
      poolTag: TAG_BUILTIN,
      ensureState: 0,
      demandedTag: TAG_BUILTIN,
      finished: 0,
    },
  }

  action start(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == IDLE,
    not(isNamedTurn(t)),
    not(nestedConflictNow(t)),
    st' = st.with("status", st.status.set(t, HOOK_WAIT)),
  }

  action startNamed = all {
    st.finished == 0,
    st.wedged == 0,
    st.namedGate == 0,
    st.status.get(NAMED_TURN) == IDLE,
    st' = st.with("status", st.status.set(NAMED_TURN, HOOK_WAIT)).with("namedGate", 1),
  }

  // A named session runs one admitted turn at a time; a completed turn may be followed by
  // another turn of the same session, which is when SavedHandlers must be re-attached.
  action restartNamed = all {
    st.finished == 0,
    st.wedged == 0,
    st.namedGate == 0,
    st.status.get(NAMED_TURN) == DONE_OK,
    st' = st.with("status", st.status.set(NAMED_TURN, HOOK_WAIT)).with("namedGate", 1),
  }

  action nestedReject = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(NESTED_TURN) == IDLE,
    nestedConflictNow(NESTED_TURN),
    st' = st.with("status", st.status.set(NESTED_TURN, DONE_NESTED)),
  }

  action hookEnterRead(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) == NO_TOKEN,
    st.hookWriter == 0,   // mutant:hook-exclusive
    not(isNamedTurn(t) and st.namedSaved == 1),   // mutant:named-handlers
    st' = st.with("token", st.token.set(t, READ_TOKEN)).with("hookReaders", st.hookReaders + 1),
  }

  action hookEnterWrite = all {
    st.finished == 0,
    st.status.get(NAMED_TURN) == HOOK_WAIT,
    st.token.get(NAMED_TURN) == NO_TOKEN,
    st.namedGate == 1,
    st.namedSaved == 1,
    st.hookWriter == 0,
    st.hookReaders == 0,
    st' = st.with("token", st.token.set(NAMED_TURN, WRITE_TOKEN)).with("hookWriter", 1),
  }

  action hookTimeout(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) == NO_TOKEN,
    carriesTimeout(t),
    st' =
      st
        .with("status", st.status.set(t, DONE_TIMEOUT))
        .with("namedGate", if (isNamedTurn(t)) 0 else st.namedGate),
  }

  action hookCancel(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) == NO_TOKEN,
    st' =
      st
        .with("status", st.status.set(t, DONE_CANCELED))
        .with("namedGate", if (isNamedTurn(t)) 0 else st.namedGate),
  }

  action admitUpdate(t: int, nextQueue: List[int]): bool = all {
    st' =
      st
        .with("status", st.status.set(t, ADMITTED))
        .with("activeRuns", st.activeRuns + 1)
        .with("activeEpoch", if (st.activeRuns == 0) epochOf(t) else st.activeEpoch)
        .with("queue", nextQueue)
        .with("attached", if (isNamedTurn(t)) st.namedSaved else st.attached)
        .with("namedSaved", if (isNamedTurn(t)) 0 else st.namedSaved),
  }

  action enterEpoch(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) != NO_TOKEN,
    canAdmitNow(t),
    admitUpdate(t, st.queue),
  }

  action enqueue(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) != NO_TOKEN,
    not(canAdmitNow(t)),
    st' = st.with("status", st.status.set(t, EPOCH_WAIT)).with("queue", st.queue.append(t)),
  }

  action enterEpochQueued(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == EPOCH_WAIT,
    canAdmitNow(t),
    admitUpdate(t, st.queue.select(x => x != t)),
  }

  action pathInvalidCwd(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) != NO_TOKEN,
    st.activeRuns == 0,
    st.filePrelude == 0,
    queueEmpty,
    st' =
      st
        .with("activeRuns", st.activeRuns)   // mutant:toctou-claim
        .with("status", st.status.set(t, RELEASE_INVALID_CWD)),
  }

  action pathInvalidCwdQueued(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == EPOCH_WAIT,
    st.activeRuns == 0,
    st.filePrelude == 0,
    headIs(t),
    st' =
      st
        .with("activeRuns", st.activeRuns)
        .with("status", st.status.set(t, RELEASE_INVALID_CWD))
        .with("queue", st.queue.tail()),
  }

  action cancelQueued(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == EPOCH_WAIT,
    st' =
      st
        .with("status", st.status.set(t, RELEASE_CANCELED))
        .with("queue", st.queue.select(x => x != t)),   // mutant:stale-wakeup
  }

  action timeoutQueued(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == EPOCH_WAIT,
    carriesTimeout(t),
    st' =
      st
        .with("status", st.status.set(t, RELEASE_TIMEOUT))
        .with("queue", st.queue.select(x => x != t)),
  }

  action exitEpoch(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == ADMITTED,
    st' =
      st
        .with("status", st.status.set(t, RELEASE_OK))
        .with("activeRuns", st.activeRuns - 1)
        .with("activeEpoch", if (st.activeRuns == 1) EPOCH_NONE else st.activeEpoch),
  }

  // SavedHandlers are re-attached only inside the session's own admitted turn; on turn end the
  // session's owned delegates are detached and saved again, and only then is the hook released.
  action detachHandlers = all {
    st.finished == 0,
    st.status.get(NAMED_TURN) == RELEASE_OK,
    st.attached == 1,
    st' = st.with("attached", 0).with("namedSaved", 1),
  }

  action saveHandlers = all {
    st.finished == 0,
    st.status.get(NAMED_TURN) == RELEASE_OK,
    st.attached == 0,
    st.namedSaved == 0,
    st' = st.with("namedSaved", 1),
  }

  // Releases the token of t and moves it to the terminal status chosen by the caller.
  action releaseToken(t: int, terminal: int): bool = all {
    st' =
      st
        .with("token", st.token.set(t, NO_TOKEN))
        .with("status", st.status.set(t, terminal))
        .with("hookReaders", if (st.token.get(t) == READ_TOKEN) st.hookReaders - 1 else st.hookReaders)
        .with("hookWriter", if (st.token.get(t) == WRITE_TOKEN) 0 else st.hookWriter)
        .with("namedGate", if (isNamedTurn(t)) 0 else st.namedGate),
  }

  action releaseHook(t: int): bool = any {
    all {
      st.finished == 0,
      st.status.get(t) == RELEASE_OK,
      st.attached == 0,
      not(isNamedTurn(t)) or st.namedSaved == 1,
      releaseToken(t, DONE_OK),
    },
    all {
      st.finished == 0,
      st.status.get(t) == RELEASE_CANCELED,
      st.attached == 0,
      releaseToken(t, DONE_CANCELED),
    },
    all {
      st.finished == 0,
      st.status.get(t) == RELEASE_TIMEOUT,
      st.attached == 0,
      releaseToken(t, DONE_TIMEOUT),
    },
    all {
      st.finished == 0,
      st.status.get(t) == RELEASE_ABORTED,
      st.attached == 0,
      releaseToken(t, DONE_ABORTED),
    },
    all {
      st.finished == 0,
      st.status.get(t) == RELEASE_INVALID_CWD,
      st.attached == 0,
      releaseToken(t, DONE_INVALID_CWD),
    },
  }

  // AbortWedged: waiters are aborted in place; admitted turns keep draining through
  // exitEpoch/releaseHook.
  action abortWedged = all {
    st.finished == 0,
    st.wedged == 0,
    abortingIdleTurns.size() > 0,
    st' =
      st
        .with("wedged", 1)
        .with("queue", List())
        .with("status", abortedStatusMap)
        .with("namedGate", if (abortingIdleTurns.contains(NAMED_TURN) and st.token.get(NAMED_TURN) == NO_TOKEN) 0 else st.namedGate),
  }

  // SessionPool: creationGate -> file-prelude probe -> Publishing handoff -> land.
  action coldBegin = all {
    st.finished == 0,
    st.retained == 1,
    st.claimers == 0,
    st.creationGate == 0,
    st.publishing == 0,
    st.sessionsCreated < 2,
    st' = st.with("creationGate", 1).with("claimers", 1),
  }

  // Cold claimant releases creationGate before EnterFilePreludeBlocking.
  action coldGateRelease = all {
    st.finished == 0,
    st.creationGate == 1,
    st.claimers == 1,
    st' = st.with("creationGate", 0),
  }

  // Background replenisher probes the file prelude while still holding creationGate
  // (documented creationGate -> ProcessStateGate order).
  action filePreludeTryEnter = all {
    st.finished == 0,
    st.creationGate == 1,
    st.claimers == 1,
    queueEmpty,
    st.activeRuns == 0,   // mutant:file-prelude-exclusive
    st.filePrelude == 0,
    st' = st.with("filePrelude", 1),
  }

  action filePreludeWait = all {
    st.finished == 0,
    st.claimers == 1,
    st.creationGate == 0,
    st.filePrelude == 0,
    st.publishing == 0,
    st.queue.length() > 0,
    fileWaiterCount == 0,
    st' = st.with("queue", st.queue.append(FILE_WAITER)),
  }

  action filePreludeBlockingEnter = all {
    st.finished == 0,
    st.creationGate == 0,
    st.claimers == 1,
    st.filePrelude == 0,
    headIsFileWaiter,
    st.activeRuns == 0,
    st' = st.with("filePrelude", 1).with("queue", st.queue.tail()),
  }

  // Cold claimant reacquires creationGate while holding the file prelude.
  action coldFileReacquire = all {
    st.finished == 0,
    st.claimers == 1,
    st.creationGate == 0,
    st.filePrelude == 1,
    st' = st.with("creationGate", 1),
  }

  action publishFromGate = all {
    st.finished == 0,
    st.creationGate == 1,
    st.claimers == 1,
    st.filePrelude == 0,
    fileWaiterCount == 0,
    st.publishing == 0,
    st' = st.with("creationGate", 0).with("publishing", 1),
  }

  action publishFromFilePrelude = all {
    st.finished == 0,
    st.creationGate == 1,
    st.claimers == 1,
    st.filePrelude == 1,
    fileWaiterCount == 0,
    st.publishing == 0,
    st' = st.with("creationGate", 0).with("publishing", 1).with("filePrelude", 0),
  }

  action publishLandWarm = all {
    st.finished == 0,
    st.publishing == 1,
    st.claimers == 1,
    st.warm < 2,
    st.sessionsCreated < 2,
    st' =
      st
        .with("sessionsCreated", st.sessionsCreated + 1)   // mutant:claim-accounting
        .with("warm", st.warm + 1)
        .with("publishing", 0)
        .with("claimers", 0),
  }

  action publishLandStale = all {
    st.finished == 0,
    st.publishing == 1,
    st.claimers == 1,
    st.discarded < 2,
    st.sessionsCreated < 2,
    st' =
      st
        .with("sessionsCreated", st.sessionsCreated + 1)
        .with("discarded", st.discarded + 1)
        .with("publishing", 0)
        .with("claimers", 0),
  }

  action tagChange = any {
    all {
      st.finished == 0,
      st.poolTag != TAG_FILE_V1,
      st' = st.with("poolTag", TAG_FILE_V1).with("warm", 0).with("discarded", st.discarded + st.warm).with("ensureState", 0),
    },
    all {
      st.finished == 0,
      st.poolTag != TAG_FILE_V2,
      st' = st.with("poolTag", TAG_FILE_V2).with("warm", 0).with("discarded", st.discarded + st.warm).with("ensureState", 0),
    },
    all {
      st.finished == 0,
      st.poolTag != TAG_BUILTIN,
      st' = st.with("poolTag", TAG_BUILTIN).with("warm", 0).with("discarded", st.discarded + st.warm).with("ensureState", 0),
    },
  }

  action evict = all {
    st.finished == 0,
    st.retained == 1,
    st.claimers == 0,   // mutant:retention
    st' = st.with("retained", 0).with("warm", 0).with("discarded", st.discarded + st.warm).with("ensureState", 0),
  }

  action ensureStart = any {
    all { st.finished == 0, st.ensureState == 0, st' = st.with("ensureState", 1).with("demandedTag", TAG_BUILTIN) },
    all { st.finished == 0, st.ensureState == 0, st' = st.with("ensureState", 1).with("demandedTag", TAG_FILE_V1) },
    all { st.finished == 0, st.ensureState == 0, st' = st.with("ensureState", 1).with("demandedTag", TAG_FILE_V2) },
  }

  action ensureOk = all {
    st.finished == 0,
    st.ensureState == 1,
    st.poolTag == st.demandedTag,
    st' = st.with("ensureState", 2),
  }

  action ensureFailFast = all {
    st.finished == 0,
    st.ensureState == 1,
    st.poolTag != st.demandedTag,
    st' = st.with("ensureState", 3),   // mutant:ensure-tag
  }

  action finish = all {
    st.finished == 0,
    doneTurns.size() == TURN_COUNT,
    st.queue.length() == 0,
    st.activeRuns == 0,
    st.filePrelude == 0,
    st.claimers == 0,
    st.publishing == 0,
    st.creationGate == 0,
    st' = st.with("finished", 1),
  }

  // Only terminal states stutter; any other state without an enabled action is a TLC deadlock.
  action stutter = all {
    st.finished == 1,
    st' = st,
  }

  action step = any {
    start(0), start(1), start(2),
    startNamed,
    restartNamed,
    nestedReject,
    hookEnterRead(0), hookEnterRead(1), hookEnterRead(2),
    hookEnterWrite,
    hookTimeout(0), hookTimeout(1), hookTimeout(2),
    hookCancel(0), hookCancel(1), hookCancel(2),
    enterEpoch(0), enterEpoch(1), enterEpoch(2),
    enqueue(0), enqueue(1), enqueue(2),
    enterEpochQueued(0), enterEpochQueued(1), enterEpochQueued(2),
    pathInvalidCwd(0), pathInvalidCwd(1), pathInvalidCwd(2),
    pathInvalidCwdQueued(0), pathInvalidCwdQueued(1), pathInvalidCwdQueued(2),
    cancelQueued(0), cancelQueued(1), cancelQueued(2),
    timeoutQueued(0), timeoutQueued(1), timeoutQueued(2),
    exitEpoch(0), exitEpoch(1), exitEpoch(2),
    detachHandlers, saveHandlers,
    releaseHook(0), releaseHook(1), releaseHook(2),
    abortWedged,
    coldBegin, coldGateRelease, filePreludeTryEnter, filePreludeWait, filePreludeBlockingEnter,
    coldFileReacquire, publishFromGate, publishFromFilePrelude,
    publishLandWarm, publishLandStale,
    tagChange, evict,
    ensureStart, ensureOk, ensureFailFast,
    finish,
    stutter,
  }

  // ------------------------------------------------------------- invariants
  val hookMutualExclusion: bool = st.hookWriter == 0 or st.hookReaders == 0

  val hookAccounting: bool = and {
    st.hookReaders == readHolders.size(),
    st.hookWriter == writeHolders.size(),
    st.hookWriter >= 0,
    st.hookWriter <= 1,
    st.hookReaders >= 0,
  }

  val epochAccounting: bool = and {
    st.activeRuns == admittedTurns.size(),
    st.activeRuns >= 0,
    st.activeRuns == 0 implies st.activeEpoch == EPOCH_NONE,
    st.activeRuns > 0 implies st.activeEpoch != EPOCH_NONE,
    admittedTurns.forall(t => epochOf(t) == st.activeEpoch),
  }

  val filePreludeExclusive: bool = and {
    st.filePrelude >= 0,
    st.filePrelude <= 1,
    st.filePrelude == 1 implies st.activeRuns == 0,
    st.filePrelude == 1 implies st.claimers == 1,
  }

  val queueAccounting: bool = and {
    st.queue.length() == waitingTurns.size() + fileWaiterCount,
    queuedTurnCount == waitingTurns.size(),
    waitingTurns.forall(t => st.queue.select(x => x == t).length() == 1),
    fileWaiterCount <= 1,
    st.queue.select(x => x != FILE_WAITER and st.status.get(x) != EPOCH_WAIT).length() == 0,
    st.queue.select(x => x != FILE_WAITER and st.token.get(x) == NO_TOKEN).length() == 0,
    st.queue.select(x => x == FILE_WAITER and (st.claimers != 1 or st.filePrelude != 0)).length() == 0,
  }

  val inFlightHoldsToken: bool = inFlightTurns.forall(t => st.token.get(t) != NO_TOKEN)

  val doneHoldsNoClaim: bool = and {
    doneTurns.forall(t => st.token.get(t) == NO_TOKEN),
    doneTurns.forall(t => st.queue.select(x => x == t).length() == 0),
    doneTurns.size() + inFlightTurns.size() + idleTurns.size() + turns.filter(t => st.status.get(t) == HOOK_WAIT).size()
      == TURN_COUNT,
    turns.forall(t => st.status.get(t) >= 0 and st.status.get(t) <= DONE_NESTED),
  }

  val namedOwnership: bool = and {
    st.namedGate >= 0,
    st.namedGate <= 1,
    st.attached == 0 or st.hookWriter == 1,
    st.attached == 0 or st.hookReaders == 0,
    st.attached == 0 or st.namedGate == 1,
    st.attached == 0
      or st.status.get(NAMED_TURN) == ADMITTED
      or st.status.get(NAMED_TURN) == RELEASE_OK,
    st.attached == 0 or st.status.get(NAMED_TURN) != ADMITTED or st.activeRuns == 1,
    st.attached + st.namedSaved <= 1,
  }

  val poolAccounting: bool = and {
    st.warm >= 0,
    st.warm <= 2,
    st.discarded >= 0,
    st.discarded <= 2,
    st.sessionsCreated == st.warm + st.discarded,
    st.sessionsCreated <= 2,
  }

  val claimAccounting: bool = and {
    st.claimers >= 0,
    st.claimers <= 1,
    st.creationGate >= 0,
    st.creationGate <= 1,
    st.publishing >= 0,
    st.publishing <= 1,
    st.creationGate == 1 implies st.claimers == 1,
    st.publishing == 1 implies st.claimers == 1,
    st.publishing == 1 implies st.creationGate == 0,
  }

  val retentionProtectsClaimers: bool = st.claimers == 0 or st.retained == 1

  val ensureTagSound: bool = st.ensureState != 2 or st.poolTag == st.demandedTag

  val nestedRejectBeforeWait: bool =
    st.status.get(NESTED_TURN) != DONE_NESTED
      or (st.token.get(NESTED_TURN) == NO_TOKEN
          and st.queue.select(x => x == NESTED_TURN).length() == 0)

  val wedgedNoWaiters: bool = st.wedged == 0 or (st.queue.length() == 0 and waitingTurns.size() == 0)

  val wedgedStopsAdmission: bool =
    st.wedged == 0
      or (turns.forall(t => st.status.get(t) != HOOK_WAIT) and waitingTurns.size() == 0)

  val safety: bool = and {
    hookMutualExclusion,
    hookAccounting,
    epochAccounting,
    filePreludeExclusive,
    queueAccounting,
    inFlightHoldsToken,
    doneHoldsNoClaim,
    namedOwnership,
    poolAccounting,
    claimAccounting,
    retentionProtectsClaimers,
    ensureTagSound,
    nestedRejectBeforeWait,
    wedgedNoWaiters,
    wedgedStopsAdmission,
  }

  // ------------------------------------------------- reachability witnesses
  val observeSameEpochOverlap: bool = st.activeRuns == 2

  val observeFilePrelude: bool = st.filePrelude == 1 and st.activeRuns == 0

  val observePublishing: bool = st.publishing == 1 and st.claimers == 1

  val observeNamedHandlers: bool = st.attached == 1 and st.hookWriter == 1

  val observeNestedReject: bool = st.status.get(NESTED_TURN) == DONE_NESTED

  val observeToctouBalance: bool =
    turns.exists(t => st.status.get(t) == DONE_INVALID_CWD) and st.activeRuns == 0

  val observeQueueTimeout: bool = turns.exists(t => st.status.get(t) == DONE_TIMEOUT) and st.queue.length() == 0

  val observeAbortDrain: bool =
    st.wedged == 1 and st.activeRuns == 0 and doneTurns.size() == TURN_COUNT

  val observeFifoQueue: bool = st.queue.length() >= 2 and st.status.get(st.queue.head()) == EPOCH_WAIT
}
