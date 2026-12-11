module internal Fsiond.GlobalHooks

open System
open System.Collections.Generic
open System.Reflection
open System.Runtime.Loader
open System.Threading
open System.Threading.Tasks

// Process-wide delegate hooks that user code can subscribe to and that a shared reactor must
// clean up by ownership (declaring/target assembly), never by timestamp deltas across concurrent turns.
[<NoComparison; NoEquality>]
type HookSnapshot = { Entries: (string * Delegate[])[] }

[<NoComparison; NoEquality>]
type SessionHandlers = { Hooks: HookSnapshot }

let emptySnapshot: HookSnapshot = { Entries = [||] }

let emptySessionHandlers: SessionHandlers = { Hooks = emptySnapshot }

let private registryGate = obj ()

let private invocationList (handler: Delegate) =
    if isNull handler then [||] else handler.GetInvocationList()

let private readField (field: FieldInfo) (target: obj) : Delegate[] =
    if isNull field then
        [||]
    else
        try
            match field.GetValue target with
            | :? Delegate as chain -> invocationList chain
            | _ -> [||]
        with _ ->
            [||]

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

[<NoComparison; NoEquality>]
type private HookSite =
    { Name: string
      Read: unit -> Delegate[]
      Add: Delegate -> unit
      Remove: Delegate -> unit }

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
            writeField field target (if isNull chain then [||] else chain.GetInvocationList())
    with _ ->
        ()

let private hookSite (name: string) (field: FieldInfo) (fieldTarget: obj) (eventInfo: EventInfo) (eventTarget: obj) =
    let viaEvent (action: EventInfo -> unit) =
        if isNull eventInfo then
            false
        else
            try
                action eventInfo
                true
            with _ ->
                false

    { Name = name
      Read = (fun () -> readField field fieldTarget)
      Add =
        (fun handler ->
            if not (viaEvent (fun event -> event.AddEventHandler(eventTarget, handler))) then
                fieldAdd field fieldTarget handler)
      Remove =
        (fun handler ->
            if not (viaEvent (fun event -> event.RemoveEventHandler(eventTarget, handler))) then
                fieldRemove field fieldTarget handler) }

let private sites: HookSite[] =
    [| hookSite "ProcessExit" processExitField (box appDomain) processExitEvent (box appDomain)
       hookSite "DomainUnload" domainUnloadField (box appDomain) domainUnloadEvent (box appDomain)
       hookSite "UnhandledException" unhandledExceptionField null appDomainUnhandledEvent (box appDomain)
       hookSite "FirstChanceException" firstChanceField null appDomainFirstChanceEvent (box appDomain)
       hookSite "UnobservedTaskException" unobservedTaskField null unobservedTaskEvent null
       hookSite "CancelKeyPress" cancelCallbacksField null cancelKeyPressEvent null
       hookSite "AssemblyLoad" assemblyLoadField null appDomainAssemblyLoadEvent (box appDomain)
       hookSite "TypeResolve" typeResolveField null appDomainTypeResolveEvent (box appDomain)
       hookSite "ResourceResolve" resourceResolveField null appDomainResourceResolveEvent (box appDomain)
       hookSite "AssemblyResolve" assemblyResolveField null appDomainAssemblyResolveEvent (box appDomain)
       hookSite "Resolving" resolvingField (box defaultContext) resolvingEvent (box defaultContext)
       hookSite "ResolvingUnmanagedDll" resolvingUnmanagedDllField (box defaultContext) resolvingUnmanagedDllEvent (box defaultContext)
       hookSite "Unloading" unloadingField (box defaultContext) unloadingEvent (box defaultContext) |]

let snapshot () : HookSnapshot =
    { Entries = sites |> Array.map (fun hookSite -> hookSite.Name, hookSite.Read ()) }

let handlersOf (name: string) (hooks: HookSnapshot) : Delegate[] =
    match hooks.Entries |> Array.tryFind (fun (candidate, _) -> String.Equals(candidate, name, StringComparison.Ordinal)) with
    | Some (_, handlers) -> handlers
    | None -> [||]

let combine (first: HookSnapshot) (second: HookSnapshot) : HookSnapshot =
    { Entries =
        sites
        |> Array.map (fun hookSite ->
            hookSite.Name, Array.append (handlersOf hookSite.Name first) (handlersOf hookSite.Name second)) }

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
    { Entries =
        sites
        |> Array.map (fun hookSite ->
            hookSite.Name, subtract (handlersOf hookSite.Name before) (handlersOf hookSite.Name after)) }

let flatten (hooks: HookSnapshot) : Delegate[] =
    hooks.Entries |> Array.collect snd

let isEmpty (hooks: HookSnapshot) =
    hooks.Entries |> Array.forall (fun (_, handlers) -> handlers.Length = 0)

let remove (hooks: HookSnapshot) =
    lock registryGate (fun () ->
        for hookSite in sites do
            for handler in handlersOf hookSite.Name hooks do
                hookSite.Remove handler)

let add (hooks: HookSnapshot) =
    lock registryGate (fun () ->
        for hookSite in sites do
            for handler in handlersOf hookSite.Name hooks do
                hookSite.Add handler)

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

    { Entries =
        sites
        |> Array.map (fun hookSite -> hookSite.Name, handlersOf hookSite.Name hooks |> Array.filter isOwned) }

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

        { Entries =
            sites
            |> Array.map (fun hookSite ->
                hookSite.Name,
                handlersOf hookSite.Name hooks
                |> Array.filter (ownedByRegisteredSession otherKeys >> not)) })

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

        sites
        |> Array.collect (fun hookSite ->
            let expectedHandlers = handlersOf hookSite.Name expected
            let currentHandlers = handlersOf hookSite.Name current

            Array.append
                (subtract expectedHandlers currentHandlers
                 |> Array.filter (isHostOwned >> not)
                 |> Array.filter (ownedByRegisteredSession ownedKeys >> not)
                 |> Array.map (fun handler -> "added:" + hookSite.Name, handler))
                (subtract currentHandlers expectedHandlers
                 |> Array.map (fun handler -> "missing:" + hookSite.Name, handler))))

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
