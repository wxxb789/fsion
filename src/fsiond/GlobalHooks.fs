module internal Fsiond.GlobalHooks

open System
open System.Collections.Generic
open System.Reflection
open System.Runtime.Loader
open System.Threading
open System.Threading.Tasks

// Process-wide delegate hooks that user code can subscribe to and that a shared reactor must
// clean up by ownership (declaring assembly), never by timestamp deltas across concurrent turns.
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

[<NoComparison; NoEquality>]
type private HookSite =
    { Name: string
      Read: unit -> Delegate[]
      Write: Delegate[] -> unit }

let private site (name: string) (field: FieldInfo) (target: obj) =
    { Name = name
      Read = (fun () -> readField field target)
      Write = (fun handlers -> writeField field target handlers) }

let private sites: HookSite[] =
    [| site "ProcessExit" processExitField (box appDomain)
       site "DomainUnload" domainUnloadField (box appDomain)
       site "UnhandledException" unhandledExceptionField null
       site "FirstChanceException" firstChanceField null
       site "UnobservedTaskException" unobservedTaskField null
       site "CancelKeyPress" cancelCallbacksField null
       site "AssemblyLoad" assemblyLoadField null
       site "TypeResolve" typeResolveField null
       site "ResourceResolve" resourceResolveField null
       site "AssemblyResolve" assemblyResolveField null
       site "Resolving" resolvingField (box defaultContext)
       site "ResolvingUnmanagedDll" resolvingUnmanagedDllField (box defaultContext)
       site "Unloading" unloadingField (box defaultContext) |]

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

let diff (before: HookSnapshot) (after: HookSnapshot) : HookSnapshot =
    { Entries =
        sites
        |> Array.map (fun hookSite ->
            let previous = handlersOf hookSite.Name before
            let current = handlersOf hookSite.Name after
            hookSite.Name, current |> Array.filter (contains previous >> not)) }

let flatten (hooks: HookSnapshot) : Delegate[] =
    hooks.Entries |> Array.collect snd

let remove (hooks: HookSnapshot) =
    lock registryGate (fun () ->
        for hookSite in sites do
            let removed = handlersOf hookSite.Name hooks

            if removed.Length > 0 then
                let current = hookSite.Read()

                if current.Length > 0 then
                    let mutable chain: Delegate = null

                    for handler in current do
                        chain <- Delegate.Combine(chain, handler)

                    for handler in removed do
                        chain <- Delegate.Remove(chain, handler)

                    hookSite.Write(if isNull chain then [||] else chain.GetInvocationList()))

let add (hooks: HookSnapshot) =
    lock registryGate (fun () ->
        for hookSite in sites do
            let added = handlersOf hookSite.Name hooks

            if added.Length > 0 then
                let mutable chain: Delegate = null

                for handler in hookSite.Read() do
                    chain <- Delegate.Combine(chain, handler)

                for handler in added do
                    chain <- Delegate.Combine(chain, handler)

                hookSite.Write(if isNull chain then [||] else chain.GetInvocationList()))

let declaringAssembly (handler: Delegate) : Assembly option =
    try
        let methodInfo = handler.Method

        if not (isNull methodInfo) then
            if not (isNull methodInfo.DeclaringType) then
                Some methodInfo.DeclaringType.Assembly
            else
                let moduleInfo = methodInfo.Module
                if isNull moduleInfo then None else Some moduleInfo.Assembly
        else
            match handler.Target with
            | null -> None
            | target -> Some(target.GetType().Assembly)
    with _ ->
        None

// FSI's DynamicAssemblies entries are AssemblyBuilder wrappers: the runtime assembly behind a
// delegate's DeclaringType is a distinct object with the same name and MVID, so identity is the
// module version id, never the reference.
let private assemblyKey (assembly: Assembly) =
    try
        Some(assembly.GetName().Name, assembly.ManifestModule.ModuleVersionId)
    with _ ->
        None

let ownedSubset (assemblies: Assembly[]) (exempt: Delegate[]) (hooks: HookSnapshot) : HookSnapshot =
    let ownedKeys = assemblies |> Array.choose assemblyKey

    let isOwned (handler: Delegate) =
        match declaringAssembly handler with
        | None -> false
        | Some assembly ->
            assembly.IsCollectible
            && (match assemblyKey assembly with
                | Some key -> ownedKeys |> Array.exists (fun owned -> owned = key)
                | None -> false)
            && not (contains exempt handler)

    { Entries =
        sites
        |> Array.map (fun hookSite -> hookSite.Name, handlersOf hookSite.Name hooks |> Array.filter isOwned) }

let private registered = ResizeArray<int * HookSnapshot>()
let mutable private nextRegistration = 0
let private activeCreations = ref 0

let beginSessionCreation () =
    Interlocked.Increment(&activeCreations.contents) |> ignore

let endSessionCreation () =
    Interlocked.Decrement(&activeCreations.contents) |> ignore

let registerSessionHandlers (handlers: SessionHandlers) : int =
    lock registryGate (fun () ->
        nextRegistration <- nextRegistration + 1
        registered.Add(nextRegistration, handlers.Hooks)
        nextRegistration)

// Detach and unregister under the same lock a drift check takes, so a concurrent turn can never
// observe a live session's delegates as either foreign or unexpectedly missing.
let retireSessionHandlers (registration: int) (handlers: SessionHandlers) =
    lock registryGate (fun () ->
        remove handlers.Hooks

        if registration > 0 then
            match registered |> Seq.tryFindIndex (fun (candidate, _) -> candidate = registration) with
            | Some index -> registered.RemoveAt index
            | None -> ())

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

        for _, hooks in registered do
            expected <- combine expected hooks

        let current = snapshot ()

        // A concurrent cold/warm session creation registers its own FCS delegates before the
        // registry entry exists; only collectible leftovers are actionable while it is in flight.
        let creationInProgress = Volatile.Read(&activeCreations.contents) > 0

        let isCollectible (handler: Delegate) =
            match declaringAssembly handler with
            | Some assembly -> assembly.IsCollectible
            | None -> false

        // Compiler/DependencyManager singletons legitimately register process-wide handlers on
        // first use, outside any session creation; only non-host registrations are contamination.
        let isHostOwned (handler: Delegate) =
            match declaringAssembly handler with
            | Some assembly -> not assembly.IsCollectible && HandleTracker.isTrustedRuntimeAssembly assembly
            | None -> false

        sites
        |> Array.collect (fun hookSite ->
            let expectedHandlers = handlersOf hookSite.Name expected
            let currentHandlers = handlersOf hookSite.Name current

            Array.append
                (currentHandlers
                 |> Array.filter (contains expectedHandlers >> not)
                 |> Array.filter (isHostOwned >> not)
                 |> Array.filter (fun handler -> not creationInProgress || isCollectible handler)
                 |> Array.map (fun handler -> "added:" + hookSite.Name, handler))
                (expectedHandlers
                 |> Array.filter (contains currentHandlers >> not)
                 |> Array.map (fun handler -> "missing:" + hookSite.Name, handler))))

let snapshotSessionHandlers () : SessionHandlers =
    { Hooks = snapshot () }

let diffSessionHandlers (before: SessionHandlers) : SessionHandlers =
    { Hooks = diff before.Hooks (snapshot ()) }
