module internal Fsiond.RuntimeGuards

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.Reflection
open System.Runtime.CompilerServices
open FSharp.Compiler.Interactive.Shell
open Fsiond.Ambient
open Fsiond.GlobalHooks

// FSI leaves process-wide subscriptions and compiler AsyncLocal values set after a collectible
// session is disposed; WarmSession handlers record them for removal at session retirement.
let private checkerField =
    typeof<FsiEvaluationSession>.GetField("checker", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private tcConfigBField =
    typeof<FsiEvaluationSession>.GetField("tcConfigB", BindingFlags.Instance ||| BindingFlags.NonPublic)

let private conditionalDefinesProperty =
    if isNull tcConfigBField then
        null
    else
        tcConfigBField.FieldType.GetProperty(
            "conditionalDefines",
            BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic
        )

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

[<NoComparison; NoEquality>]
type GlobalStateSnapshot =
    { Hooks: HookSnapshot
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
        { Hooks = GlobalHooks.snapshot ()
          DefaultCulture = CultureInfo.DefaultThreadCurrentCulture
          DefaultUICulture = CultureInfo.DefaultThreadCurrentUICulture
          CurrentCulture = CultureInfo.CurrentCulture
          CurrentUICulture = CultureInfo.CurrentUICulture
          TraceListeners = listeners })

// Process-wide delegates are owned per session in GlobalHooks; this restores only the
// thread/process formatting and trace state that scripts can mutate but never own.
let restoreGlobalState (snap: GlobalStateSnapshot) =
    Ambient.ensureInstalled ()

    lock globalStateGate (fun () ->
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
    // against session creation or trace restoration.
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

// `-d:`/`--define:` defines live in the session's TcConfigBuilder. A warm pooled session is
// shared across runs, so the previous list is restored after the run and never leaks.
let withConditionalDefines (session: FsiEvaluationSession) (defines: string[]) (action: unit -> 'T) : 'T =
    if defines.Length = 0 then
        action ()
    elif isNull conditionalDefinesProperty || not conditionalDefinesProperty.CanWrite || isNull tcConfigBField then
        failwith "conditional compilation defines are unavailable in this runtime"
    else
        let builder = tcConfigBField.GetValue session
        let previous = conditionalDefinesProperty.GetValue builder
        let current = previous :?> string list
        let extra = defines |> Array.filter (fun define -> not (List.contains define current))

        if extra.Length = 0 then
            action ()
        else
            try
                conditionalDefinesProperty.SetValue(builder, box (current @ List.ofArray extra))
                action ()
            finally
                conditionalDefinesProperty.SetValue(builder, previous)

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

// Every private FCS handle this module depends on, resolved once at startup. A missing or
// unwritable handle would silently degrade --json diagnostics or --check to None/[]; fail closed
// with the exact handle names instead so an FCS upgrade is caught at boot and in tests.
let reflectionCanaryFailures () : string list =
    let failures = ResizeArray<string>()

    let require name condition =
        if not condition then failures.Add name

    let propertyOn (targetType: Type) (name: string) =
        if isNull targetType then
            null
        else
            targetType.GetProperty(name, BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)

    require "FsiEvaluationSession.checker" (not (isNull checkerField))
    require "FsiEvaluationSession.tcConfigB" (not (isNull tcConfigBField))
    require "FsiEvaluationSession.fsiInteractionProcessor" (not (isNull interactionProcessorField))

    require
        "TcConfigBuilder.conditionalDefines"
        (not (isNull conditionalDefinesProperty)
         && conditionalDefinesProperty.CanRead
         && conditionalDefinesProperty.CanWrite
         && conditionalDefinesProperty.PropertyType = typeof<string list>)

    require
        "FsiInteractionProcessor.currState"
        (not (isNull interactionStateField) && interactionStateField.FieldType.IsClass)

    require "FxResolver.ClearStaticCaches" (not (isNull fxClearStaticCaches) && fxClearStaticCaches.IsStatic)

    let builderType = if isNull tcConfigBField then null else tcConfigBField.FieldType
    let metadataSnapshotFields =
        if isNull builderType then
            [||]
        else
            builderType.GetFields(BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)
            |> Array.filter (fun field -> field.Name.StartsWith("tryGetMetadataSnapshot", StringComparison.Ordinal))

    require
        "TcConfigBuilder.typeCheckOnly"
        (let property = propertyOn builderType "typeCheckOnly"
         not (isNull property) && property.CanWrite && property.PropertyType = typeof<bool>)

    require
        "TcConfigBuilder.implicitIncludeDir"
        (let property = propertyOn builderType "implicitIncludeDir"
         not (isNull property) && property.CanWrite && property.PropertyType = typeof<string>)

    require
        "TcConfigBuilder.tryGetMetadataSnapshot*"
        (metadataSnapshotFields.Length > 0
         && (metadataSnapshotFields
             |> Array.forall (fun field -> not field.IsInitOnly && field.FieldType.IsClass)))

    require
        "FSharpChecker.InvalidateAll"
        (let checkerType = if isNull checkerField then null else checkerField.FieldType
         not (isNull checkerType) && not (isNull (checkerType.GetMethod("InvalidateAll", Type.EmptyTypes))))

    require
        "DiagnosticsLogger AsyncLocal clearers"
        (compilerAsyncLocalClearers.Length = 2)

    List.ofSeq failures

let assertReflectionCanary () =
    match reflectionCanaryFailures () with
    | [] -> ()
    | failures -> failwith ("FCS reflection canary failed: " + String.Join(", ", failures))
