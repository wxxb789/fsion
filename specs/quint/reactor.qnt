// Executable model of the fsiond in-process reactor admission path: GlobalHooks
// hookIsolationGate (RW), ProcessStateGate (FIFO epochs, exclusive file-prelude entry,
// nested-conflict rejection, TOCTOU InvalidWorkingDirectory balance), the SessionPool
// claim/publish/ensure/eviction lifecycle coupled to turn execution, and the named-session
// turn gate with SavedHandlers re-attachment. CLR, FCS, filesystem hashing and script
// effects are abstracted away; timeouts and disconnects are adversarial events, not clocks.
//
// Three turns: t0/t1 epoch A, t2 epoch B; t0 has --timeout, t2 is a nested invocation that
// may be fast-rejected without --timeout or queued with one; target pool 2, up to 3 slots.
// Every `val` safety property is checked by `quint verify --backend=tlc`.

module reactor {
  // ---------------------------------------------------------------- constants
  pure val TURN_COUNT = 3  pure val NAMED_TURN = 1  pure val NESTED_TURN = 2
  pure val EPOCH_NONE = 0  pure val EPOCH_A = 1     pure val EPOCH_B = 2
  pure val FILE_WAITER = 4 pure val NO_TOKEN = 0    pure val READ_TOKEN = 1  pure val WRITE_TOKEN = 2
  pure val TAG_BUILTIN = 0 pure val TAG_FILE_V1 = 1 pure val TAG_FILE_V2 = 2
  pure val IDLE = 0        pure val HOOK_WAIT = 1   pure val EPOCH_WAIT = 2  pure val ADMITTED = 3
  pure val RELEASE_OK = 4  pure val RELEASE_CANCELED = 5 pure val RELEASE_TIMEOUT = 6
  pure val RELEASE_ABORTED = 7 pure val RELEASE_INVALID_CWD = 8
  pure val DONE_OK = 9     pure val DONE_CANCELED = 10   pure val DONE_TIMEOUT = 11
  pure val DONE_ABORTED = 12 pure val DONE_INVALID_CWD = 13 pure val DONE_NESTED = 14
  pure val CLAIM_WAIT = 15
  pure val BUDGET_INF = 0  pure val BUDGET_FULL = 1 pure val BUDGET_SHARED = 2
  pure val MIN_WARM = 1 pure val MAX_WARM = 2 pure val TARGET_WARM = MAX_WARM
  pure val MAX_SESSIONS = 4

  pure def turns: Set[int] = 0.to(TURN_COUNT - 1)

  pure def epochOf(t: int): int = if (t <= 1) EPOCH_A else EPOCH_B
  pure def isNamedTurn(t: int): bool = t == NAMED_TURN
  pure def isNested(t: int): bool = t == NESTED_TURN

  // ------------------------------------------------------------------- state
  type State = {
    hookReaders: int, hookWriter: int, activeRuns: int, activeEpoch: int, filePrelude: int,
    queue: List[int], wedged: int, status: int -> int, token: int -> int, budget: int -> int,
    namedGate: int, namedSaved: int, attached: int, namedClaim: int,
    creationGate: int, publishing: int, replenisher: int, creationStale: int,
    warm: int, warmTarget: int, sessionsCreated: int, claimers: int, slots: int, claimedSlotPresent: int,
    poolTag: int, ensureState: int, demandedTag: int, abortDrain: int, finished: int,
  }

  var st: State

  // ---------------------------------------------------------------- derived
  def admittedTurns: Set[int] = turns.filter(t => st.status.get(t) == ADMITTED)
  def waitingTurns: Set[int] = turns.filter(t => st.status.get(t) == EPOCH_WAIT)
  def claimWaitingTurns: Set[int] = turns.filter(t => st.status.get(t) == CLAIM_WAIT)
  def hookWaitTurns: Set[int] = turns.filter(t => st.status.get(t) == HOOK_WAIT)
  def readHolders: Set[int] = turns.filter(t => st.token.get(t) == READ_TOKEN)
  def writeHolders: Set[int] = turns.filter(t => st.token.get(t) == WRITE_TOKEN)
  def inFlightTurns: Set[int] =
    turns.filter(t => st.status.get(t) >= EPOCH_WAIT and st.status.get(t) <= RELEASE_INVALID_CWD)
  def doneTurns: Set[int] = turns.filter(t => st.status.get(t) >= DONE_OK and st.status.get(t) <= DONE_NESTED)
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
    isNested(t) and st.activeRuns > 0 and st.activeEpoch != epochOf(t)

  // A turn reserves one session from the pool before it touches the hook or the gate:
  // a warm session is taken out of the pool, otherwise the claim reserves a cold session
  // (creationGate serializes cold creation; a file pool needs the file prelude).
  // A cold claim is serialized on creationGate: a second cold claimant blocks inside Claim
  // before it ever touches the file prelude, so the model admits one cold claimant at a time.
  def bumpedWarmTarget: int = if (st.warm == 0 and st.warmTarget < MAX_WARM) st.warmTarget + 1 else st.warmTarget   // mutant:adaptive-bound
  def canClaimNow: bool =
    st.claimedSlotPresent == 1
      and (st.warm > 0
           or (st.creationGate == 0
               and st.publishing == 0
               and claimWaitingTurns.size() == 0
               and st.sessionsCreated < MAX_SESSIONS))
  def claimedState(t: int, budget: int): State =
    st
      .with("status", st.status.set(t, if (st.warm > 0) HOOK_WAIT else CLAIM_WAIT))
      .with("budget", st.budget.set(t, budget))
      .with("warm", if (st.warm > 0) st.warm - 1 else st.warm)
      .with("warmTarget", bumpedWarmTarget)
      .with("claimers", st.claimers + 1)
      .with("sessionsCreated", if (st.warm > 0) st.sessionsCreated else st.sessionsCreated + 1)
      .with("slots", if (st.slots == 0) 1 else st.slots)
      .with("claimedSlotPresent", 1)
      .with("creationGate", if (st.warm > 0) st.creationGate else 1)
  def budgetEnteredGate(t: int): int -> int =
    st.budget.set(t, if (st.budget.get(t) == BUDGET_FULL) BUDGET_SHARED else st.budget.get(t))
  def namedClaimedStatus(s: int): bool = s >= DONE_OK and s <= DONE_NESTED
  def claimingStatus(s: int): bool =
    s == CLAIM_WAIT
      or s == HOOK_WAIT
      or s == EPOCH_WAIT
      or s == ADMITTED
      or (s >= RELEASE_OK and s <= RELEASE_INVALID_CWD)

  // ---------------------------------------------------------------- actions
  action init = all {
    st' = {
      hookReaders: 0, hookWriter: 0, activeRuns: 0, activeEpoch: EPOCH_NONE, filePrelude: 0,
      queue: List(), wedged: 0,
      status: turns.mapBy(t => IDLE), token: turns.mapBy(t => NO_TOKEN), budget: turns.mapBy(t => BUDGET_INF),
      namedGate: 0, namedSaved: 0, attached: 0, namedClaim: 0,
      creationGate: 0, publishing: 0, replenisher: 0, creationStale: 0,
      warm: 0, warmTarget: MIN_WARM, sessionsCreated: 0, claimers: 0, slots: 1, claimedSlotPresent: 1,
      poolTag: TAG_BUILTIN, ensureState: 0, demandedTag: TAG_BUILTIN, abortDrain: 0, finished: 0,
    },
  }
  action startTimeout = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(0) == IDLE,
    canClaimNow,
    st' = claimedState(0, BUDGET_FULL),
  }
  action startNestedInf = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(NESTED_TURN) == IDLE,
    canClaimNow,
    not(nestedConflictNow(NESTED_TURN)),
    st' = claimedState(NESTED_TURN, BUDGET_INF),
  }
  action startNestedTimeout = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(NESTED_TURN) == IDLE,
    canClaimNow,
    st' = claimedState(NESTED_TURN, BUDGET_FULL),
  }
  action startNamed = all {
    st.finished == 0,
    st.wedged == 0,
    st.namedGate == 0,
    st.namedClaim == 0,
    st.status.get(NAMED_TURN) == IDLE,
    canClaimNow,
    st' = claimedState(NAMED_TURN, BUDGET_INF).with("namedGate", 1),
  }

  // A completed named turn may be followed by another turn of the same session; the entry
  // keeps its claimed warm session between turns, so only the named gate is reacquired here.
  action restartNamed = all {
    st.finished == 0,
    st.wedged == 0,
    st.namedGate == 0,
    st.namedClaim == 1,
    st.status.get(NAMED_TURN) == DONE_OK,
    st' =
      st
        .with("status", st.status.set(NAMED_TURN, HOOK_WAIT))
        .with("budget", st.budget.set(NAMED_TURN, BUDGET_INF))
        .with("namedGate", 1)
        .with("namedClaim", 0),
  }

  // A named turn whose retained session was released (tag supersession) claims a fresh one.
  action restartNamedFresh = all {
    st.finished == 0,
    st.wedged == 0,
    st.namedGate == 0,
    st.namedClaim == 0,
    st.status.get(NAMED_TURN) == DONE_OK,
    canClaimNow,
    st' = claimedState(NAMED_TURN, BUDGET_INF).with("namedGate", 1),
  }

  // A nested invocation without --timeout is fast-rejected when another epoch is active;
  // the with-timeout variant takes the normal claim/hook/queue path instead.
  action nestedReject = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(NESTED_TURN) == IDLE,
    nestedConflictNow(NESTED_TURN),
    st' = st.with("status", st.status.set(NESTED_TURN, DONE_NESTED)),
  }

  // Pool.Claim runs before runInSession: a cold claim reserves the session before the hook.
  action coldTryFile(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 1,
    st.poolTag != TAG_BUILTIN,
    st.filePrelude == 0,
    st.queue.length() == 0,
    st.activeRuns == 0,   // mutant:file-prelude-exclusive
    st' = st.with("filePrelude", 1),
  }
  action coldReleaseGate(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 1,
    st.poolTag != TAG_BUILTIN,
    st.filePrelude == 0,
    st' = st.with("creationGate", 0),
  }

  // EnterFilePreludeBlocking queues behind active runs and existing waiters; AbortWedged
  // wakes it with OperationCanceledException, so it can never be enqueued after the wedge.
  action coldFileWait(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 0,
    st.filePrelude == 0,
    fileWaiterCount == 0,
    st.activeRuns > 0 or st.queue.length() > 0,
    st' = st.with("queue", st.queue.append(FILE_WAITER)),
  }
  action coldFileEnter(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 0,
    st.filePrelude == 0,
    headIsFileWaiter,
    st.activeRuns == 0,
    st' = st.with("filePrelude", 1).with("queue", st.queue.tail()),
  }

  // EnterFilePreludeBlocking acquires without queueing when no run or waiter holds the gate.
  action coldFileEnterFree(t: int): bool = all {
    st.finished == 0,
    st.wedged == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 0,
    st.filePrelude == 0,
    st.activeRuns == 0,
    st.queue.length() == 0,
    st' = st.with("filePrelude", 1),
  }
  action coldReacquire(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 0,
    st.filePrelude == 1,
    st' = st.with("creationGate", 1),
  }

  // Cold creation completes the Pool.Claim. A wedge that lands before Enter throws cancels
  // the run immediately after the claim, so the session is discarded instead of published.
  action coldCreate(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == CLAIM_WAIT,
    st.creationGate == 1,
    (st.poolTag == TAG_BUILTIN and st.filePrelude == 0)
      or (st.poolTag != TAG_BUILTIN and st.filePrelude == 1),
    st' =
      st
        .with("creationGate", 0)
        .with("filePrelude", 0)
        .with("status", st.status.set(t, if (st.wedged == 0) HOOK_WAIT else DONE_ABORTED))
        .with("claimers", if (st.wedged == 0) st.claimers else st.claimers - 1)
        .with("namedGate", if (st.wedged == 1 and isNamedTurn(t)) 0 else st.namedGate),
  }
  action hookEnterRead(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) == NO_TOKEN,
    st.hookWriter == 0,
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
    st.hookReaders == 0,   // mutant:hook-exclusive
    st' = st.with("token", st.token.set(NAMED_TURN, WRITE_TOKEN)).with("hookWriter", 1),
  }

  // The --timeout budget is armed before the hook wait and shared with the gate wait:
  // a hook timeout leaves BUDGET_FULL, while only a turn that reached the gate wait can
  // time out in the queue with BUDGET_SHARED.
  def hookLeaveState(t: int, doneStatus: int): State =
    st
      .with("status", st.status.set(t, doneStatus))
      .with("namedGate", if (isNamedTurn(t)) 0 else st.namedGate)
      .with("claimers", if (isNamedTurn(t)) st.claimers else st.claimers - 1)
      .with("namedClaim", if (isNamedTurn(t)) 1 else st.namedClaim)
  action hookTimeout(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) == NO_TOKEN,
    st.budget.get(t) == BUDGET_FULL,
    st' = hookLeaveState(t, DONE_TIMEOUT),
  }
  action hookCancel(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == HOOK_WAIT,
    st.token.get(t) == NO_TOKEN,
    st' = hookLeaveState(t, DONE_CANCELED),
  }
  action admitUpdate(t: int, nextQueue: List[int]): bool = all {
    st' =
      st
        .with("status", st.status.set(t, ADMITTED))
        .with("budget", budgetEnteredGate(t))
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
    st' =
      st
        .with("status", st.status.set(t, EPOCH_WAIT))
        .with("budget", budgetEnteredGate(t))
        .with("queue", st.queue.append(t)),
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
        .with("budget", st.budget.set(t, BUDGET_SHARED))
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
  // A budget can only expire while the gate actually blocks the waiter: a head waiter that
  // is compatible with the current state would be admitted even with an expired deadline.
  action timeoutQueued(t: int): bool = all {
    st.finished == 0,
    st.status.get(t) == EPOCH_WAIT,
    st.budget.get(t) == BUDGET_SHARED,
    not(canAdmitNow(t)),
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
  def releasedHookState(t: int, terminal: int): State =
    st
      .with("token", st.token.set(t, NO_TOKEN))
      .with("status", st.status.set(t, terminal))
      .with("hookReaders", if (st.token.get(t) == READ_TOKEN) st.hookReaders - 1 else st.hookReaders)
      .with("hookWriter", if (st.token.get(t) == WRITE_TOKEN) 0 else st.hookWriter)
      .with("namedGate", if (isNamedTurn(t)) 0 else st.namedGate)
      .with("claimers", if (isNamedTurn(t)) st.claimers else st.claimers - 1)
      .with("namedClaim", if (isNamedTurn(t)) 1 else st.namedClaim)
  action releaseHookCase(t: int, rel: int, done: int): bool = all {
    st.finished == 0, st.status.get(t) == rel, st.attached == 0,
    rel != RELEASE_OK or not(isNamedTurn(t)) or st.namedSaved == 1,
    st' = releasedHookState(t, done),
  }
  action releaseHook(t: int): bool = any {
    releaseHookCase(t, RELEASE_OK, DONE_OK),
    releaseHookCase(t, RELEASE_CANCELED, DONE_CANCELED),
    releaseHookCase(t, RELEASE_TIMEOUT, DONE_TIMEOUT),
    releaseHookCase(t, RELEASE_ABORTED, DONE_ABORTED),
    releaseHookCase(t, RELEASE_INVALID_CWD, DONE_INVALID_CWD),
  }

  // AbortWedged is the daemon's non-collateral wedged drain: queued and hook-holding waiters
  // are aborted in place (OperationCanceledException), a blocked file-prelude claimer fails,
  // while admitted runs and a claim that already holds the file prelude keep draining through
  // exitEpoch/releaseHook. The event is legal even when no waiter exists (shutdown).
  def abortReleaseTurns: Set[int] =
    turns.filter(t => st.status.get(t) == EPOCH_WAIT or (st.status.get(t) == HOOK_WAIT and st.token.get(t) != NO_TOKEN))
  def abortDoneTurns: Set[int] =
    turns.filter(t => st.status.get(t) == HOOK_WAIT and st.token.get(t) == NO_TOKEN)
  def abortClaimTurns: Set[int] =
    if (st.queue.select(x => x == FILE_WAITER).length() > 0) claimWaitingTurns else Set()
  def abortedStatus(t: int): int =
    if (abortReleaseTurns.contains(t)) RELEASE_ABORTED
    else if (abortDoneTurns.contains(t) or abortClaimTurns.contains(t)) DONE_ABORTED
    else st.status.get(t)
  def abortedStatusMap: int -> int =
    turns.fold(st.status, (acc, t) => acc.set(t, abortedStatus(t)))
  action abortWedged = all {
    st.finished == 0,
    st.wedged == 0,
    st' =
      st
        .with("wedged", 1)
        .with("queue", List())
        .with("status", abortedStatusMap)
        .with("namedGate", if (abortDoneTurns.contains(NAMED_TURN) or abortClaimTurns.contains(NAMED_TURN)) 0 else st.namedGate)
        .with("claimers", st.claimers - (abortDoneTurns.filter(t => not(isNamedTurn(t))).size() + abortClaimTurns.size()))
        .with("namedClaim", if (abortDoneTurns.contains(NAMED_TURN)) 1 else st.namedClaim)
        .with("sessionsCreated", st.sessionsCreated - abortClaimTurns.size())
        .with("abortDrain", if (st.activeRuns > 0) 1 else 2),
  }

  // SessionPool backfill: only a quiet pool replenishes; creationGate serializes creation and
  // Publishing marks the handoff of a freshly created session into the pool (it can land warm
  // or stale when the prelude tag changed during creation).
  action replenishBegin = all {
    st.finished == 0,
    st.claimers == 0,
    st.replenisher == 0,
    st.creationGate == 0,
    st.publishing == 0,
    st.slots >= 1,
    st.warm < st.warmTarget,
    st.sessionsCreated < MAX_SESSIONS,
    st.activeRuns == 0,
    st.queue.length() == 0,
    hookWaitTurns.size() == 0,
    claimWaitingTurns.size() == 0,
    waitingTurns.size() == 0,
    st' =
      st
        .with("replenisher", 1)
        .with("creationGate", 1)
        .with("creationStale", 0)
        .with("sessionsCreated", st.sessionsCreated + 1)
        .with("claimers", st.claimers + 1)
        .with("claimedSlotPresent", 1),
  }
  action replenishTryFile = all {
    st.finished == 0,
    st.replenisher == 1,
    st.creationGate == 1,
    st.filePrelude == 0,
    st.poolTag != TAG_BUILTIN,
    st.queue.length() == 0,
    st.activeRuns == 0,
    st' = st.with("filePrelude", 1),
  }
  action replenishCreate = all {
    st.finished == 0,
    st.replenisher == 1,
    st.creationGate == 1,
    (st.poolTag == TAG_BUILTIN and st.filePrelude == 0)
      or (st.poolTag != TAG_BUILTIN and st.filePrelude == 1),
    st' = st.with("creationGate", 0).with("filePrelude", 0).with("publishing", 1),
  }
  action publishLandWarm = all {
    st.finished == 0,
    st.publishing == 1,
    st.replenisher == 1,
    st.creationStale == 0,
    st.warm < st.warmTarget,
    st' =
      st
        .with("publishing", 0)
        .with("replenisher", 0)
        .with("warm", st.warm + 1)
        .with("claimers", st.claimers - 1),   // mutant:claim-accounting
  }
  action publishLandStale = all {
    st.finished == 0,
    st.publishing == 1,
    st.replenisher == 1,
    st.creationStale == 1,
    st' = st.with("publishing", 0).with("replenisher", 0).with("claimers", st.claimers - 1),
  }

  // A prelude tag supersession (file changed on disk) discards the warm queue; the retained
  // named session is released too, so its next turn claims against the new tag.
  def tagChangedState(tag: int): State =
    st
      .with("poolTag", tag)
      .with("warm", 0)
      .with("ensureState", if (st.ensureState == 2) 0 else st.ensureState)
      .with("creationStale", if (st.replenisher == 1) 1 else 0)
      .with("namedClaim", if (st.namedClaim == 1) 0 else st.namedClaim)
      .with("claimers", if (st.namedClaim == 1) st.claimers - 1 else st.claimers)
  action tagChangeTo(tag: int): bool = all {
    st.finished == 0,
    st.poolTag != tag,
    st.namedGate == 0,
    not(claimingStatus(st.status.get(NAMED_TURN))),
    st' = tagChangedState(tag),
  }
  action tagChange = any { tagChangeTo(TAG_FILE_V1), tagChangeTo(TAG_FILE_V2), tagChangeTo(TAG_BUILTIN) }

  // ActivateSpec/EnsureWarm promotes the desired spec slot at a named-turn boundary. A second
  // distinct spec takes a second slot; a third one is trimmed only when no claim pins a slot,
  // otherwise the pool keeps three slots until evict runs after the claims drain.
  def trimmedSlots: int =
    if (st.slots == 0) 1
    else if (st.slots + 1 <= 2) st.slots + 1
    else if (st.claimers == 0) 2
    else 3
  def activatedState(tag: int): State =
    st
      .with("ensureState", 1)
      .with("demandedTag", tag)
      .with("slots", if (tag == st.poolTag) (if (st.slots == 0) 1 else st.slots) else trimmedSlots)
      .with("warm", if (tag == st.poolTag) st.warm else 0)
      .with("poolTag", tag)
      .with("claimedSlotPresent", 1)
  action activateSpecTo(tag: int): bool = all {
    st.finished == 0,
    st.namedGate == 0,
    not(claimingStatus(st.status.get(NAMED_TURN))),
    st.status.get(NAMED_TURN) != IDLE or st.namedClaim == 0,
    st' = activatedState(tag),
  }
  action activateSpec = any { activateSpecTo(TAG_BUILTIN), activateSpecTo(TAG_FILE_V1), activateSpecTo(TAG_FILE_V2) }

  // EnsureWarm raises the adaptive target to the configured maximum before waiting for a
  // full warm pool; a named activation does not take this warmup transition.
  action ensureRaiseTarget = all {
    st.finished == 0,
    st.ensureState == 1,
    st.warmTarget == MIN_WARM,
    st' = st.with("warmTarget", MAX_WARM),
  }

  // Idle cooldown: with no active claimers, replenisher, publication or pending warmup,
  // drop the adaptive target back to MIN_WARM and retire idle warm capacity above it.
  action decayWarmTarget = all {
    st.finished == 0,
    st.warmTarget == MAX_WARM,
    st.claimers == 0,
    st.replenisher == 0,
    st.publishing == 0,
    st.creationGate == 0,
    st.ensureState != 1,
    st' =
      st
        .with("warmTarget", MIN_WARM)
        .with("warm", if (st.warm > MIN_WARM) MIN_WARM else st.warm),
  }

  action ensureOk = all {
    st.finished == 0,
    st.ensureState == 1,
    st.poolTag == st.demandedTag,   // mutant:ensure-tag
    st.warm == TARGET_WARM,
    st' = st.with("ensureState", 2),
  }
  action ensureFailFast = all {
    st.finished == 0,
    st.ensureState == 1,
    st.poolTag != st.demandedTag,
    st' = st.with("ensureState", 3),
  }

  // trimExcessPools evicts a zero-claimer slot only; the claimed slot stays until claims drain.
  action evict = all {
    st.finished == 0,
    st.slots == 3,
    st.claimers == 0,   // mutant:retention
    st.warm == 0,
    st' = st.with("slots", 2).with("claimedSlotPresent", 0),
  }
  action disposeNamed = all {
    st.finished == 0,
    st.namedGate == 0,
    st.namedClaim == 1,
    st.status.get(NAMED_TURN) == DONE_OK,
    st' =
      st
        .with("namedClaim", 0)
        .with("claimers", st.claimers - 1),
  }
  action finish = all {
    st.finished == 0,
    doneTurns.size() == TURN_COUNT,
    st.queue.length() == 0,
    st.activeRuns == 0,
    st.filePrelude == 0,
    st.claimers == 0,
    st.publishing == 0,
    st.replenisher == 0,
    st.creationGate == 0,
    st' = st.with("finished", 1),
  }

  // Only terminal states stutter; any other state without an enabled action is a TLC deadlock.
  action stutter = all {
    st.finished == 1,
    st' = st,
  }
  action step = any {
    startTimeout,
    startNestedInf,
    startNestedTimeout,
    startNamed,
    restartNamed,
    restartNamedFresh,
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
    coldTryFile(0), coldTryFile(1), coldTryFile(2),
    coldReleaseGate(0), coldReleaseGate(1), coldReleaseGate(2),
    coldFileWait(0), coldFileWait(1), coldFileWait(2),
    coldFileEnter(0), coldFileEnter(1), coldFileEnter(2),
    coldFileEnterFree(0), coldFileEnterFree(1), coldFileEnterFree(2),
    coldReacquire(0), coldReacquire(1), coldReacquire(2),
    coldCreate(0), coldCreate(1), coldCreate(2),
    abortWedged,
    replenishBegin, replenishTryFile, replenishCreate, publishLandWarm, publishLandStale,
    tagChange, activateSpec, ensureRaiseTarget, decayWarmTarget, ensureOk, ensureFailFast, evict, disposeNamed,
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
    st.filePrelude == 1 implies st.claimers >= 1,
    st.filePrelude == 1 implies (claimWaitingTurns.size() == 1 or st.replenisher == 1),
  }

  val queueAccounting: bool = and {
    st.queue.length() == waitingTurns.size() + fileWaiterCount,
    queuedTurnCount == waitingTurns.size(),
    waitingTurns.forall(t => st.queue.select(x => x == t).length() == 1),
    fileWaiterCount <= 1,
    st.queue.select(x => x != FILE_WAITER and st.status.get(x) != EPOCH_WAIT).length() == 0,
    st.queue.select(x => x != FILE_WAITER and st.token.get(x) == NO_TOKEN).length() == 0,
    fileWaiterCount == 0
      or (st.claimers >= 1
          and st.wedged == 0
          and st.creationGate == 0
          and st.filePrelude == 0
          and claimWaitingTurns.size() == 1),
  }

  val inFlightHoldsToken: bool = inFlightTurns.forall(t => st.token.get(t) != NO_TOKEN)

  val doneHoldsNoClaim: bool = and {
    doneTurns.forall(t => st.token.get(t) == NO_TOKEN),
    doneTurns.forall(t => st.queue.select(x => x == t).length() == 0),
    doneTurns.size() + inFlightTurns.size() + idleTurns.size() + hookWaitTurns.size() + claimWaitingTurns.size()
      == TURN_COUNT,
    turns.forall(t => st.status.get(t) >= 0 and st.status.get(t) <= CLAIM_WAIT),
  }

  val namedOwnership: bool = and {
    st.namedGate >= 0,
    st.namedGate <= 1,
    st.namedClaim >= 0,
    st.namedClaim <= 1,
    st.attached == 0 or st.hookWriter == 1,
    st.attached == 0 or st.hookReaders == 0,
    st.attached == 0 or st.namedGate == 1,
    st.attached == 0
      or st.status.get(NAMED_TURN) == ADMITTED
      or st.status.get(NAMED_TURN) == RELEASE_OK,
    st.attached == 0 or st.status.get(NAMED_TURN) != ADMITTED or st.activeRuns == 1,
    st.attached + st.namedSaved <= 1,
    st.namedClaim == 0 or st.namedGate == 0,
    st.namedClaim == 0 or namedClaimedStatus(st.status.get(NAMED_TURN)),
  }

  val claimAccounting: bool = and {
    st.claimers >= 0,
    st.claimers <= TURN_COUNT + 1,
    st.claimers ==
      turns.filter(t => claimingStatus(st.status.get(t))).size()
        + st.namedClaim
        + st.replenisher,
    st.creationGate >= 0,
    st.creationGate <= 1,
    st.publishing >= 0,
    st.publishing <= 1,
    st.replenisher >= 0,
    st.replenisher <= 1,
    st.creationGate == 1
      implies (st.claimers >= 1 and st.publishing == 0 and (claimWaitingTurns.size() == 1 or st.replenisher == 1)),
    st.publishing == 1 implies (st.claimers >= 1 and st.replenisher == 1),
    st.publishing == 1 implies st.creationGate == 0,
  }

  val poolAccounting: bool = and {
    st.warm >= 0,
    st.warm <= TARGET_WARM,
    st.sessionsCreated >= 0,
    st.sessionsCreated <= MAX_SESSIONS,
    st.sessionsCreated >= st.warm + st.claimers,
    st.slots >= 0,
    st.slots <= 3,
    st.claimedSlotPresent >= 0,
    st.claimedSlotPresent <= 1,
    st.claimedSlotPresent == 1 implies st.slots >= 1,
  }

  val adaptiveBounds: bool = and {
    st.warmTarget >= MIN_WARM,
    st.warmTarget <= MAX_WARM,
    st.warm <= st.warmTarget,
  }

  val retentionProtectsClaimers: bool = st.claimers == 0 or st.claimedSlotPresent == 1

  val ensureTagSound: bool = and {
    st.ensureState >= 0,
    st.ensureState <= 3,
    st.ensureState != 2 or st.poolTag == st.demandedTag,
    st.demandedTag >= TAG_BUILTIN,
    st.demandedTag <= TAG_FILE_V2,
  }

  val nestedRejectBeforeWait: bool =
    st.status.get(NESTED_TURN) != DONE_NESTED
      or (st.token.get(NESTED_TURN) == NO_TOKEN
          and st.queue.select(x => x == NESTED_TURN).length() == 0
          and st.budget.get(NESTED_TURN) == BUDGET_INF)

  // Shared --timeout budget: BUDGET_FULL is only the pre-gate acquisition phase, a queue
  // timeout is only reachable with BUDGET_SHARED, and one turn never spends it twice.
  val budgetAccounting: bool = and {
    turns.forall(t => st.budget.get(t) >= BUDGET_INF and st.budget.get(t) <= BUDGET_SHARED),
    turns.forall(t =>
      st.budget.get(t) != BUDGET_SHARED
        or (st.status.get(t) != IDLE
            and st.status.get(t) != HOOK_WAIT
            and st.status.get(t) != CLAIM_WAIT)),
    turns.forall(t =>
      st.budget.get(t) != BUDGET_FULL
        or (st.status.get(t) == HOOK_WAIT
            or st.status.get(t) == CLAIM_WAIT
            or st.status.get(t) == DONE_TIMEOUT
            or st.status.get(t) == DONE_CANCELED
            or st.status.get(t) == DONE_ABORTED
            or st.status.get(t) == RELEASE_ABORTED)),
    turns.forall(t => st.status.get(t) != RELEASE_TIMEOUT or st.budget.get(t) == BUDGET_SHARED),
    turns.forall(t => st.status.get(t) != DONE_TIMEOUT or st.budget.get(t) != BUDGET_INF),
  }

  val wedgedNoWaiters: bool = st.wedged == 0 or (st.queue.length() == 0 and waitingTurns.size() == 0)

  val wedgedStopsAdmission: bool =
    st.wedged == 0 or (waitingTurns.size() == 0 and hookWaitTurns.size() == 0)

  val wedgeDrainSound: bool = and {
    st.abortDrain >= 0,
    st.abortDrain <= 2,
    st.abortDrain == 0 implies st.wedged == 0,
    st.abortDrain != 0 implies st.wedged == 1,
  }

  val safety: bool = and {
    hookMutualExclusion,
    hookAccounting,
    epochAccounting,
    filePreludeExclusive,
    queueAccounting,
    inFlightHoldsToken,
    doneHoldsNoClaim,
    namedOwnership,
    claimAccounting,
    poolAccounting,
    adaptiveBounds,
    retentionProtectsClaimers,
    ensureTagSound,
    nestedRejectBeforeWait,
    budgetAccounting,
    wedgedNoWaiters,
    wedgedStopsAdmission,
    wedgeDrainSound,
  }

  // ------------------------------------------------- reachability witnesses
  val observeSameEpochOverlap: bool = st.activeRuns == 2

  val observeFilePrelude: bool = st.filePrelude == 1 and st.activeRuns == 0

  val observePublishing: bool = st.publishing == 1 and st.replenisher == 1

  val observeNamedHandlers: bool = st.attached == 1 and st.hookWriter == 1

  val observeNestedReject: bool = st.status.get(NESTED_TURN) == DONE_NESTED

  val observeToctouBalance: bool =
    turns.exists(t => st.status.get(t) == DONE_INVALID_CWD) and st.activeRuns == 0

  // RELEASE_TIMEOUT is only produced by timeoutQueued, i.e. a waiter that reached the gate
  // queue and exhausted its shared budget there.
  val observeQueueTimeout: bool = turns.exists(t => st.status.get(t) == RELEASE_TIMEOUT)

  // abortDrain == 1 records that the wedge landed while a run was admitted; the turn then
  // drains through exitEpoch/releaseHook, so this state is only reachable after a real drain.
  val observeAbortDrain: bool = and {
    st.wedged == 1,
    st.abortDrain == 1,
    st.activeRuns == 0,
    st.queue.length() == 0,
    doneTurns.size() == TURN_COUNT,
  }

  val observeFifoQueue: bool = st.queue.length() >= 2 and st.status.get(st.queue.head()) == EPOCH_WAIT

  // A claim pins the pool: the third activated spec is not trimmed until claims drain.
  val observeRetention: bool = st.slots == 3 and st.claimers > 0

  val observeEnsureWarm: bool = st.ensureState == 2 and st.warm == TARGET_WARM

  // A cold pool miss raises the adaptive target to MAX_WARM without an EnsureWarm activation.
  val observeAdaptiveBump: bool = st.warmTarget == MAX_WARM and st.ensureState == 0

  // After a completed warmup (ensureState == 2, warm == MAX_WARM), idle decay returns both
  // the adaptive target and warm capacity to MIN_WARM.
  val observeAdaptiveDecay: bool =
    st.ensureState == 2 and st.warmTarget == MIN_WARM and st.warm <= MIN_WARM
}
