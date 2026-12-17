module internal Fsiond.GlobalHooks

open System
open System.Collections.Generic
open System.Reflection
open System.Runtime.Loader
open System.Threading
open System.Threading.Tasks

// Process-wide delegate hooks that user code can subscribe to and that a shared reactor must
// clean up by ownership (declaring/target assembly), never by timestamp deltas across concurrent turns.
[<Literal>]
let HookSlotCount = 13

[<NoComparison; NoEquality>]
type HookSnapshot =
    { Slots: Delegate[][]
      Active: uint16 }

[<NoComparison; NoEquality>]
type SessionHandlers = { Hooks: HookSnapshot }

let private registryGate = obj ()
let private emptyHandlers: Delegate[] = [||]

let private slotNames =
    [| "ProcessExit"
       "DomainUnload"
       "UnhandledException"
       "FirstChanceException"
       "UnobservedTaskException"
       "CancelKeyPress"
       "AssemblyLoad"
       "TypeResolve"
       "ResourceResolve"
       "AssemblyResolve"
       "Resolving"
       "ResolvingUnmanagedDll"
       "Unloading" |]

let private slotBits: uint16[] =
    Array.init HookSlotCount (fun slot -> uint16 (1u <<< slot))

let private createEmptySlots () =
    Array.init HookSlotCount (fun _ -> emptyHandlers)

let private makeSnapshot (slots: Delegate[][]) : HookSnapshot =
    let mutable active = 0us

    for slot in 0 .. HookSlotCount - 1 do
        let handlers = slots.[slot]

        if isNull handlers then
            slots.[slot] <- emptyHandlers
        elif handlers.Length > 0 then
            active <- active ||| slotBits.[slot]

    { Slots = slots; Active = active }

let emptySnapshot: HookSnapshot = makeSnapshot (createEmptySlots())

let emptySessionHandlers: SessionHandlers = { Hooks = emptySnapshot }

let private slotOfName (name: string) : int option =
    let mutable found = -1
    let mutable slot = 0

    while found < 0 && slot < HookSlotCount do
        if String.Equals(slotNames.[slot], name, StringComparison.Ordinal) then
            found <- slot

        slot <- slot + 1

    if found >= 0 then Some found else None

let private handlersAt (slot: int) (hooks: HookSnapshot) : Delegate[] =
    if (hooks.Active &&& slotBits.[slot]) = 0us then
        emptyHandlers
    else
        let handlers = hooks.Slots.[slot]
        if isNull handlers then emptyHandlers else handlers

let private invocationList (handler: Delegate) =
    if isNull handler then
        emptyHandlers
    else
        let handlers = handler.GetInvocationList()
        if isNull handlers then emptyHandlers else handlers

let private readField (field: FieldInfo) (target: obj) : Delegate[] =
    if isNull field then
        emptyHandlers
    else
        try
            match field.GetValue target with
            | :? Delegate as chain -> invocationList chain
            | _ -> emptyHandlers
        with _ ->
            emptyHandlers

let private writeField (field: FieldInfo) (target: obj) (handlers: Delegate[]) =
    if not (isNull field) then
        try
            let mutable chain: Delegate = null

            for handler in handlers do
                chain <- Delegate.Combine(chain, handler)

            field.SetValue(target, chain)
        with _ ->
            ()

let private staticField (hookType: Type) (name: string) =
    hookType.GetField(name, BindingFlags.Static ||| BindingFlags.NonPublic)

let private instanceField (hookType: Type) (name: string) =
    hookType.GetField(name, BindingFlags.Instance ||| BindingFlags.NonPublic)

let private staticEvent (hookType: Type) (name: string) =
    hookType.GetEvent(name, BindingFlags.Static ||| BindingFlags.Public)

let private instanceEvent (hookType: Type) (name: string) =
    hookType.GetEvent(name, BindingFlags.Instance ||| BindingFlags.Public)

let private appDomain = AppDomain.CurrentDomain
let private defaultContext = AssemblyLoadContext.Default

let private processExitField = instanceField typeof<AppDomain> "ProcessExit"
let private domainUnloadField = instanceField typeof<AppDomain> "DomainUnload"
let private unhandledExceptionField = staticField typeof<AppContext> "UnhandledException"
let private firstChanceField = staticField typeof<AppContext> "FirstChanceException"
let private unobservedTaskField = staticField typeof<TaskScheduler> "UnobservedTaskException"
let private cancelCallbacksField = staticField typeof<Console> "s_cancelCallbacks"
let private assemblyLoadField = staticField typeof<AssemblyLoadContext> "AssemblyLoad"
let private typeResolveField = staticField typeof<AssemblyLoadContext> "TypeResolve"
let private resourceResolveField = staticField typeof<AssemblyLoadContext> "ResourceResolve"
let private assemblyResolveField = staticField typeof<AssemblyLoadContext> "AssemblyResolve"
let private resolvingField = instanceField typeof<AssemblyLoadContext> "_resolving"
let private resolvingUnmanagedDllField = instanceField typeof<AssemblyLoadContext> "_resolvingUnmanagedDll"
let private unloadingField = instanceField typeof<AssemblyLoadContext> "_unloading"

let private processExitEvent = instanceEvent typeof<AppDomain> "ProcessExit"
let private domainUnloadEvent = instanceEvent typeof<AppDomain> "DomainUnload"
let private appDomainUnhandledEvent = instanceEvent typeof<AppDomain> "UnhandledException"
let private appDomainFirstChanceEvent = instanceEvent typeof<AppDomain> "FirstChanceException"
let private appDomainAssemblyLoadEvent = instanceEvent typeof<AppDomain> "AssemblyLoad"
let private appDomainTypeResolveEvent = instanceEvent typeof<AppDomain> "TypeResolve"
let private appDomainResourceResolveEvent = instanceEvent typeof<AppDomain> "ResourceResolve"
let private appDomainAssemblyResolveEvent = instanceEvent typeof<AppDomain> "AssemblyResolve"
let private unobservedTaskEvent = staticEvent typeof<TaskScheduler> "UnobservedTaskException"
let private cancelKeyPressEvent = staticEvent typeof<Console> "CancelKeyPress"
let private resolvingEvent = instanceEvent typeof<AssemblyLoadContext> "Resolving"
let private resolvingUnmanagedDllEvent = instanceEvent typeof<AssemblyLoadContext> "ResolvingUnmanagedDll"
let private unloadingEvent = instanceEvent typeof<AssemblyLoadContext> "Unloading"

let private slotFields =
    [| processExitField
       domainUnloadField
       unhandledExceptionField
       firstChanceField
       unobservedTaskField
       cancelCallbacksField
       assemblyLoadField
       typeResolveField
       resourceResolveField
       assemblyResolveField
       resolvingField
       resolvingUnmanagedDllField
       unloadingField |]

let private slotFieldTargets =
    [| box appDomain
       box appDomain
       null
       null
       null
       null
       null
       null
       null
       null
       box defaultContext
       box defaultContext
       box defaultContext |]

let private slotEvents =
    [| processExitEvent
       domainUnloadEvent
       appDomainUnhandledEvent
       appDomainFirstChanceEvent
       unobservedTaskEvent
       cancelKeyPressEvent
       appDomainAssemblyLoadEvent
       appDomainTypeResolveEvent
       appDomainResourceResolveEvent
       appDomainAssemblyResolveEvent
       resolvingEvent
       resolvingUnmanagedDllEvent
       unloadingEvent |]

let private slotEventTargets =
    [| box appDomain
       box appDomain
       box appDomain
       box appDomain
       null
       null
       box appDomain
       box appDomain
       box appDomain
       box appDomain
       box defaultContext
       box defaultContext
       box defaultContext |]

let private readSlot (slot: int) =
    let field = slotFields.[slot]
    if isNull field then emptyHandlers else readField field slotFieldTargets.[slot]

let private fieldAdd (field: FieldInfo) (target: obj) (handler: Delegate) =
    try
        writeField field target (Array.append (readField field target) [| handler |])
    with _ ->
        ()

let private fieldRemove (field: FieldInfo) (target: obj) (handler: Delegate) =
    try
        let current = readField field target

        if current.Length > 0 then
            let mutable chain: Delegate = null

            for existing in current do
                chain <- Delegate.Combine(chain, existing)

            chain <- Delegate.Remove(chain, handler)
            writeField field target (if isNull chain then emptyHandlers else chain.GetInvocationList())
    with _ ->
        ()

let private addSlot (slot: int) (handler: Delegate) =
    let event = slotEvents.[slot]

    let added =
        if isNull event then
            false
        else
            try
                event.AddEventHandler(slotEventTargets.[slot], handler)
                true
            with _ ->
                false

    if not added then
        fieldAdd slotFields.[slot] slotFieldTargets.[slot] handler

let private removeSlot (slot: int) (handler: Delegate) =
    let event = slotEvents.[slot]

    let removed =
        if isNull event then
            false
        else
            try
                event.RemoveEventHandler(slotEventTargets.[slot], handler)
                true
            with _ ->
                false

    if not removed then
        fieldRemove slotFields.[slot] slotFieldTargets.[slot] handler

let snapshot () : HookSnapshot =
    let slots = createEmptySlots ()

    for slot in 0 .. HookSlotCount - 1 do
        slots.[slot] <- readSlot slot

    makeSnapshot slots

let handlersOf (name: string) (hooks: HookSnapshot) : Delegate[] =
    match slotOfName name with
    | Some slot -> handlersAt slot hooks
    | None -> emptyHandlers

let ofEntries (entries: (string * Delegate[]) seq) : HookSnapshot =
    let slots = createEmptySlots ()

    for name, handlers in entries do
        match slotOfName name with
        | Some slot ->
            slots.[slot] <- (if isNull handlers then emptyHandlers else handlers)
        | None -> ()

    makeSnapshot slots

let combine (first: HookSnapshot) (second: HookSnapshot) : HookSnapshot =
    let slots = createEmptySlots ()

    for slot in 0 .. HookSlotCount - 1 do
        let hasFirst = (first.Active &&& slotBits.[slot]) <> 0us
        let hasSecond = (second.Active &&& slotBits.[slot]) <> 0us

        match hasFirst, hasSecond with
        | true, true -> slots.[slot] <- Array.append first.Slots.[slot] second.Slots.[slot]
        | true, false -> slots.[slot] <- first.Slots.[slot]
        | false, true -> slots.[slot] <- second.Slots.[slot]
        | false, false -> ()

    makeSnapshot slots

let private contains (haystack: Delegate[]) (candidate: Delegate) =
    haystack |> Array.exists (fun existing -> Object.ReferenceEquals(existing, candidate))

let private subtract (source: Delegate[]) (candidates: Delegate[]) : Delegate[] =
    let consumed = Array.zeroCreate<bool> source.Length

    candidates
    |> Array.filter (fun candidate ->
        let mutable matchIndex = -1
        let mutable index = 0

        while matchIndex < 0 && index < source.Length do
            if not consumed.[index] && Object.ReferenceEquals(source.[index], candidate) then
                matchIndex <- index

            index <- index + 1

        if matchIndex >= 0 then
            consumed.[matchIndex] <- true
            false
        else
            true)

let diff (before: HookSnapshot) (after: HookSnapshot) : HookSnapshot =
    let slots = createEmptySlots ()
    let mask = before.Active ||| after.Active

    for slot in 0 .. HookSlotCount - 1 do
        if (mask &&& slotBits.[slot]) <> 0us then
            let remaining = subtract (handlersAt slot before) (handlersAt slot after)
            if remaining.Length > 0 then slots.[slot] <- remaining

    makeSnapshot slots

let flatten (hooks: HookSnapshot) : Delegate[] =
    if hooks.Active = 0us then
        emptyHandlers
    else
        let mutable count = 0

        for slot in 0 .. HookSlotCount - 1 do
            if (hooks.Active &&& slotBits.[slot]) <> 0us then
                count <- count + hooks.Slots.[slot].Length

        let result = Array.zeroCreate<Delegate> count
        let mutable offset = 0

        for slot in 0 .. HookSlotCount - 1 do
            if (hooks.Active &&& slotBits.[slot]) <> 0us then
                let handlers = hooks.Slots.[slot]
                Array.blit handlers 0 result offset handlers.Length
                offset <- offset + handlers.Length

        result

let isEmpty (hooks: HookSnapshot) = hooks.Active = 0us

let remove (hooks: HookSnapshot) =
    lock registryGate (fun () ->
        for slot in 0 .. HookSlotCount - 1 do
            if (hooks.Active &&& slotBits.[slot]) <> 0us then
                for handler in handlersAt slot hooks do
                    removeSlot slot handler)

let add (hooks: HookSnapshot) =
    lock registryGate (fun () ->
        for slot in 0 .. HookSlotCount - 1 do
            if (hooks.Active &&& slotBits.[slot]) <> 0us then
                for handler in handlersAt slot hooks do
                    addSlot slot handler)

let private assemblyKey (assembly: Assembly) =
    try
        Some(assembly.GetName().Name, assembly.ManifestModule.ModuleVersionId)
    with _ ->
        None

let private ownerAnalysis (handler: Delegate) : Assembly[] * bool =
    let found = ResizeArray<Assembly>()
    let visited = HashSet<obj>(HashIdentity.Reference)
    let pending = Stack<Delegate>()
    pending.Push handler

    let mutable truncated = false
    let mutable steps = 0

    while pending.Count > 0 && not truncated do
        let current = pending.Pop()
        steps <- steps + 1

        if steps > 64 then
            truncated <- true
        elif visited.Add(box current) then
            try
                let methodInfo = current.Method

                if not (isNull methodInfo) then
                    if not (isNull methodInfo.DeclaringType) then
                        found.Add methodInfo.DeclaringType.Assembly
                    elif not (isNull methodInfo.Module) then
                        found.Add methodInfo.Module.Assembly

                let target = current.Target

                if not (isNull target) then
                    found.Add(target.GetType().Assembly)

                    match target with
                    | :? Delegate as inner -> pending.Push inner
                    | _ -> ()
            with _ ->
                ()

    let distinct =
        found
        |> Seq.distinctBy (fun assembly -> assemblyKey assembly)
        |> Seq.toArray

    distinct, truncated

let ownerAssemblies (handler: Delegate) : Assembly[] =
    ownerAnalysis handler |> fst

// FSI's DynamicAssemblies entries are AssemblyBuilder wrappers: the runtime assembly behind a
// delegate's declaring type is a distinct object with the same name and MVID, so identity is the
// module version id, never the reference.
let ownedSubset (assemblies: Assembly[]) (exempt: Delegate[]) (hooks: HookSnapshot) : HookSnapshot =
    let ownedKeys = assemblies |> Array.choose assemblyKey

    let isOwned (handler: Delegate) =
        let owners, truncated = ownerAnalysis handler

        not truncated
        && (owners
            |> Array.exists (fun assembly ->
                assembly.IsCollectible
                && (match assemblyKey assembly with
                    | Some key -> ownedKeys |> Array.exists (fun owned -> owned = key)
                    | None -> false)))
        && not (contains exempt handler)

    let slots = createEmptySlots ()

    for slot in 0 .. HookSlotCount - 1 do
        if (hooks.Active &&& slotBits.[slot]) <> 0us then
            let filtered = handlersAt slot hooks |> Array.filter isOwned
            if filtered.Length > 0 then slots.[slot] <- filtered

    makeSnapshot slots

[<NoComparison; NoEquality>]
type private SessionOwnership =
    { Assemblies: (unit -> Assembly[]) ref
      Handlers: HookSnapshot ref }

let private registered = ResizeArray<int * SessionOwnership>()
let mutable private nextRegistration = 0

let beginSessionOwnership () : int =
    lock registryGate (fun () ->
        nextRegistration <- nextRegistration + 1
        registered.Add(nextRegistration, { Assemblies = ref (fun () -> [||]); Handlers = ref emptySnapshot })
        nextRegistration)

let setSessionAssemblies (registration: int) (provider: unit -> Assembly[]) =
    lock registryGate (fun () ->
        match registered |> Seq.tryFind (fun (candidate, _) -> candidate = registration) with
        | Some (_, entry) -> entry.Assemblies.Value <- provider
        | None -> ())

let setSessionHandlers (registration: int) (handlers: SessionHandlers) =
    lock registryGate (fun () ->
        match registered |> Seq.tryFind (fun (candidate, _) -> candidate = registration) with
        | Some (_, entry) -> entry.Handlers.Value <- handlers.Hooks
        | None -> ())

// Detach and unregister under the same lock a drift check takes, so a concurrent turn can never
// observe a live session's delegates as either foreign or unexpectedly missing.
let retireSessionHandlers (registration: int) (handlers: SessionHandlers) =
    lock registryGate (fun () ->
        remove handlers.Hooks

        if registration > 0 then
            match registered |> Seq.tryFindIndex (fun (candidate, _) -> candidate = registration) with
            | Some index -> registered.RemoveAt index
            | None -> ())

let private registeredAssemblyKeysExcept (excludeRegistration: int) =
    let keys = ResizeArray<string * Guid>()

    for registration, entry in registered do
        if registration <> excludeRegistration then
            try
                for assembly in entry.Assemblies.Value () do
                    match assemblyKey assembly with
                    | Some key -> keys.Add key
                    | None -> ()
            with _ ->
                ()

    keys

let private registeredAssemblyKeys () = registeredAssemblyKeysExcept -1

let private ownedByRegisteredSession (keys: ResizeArray<string * Guid>) (handler: Delegate) =
    let owners, truncated = ownerAnalysis handler

    not truncated
    && (owners
        |> Array.exists (fun assembly ->
            assembly.IsCollectible
            && (match assemblyKey assembly with
                | Some key -> keys |> Seq.exists (fun owned -> owned = key)
                | None -> false)))

// Session creation is not hook-isolated, so a before/after diff can include handlers attached by
// a concurrently evaluating sibling. Drop only handlers owned by other registered sessions.
let filterOtherSessionHandlers (registration: int) (hooks: HookSnapshot) : HookSnapshot =
    lock registryGate (fun () ->
        let otherKeys = registeredAssemblyKeysExcept registration
        let slots = createEmptySlots ()

        for slot in 0 .. HookSlotCount - 1 do
            if (hooks.Active &&& slotBits.[slot]) <> 0us then
                let filtered = handlersAt slot hooks |> Array.filter (ownedByRegisteredSession otherKeys >> not)
                if filtered.Length > 0 then slots.[slot] <- filtered

        makeSnapshot slots)

let private isHostOwned (handler: Delegate) =
    let owners, truncated = ownerAnalysis handler

    not truncated
    && owners.Length > 0
    && owners
       |> Array.forall (fun assembly ->
           not assembly.IsCollectible && HandleTracker.isTrustedRuntimeAssembly assembly)

let describe (handler: Delegate) =
    try
        let methodName =
            if isNull handler.Method then
                "<null>"
            elif isNull handler.Method.DeclaringType then
                handler.Method.Module.Name + "!" + handler.Method.Name
            else
                handler.Method.DeclaringType.FullName + "." + handler.Method.Name

        let targetName =
            match handler.Target with
            | null -> "static"
            | target -> target.GetType().FullName

        methodName + " target=" + targetName
    with _ ->
        "<undescribable>"

let unexpectedHandlers (baseline: HookSnapshot) : (string * Delegate)[] =
    lock registryGate (fun () ->
        let mutable expected = baseline

        for _, entry in registered do
            expected <- combine expected entry.Handlers.Value

        let current = snapshot ()
        let ownedKeys = registeredAssemblyKeys ()
        let results = ResizeArray<string * Delegate>()
        let mask = expected.Active ||| current.Active

        for slot in 0 .. HookSlotCount - 1 do
            if (mask &&& slotBits.[slot]) <> 0us then
                let name = slotNames.[slot]
                let expectedHandlers = handlersAt slot expected
                let currentHandlers = handlersAt slot current

                let added =
                    subtract expectedHandlers currentHandlers
                    |> Array.filter (isHostOwned >> not)
                    |> Array.filter (ownedByRegisteredSession ownedKeys >> not)

                for handler in added do
                    results.Add("added:" + name, handler)

                for handler in subtract currentHandlers expectedHandlers do
                    results.Add("missing:" + name, handler)

        results.ToArray())

let snapshotSessionHandlers () : SessionHandlers =
    { Hooks = snapshot () }

let diffSessionHandlers (before: SessionHandlers) : SessionHandlers =
    { Hooks = diff before.Hooks (snapshot ()) }

let private hookIsolationGate = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion)

// Named sessions attach script handlers process-wide for their own turns; excluding all other
// turns while that happens is the only in-process guarantee that they cannot fire elsewhere.
let tryEnterHookIsolation (exclusive: bool) (timeoutMs: int) (disconnectToken: CancellationToken) =
    if timeoutMs = 0 then
        false
    else
        let deadline =
            if timeoutMs > 0 then
                Environment.TickCount64 + int64 timeoutMs
            else
                Int64.MaxValue

        let mutable entered = false
        let mutable waiting = true

        while waiting && not entered do
            if disconnectToken.IsCancellationRequested then
                waiting <- false
            else
                let waitMs =
                    if deadline = Int64.MaxValue then
                        25
                    else
                        let remaining = deadline - Environment.TickCount64
                        if remaining <= 0L then 0 else int (min 25L remaining)

                if waitMs = 0 && deadline <> Int64.MaxValue then
                    waiting <- false
                else
                    let acquired =
                        try
                            if exclusive then
                                hookIsolationGate.TryEnterWriteLock waitMs
                            else
                                hookIsolationGate.TryEnterReadLock waitMs
                        with :? LockRecursionException ->
                            false

                    if acquired then
                        entered <- true
                    elif deadline <> Int64.MaxValue && Environment.TickCount64 >= deadline then
                        waiting <- false

        entered

let exitHookIsolation (exclusive: bool) =
    try
        if exclusive then
            hookIsolationGate.ExitWriteLock()
        else
            hookIsolationGate.ExitReadLock()
    with _ ->
        ()
