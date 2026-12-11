module internal Fsiond.RuntimeGuards

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.Reflection
open System.Runtime.CompilerServices
open System.Runtime.Loader
open System.Threading.Tasks
open FSharp.Compiler.Interactive.Shell
open Fsiond.Ambient

// FSI never removes its process-wide subscriptions when a collectible session is disposed:
// FsiDynamicCompiler adds an AppDomain.ProcessExit handler and the session's DependencyProvider
// adds an AssemblyLoadContext.Default.ResolvingUnmanagedDll handler, both capturing the session.
// The diagnostics AsyncLocal values are also left set on the creating/evaluating thread.
// All three roots must be undone or each one-shot session leaks ~27 MB and its file handles.
let private processExitField =
    typeof<AppDomain>.GetField("ProcessExit", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private defaultLoadContext = AssemblyLoadContext.Default

let private unmanagedDllField =
    typeof<AssemblyLoadContext>.GetField("_resolvingUnmanagedDll", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private unmanagedDllEvent = typeof<AssemblyLoadContext>.GetEvent "ResolvingUnmanagedDll"

let private assemblyResolveField =
    typeof<AssemblyLoadContext>.GetField("AssemblyResolve", BindingFlags.Static ||| BindingFlags.NonPublic)

let private firstChanceField =
    typeof<AppContext>.GetField("FirstChanceException", BindingFlags.Static ||| BindingFlags.NonPublic)

let private unhandledExceptionField =
    typeof<AppContext>.GetField("UnhandledException", BindingFlags.Static ||| BindingFlags.NonPublic)

let private resolvingField =
    typeof<AssemblyLoadContext>.GetField("_resolving", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private unobservedTaskField =
    typeof<TaskScheduler>.GetField("UnobservedTaskException", BindingFlags.Static ||| BindingFlags.NonPublic)

let private checkerField =
    typeof<FsiEvaluationSession>.GetField("checker", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private tcConfigBField =
    typeof<FsiEvaluationSession>.GetField("tcConfigB", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private interactionProcessorField =
    typeof<FsiEvaluationSession>.GetField("fsiInteractionProcessor", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private interactionStateField =
    if isNull interactionProcessorField then
        null
    else
        interactionProcessorField.FieldType.GetField("currState", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private fxClearStaticCaches =
    match typeof<FsiEvaluationSession>.Assembly.GetType("FSharp.Compiler.FxResolver") with
    | null -> null
    | resolverType ->
        resolverType.GetMethod(
            "ClearStaticCaches",
            BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.NonPublic,
            Type.EmptyTypes
        )

let private globalStateGate = obj ()
let private traceListenersGate = obj ()

let private invocationList (handler: Delegate) =
    if isNull handler then [||] else handler.GetInvocationList()

let private snapshotFieldDelegate (field: FieldInfo) (target: obj) : Delegate[] =
    if isNull field then
        [||]
    else
        try
            match field.GetValue target with
            | :? Delegate as d -> invocationList d
            | _ -> [||]
        with _ ->
            [||]

let private removeFieldDelegates (field: FieldInfo) (target: obj) (added: Delegate[]) =
    if not (isNull field) && added.Length > 0 then
        try
            let mutable current = field.GetValue target :?> Delegate

            for h in added do
                current <- Delegate.Remove(current, h)

            field.SetValue(target, current)
        with _ ->
            ()

let private addedHandlers (before: Delegate[]) (after: Delegate[]) =
    after
    |> Array.filter (fun candidate ->
        not (before |> Array.exists (fun existing -> Object.ReferenceEquals(existing, candidate))))

let private processExitSnapshot () : Delegate[] =
    invocationList (processExitField.GetValue AppDomain.CurrentDomain :?> EventHandler)

let private unmanagedDllSnapshot () : Delegate[] =
    invocationList (unmanagedDllField.GetValue defaultLoadContext :?> Func<Assembly, string, nativeint>)

let private assemblyResolveSnapshot () : Delegate[] =
    match assemblyResolveField.GetValue null with
    | null -> [||]
    | handler -> invocationList (handler :?> Delegate)

[<NoComparison; NoEquality>]
type SessionHandlers =
    { ProcessExit: Delegate[]
      UnmanagedDll: Delegate[]
      AssemblyResolve: Delegate[] }

let emptySessionHandlers: SessionHandlers =
    { ProcessExit = [||]
      UnmanagedDll = [||]
      AssemblyResolve = [||] }

let snapshotSessionHandlers () : SessionHandlers =
    { ProcessExit = processExitSnapshot ()
      UnmanagedDll = unmanagedDllSnapshot ()
      AssemblyResolve = assemblyResolveSnapshot () }

let diffSessionHandlers (before: SessionHandlers) : SessionHandlers =
    { ProcessExit = addedHandlers before.ProcessExit (processExitSnapshot ())
      UnmanagedDll = addedHandlers before.UnmanagedDll (unmanagedDllSnapshot ())
      AssemblyResolve = addedHandlers before.AssemblyResolve (assemblyResolveSnapshot ()) }

let removeSessionHandlers (handlers: SessionHandlers) =
    if handlers.ProcessExit.Length > 0 then
        let mutable current = processExitField.GetValue AppDomain.CurrentDomain :?> EventHandler

        for handler in handlers.ProcessExit do
            current <- Delegate.Remove(current, handler) :?> EventHandler

        processExitField.SetValue(AppDomain.CurrentDomain, current)

    for handler in handlers.UnmanagedDll do
        unmanagedDllEvent.RemoveEventHandler(defaultLoadContext, handler)

    if handlers.AssemblyResolve.Length > 0 then
        let mutable current = assemblyResolveField.GetValue null :?> Delegate

        for handler in handlers.AssemblyResolve do
            current <- Delegate.Remove(current, handler)

        assemblyResolveField.SetValue(null, current)

[<NoComparison; NoEquality>]
type GlobalStateSnapshot =
    { FirstChance: Delegate[]
      UnhandledException: Delegate[]
      ProcessExit: Delegate[]
      AssemblyResolve: Delegate[]
      Resolving: Delegate[]
      ResolvingUnmanagedDll: Delegate[]
      UnobservedTask: Delegate[]
      DefaultCulture: CultureInfo
      DefaultUICulture: CultureInfo
      CurrentCulture: CultureInfo
      CurrentUICulture: CultureInfo
      TraceListeners: TraceListener[] }

let captureGlobalState () : GlobalStateSnapshot =
    let listeners =
        lock traceListenersGate (fun () ->
            try
                let arr = Array.zeroCreate<TraceListener> Trace.Listeners.Count
                Trace.Listeners.CopyTo(arr, 0)
                arr
            with _ ->
                [||])

    lock globalStateGate (fun () ->
        { FirstChance = snapshotFieldDelegate firstChanceField null
          UnhandledException = snapshotFieldDelegate unhandledExceptionField null
          ProcessExit = processExitSnapshot ()
          AssemblyResolve = assemblyResolveSnapshot ()
          Resolving = snapshotFieldDelegate resolvingField defaultLoadContext
          ResolvingUnmanagedDll = unmanagedDllSnapshot ()
          UnobservedTask = snapshotFieldDelegate unobservedTaskField null
          DefaultCulture = CultureInfo.DefaultThreadCurrentCulture
          DefaultUICulture = CultureInfo.DefaultThreadCurrentUICulture
          CurrentCulture = CultureInfo.CurrentCulture
          CurrentUICulture = CultureInfo.CurrentUICulture
          TraceListeners = listeners })

let restoreGlobalState (snap: GlobalStateSnapshot) =
    Ambient.ensureInstalled ()

    lock globalStateGate (fun () ->
        removeFieldDelegates
            firstChanceField
            null
            (addedHandlers snap.FirstChance (snapshotFieldDelegate firstChanceField null))

        removeFieldDelegates
            unhandledExceptionField
            null
            (addedHandlers snap.UnhandledException (snapshotFieldDelegate unhandledExceptionField null))

        removeFieldDelegates
            unobservedTaskField
            null
            (addedHandlers snap.UnobservedTask (snapshotFieldDelegate unobservedTaskField null))

        if not (Object.ReferenceEquals(CultureInfo.DefaultThreadCurrentCulture, snap.DefaultCulture)) then
            CultureInfo.DefaultThreadCurrentCulture <- snap.DefaultCulture

        if not (Object.ReferenceEquals(CultureInfo.DefaultThreadCurrentUICulture, snap.DefaultUICulture)) then
            CultureInfo.DefaultThreadCurrentUICulture <- snap.DefaultUICulture
    )

    // Restore thread-local CurrentCulture AFTER DefaultThreadCurrentCulture so clearing a script's
    // default-culture change does not pin an explicit AsyncLocal CurrentCulture on reused runner threads.
    if not (Object.ReferenceEquals(CultureInfo.CurrentCulture, snap.CurrentCulture)) then
        CultureInfo.CurrentCulture <- snap.CurrentCulture

    if not (Object.ReferenceEquals(CultureInfo.CurrentUICulture, snap.CurrentUICulture)) then
        CultureInfo.CurrentUICulture <- snap.CurrentUICulture

    // Keep Trace.Listeners serialized on its own lock so TraceInternal.WriteLine cannot deadlock
    // against session creation or global-event restoration.
    lock traceListenersGate (fun () ->
        try
            let mutable changed = Trace.Listeners.Count <> snap.TraceListeners.Length

            if not changed then
                for i = 0 to snap.TraceListeners.Length - 1 do
                    if not (Object.ReferenceEquals(Trace.Listeners.[i], snap.TraceListeners.[i])) then
                        changed <- true

            if changed then
                Trace.Listeners.Clear()

                for listener in snap.TraceListeners do
                    Trace.Listeners.Add listener |> ignore
        with _ ->
            ())

let tryGetCompilerDirectoryAccessor (session: FsiEvaluationSession) : (string * (string -> unit)) option =
    if isNull tcConfigBField then
        None
    else
        let builder = tcConfigBField.GetValue session

        let property =
            builder
                .GetType()
                .GetProperty("implicitIncludeDir", BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)

        if not (isNull property) && property.CanWrite then
            let current = property.GetValue builder :?> string
            Some(current, fun directory -> property.SetValue(builder, directory))
        else
            None

// FSI commits typecheck-only interaction state exactly as if the interaction had run. A diagnostic
// pass must not leave declarations behind whose values were never produced, so the committed state
// and the #cd directory are pinned and restored around it.
let tryRunTypecheckOnly (session: FsiEvaluationSession) (action: unit -> 'T) : 'T option =
    let builder = if isNull tcConfigBField then null else tcConfigBField.GetValue session

    let processor =
        if isNull interactionProcessorField then
            null
        else
            interactionProcessorField.GetValue session

    let typeCheckOnly =
        if isNull builder then
            null
        else
            builder
                .GetType()
                .GetProperty("typeCheckOnly", BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)

    if isNull typeCheckOnly || not typeCheckOnly.CanWrite || isNull processor || isNull interactionStateField then
        None
    else
        let savedState = interactionStateField.GetValue processor
        let savedDirectory = tryGetCompilerDirectoryAccessor session
        let previous = typeCheckOnly.GetValue builder :?> bool

        try
            typeCheckOnly.SetValue(builder, true)

            try
                Some(action ())
            finally
                typeCheckOnly.SetValue(builder, previous)
        finally
            interactionStateField.SetValue(processor, savedState)

            match savedDirectory with
            | Some (directory, setDirectory) -> setDirectory directory
            | None -> ()

// FCS stores a TcConfigBuilder callback closure that captures the session, and FSI's own
// process-global registrations capture an ExecutionContext whose diagnostics-logger AsyncLocal
// value references that TcConfigBuilder. Sever the closure edge and invalidate caches before disposal.
let detachSession (session: FsiEvaluationSession) =
    try
        match tcConfigBField.GetValue session with
        | null -> ()
        | tcConfigB ->
            for field in tcConfigB.GetType().GetFields(BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic) do
                if field.Name.StartsWith("tryGetMetadataSnapshot", StringComparison.Ordinal) then
                    try
                        field.SetValue(tcConfigB, null)
                    with _ ->
                        ()
    with _ ->
        ()

    try
        match checkerField.GetValue session with
        | null -> ()
        | checker ->
            match checker.GetType().GetMethod("InvalidateAll", Type.EmptyTypes) with
            | null -> ()
            | method -> method.Invoke(checker, [||]) |> ignore
    with _ ->
        ()

    if not (isNull fxClearStaticCaches) then
        try
            fxClearStaticCaches.Invoke(null, [||]) |> ignore
        with _ ->
            ()

let scriptAssemblies () =
    AppDomain.CurrentDomain.GetAssemblies()
    |> Array.filter (fun assembly ->
        let name = assembly.FullName
        not (isNull name) && name.StartsWith("FSI-", StringComparison.Ordinal))

// FSI emits one collectible FSI-ASSEMBLY dynamic assembly per session. Top-level IDisposable
// reference bindings are disposed directly; all non-initonly static fields (including `[<Struct>]`
// records, tuples, and arrays) are reset via null/GetUninitializedObject (never invoking custom
// struct constructors) so nested handles finalize deterministically without touching shared BCL state.
let clearScriptStatics (preludeTypes: HashSet<Type>) (assemblies: Assembly[]) =
    for assembly in assemblies do
        try
            for scriptType in assembly.GetTypes() |> Array.filter (preludeTypes.Contains >> not) do
                for field in scriptType.GetFields(BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.NonPublic) do
                    if
                        not field.IsLiteral
                        && not field.FieldType.IsPrimitive
                        && not field.FieldType.IsEnum
                        && not field.FieldType.IsPointer
                        && field.FieldType <> typeof<string>
                    then
                        if not field.FieldType.IsValueType then
                            try
                                match field.GetValue null with
                                | :? IDisposable as disposable ->
                                    try
                                        disposable.Dispose()
                                    with _ ->
                                        ()
                                | _ -> ()
                            with _ ->
                                ()

                        if not field.IsInitOnly then
                            try
                                let resetValue =
                                    if field.FieldType.IsValueType then
                                        RuntimeHelpers.GetUninitializedObject field.FieldType
                                    else
                                        null

                                field.SetValue(null, resetValue)
                            with _ ->
                                ()
        with _ ->
            ()

let private compilerAsyncLocalClearers: (unit -> unit)[] =
    match typeof<FsiEvaluationSession>.Assembly.GetType "FSharp.Compiler.DiagnosticsLogger" with
    | null -> [||]
    | moduleType ->
        [| "diagnosticsLogger"; "buildPhase" |]
        |> Array.choose (fun name ->
            match moduleType.GetProperty(name, BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.NonPublic) with
            | null -> None
            | property ->
                match property.GetValue null with
                | null -> None
                | local ->
                    let valueProperty = local.GetType().GetProperty "Value"
                    let valueType = local.GetType().GetGenericArguments().[0]
                    let defaultVal = Activator.CreateInstance valueType
                    let setter = valueProperty.GetSetMethod(true)
                    Some(fun () -> setter.Invoke(local, [| defaultVal |]) |> ignore))

let clearCompilerAsyncLocals () =
    for clear in compilerAsyncLocalClearers do
        clear ()
