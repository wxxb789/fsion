module internal Fsiond.HandleTracker

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open System.Runtime.Loader
open System.Threading
open FSharp.Compiler.Interactive.Shell

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private WinProcessHandleSnapshotHeader =
    val mutable NumberOfHandles: unativeint
    val mutable Reserved: unativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private WinProcessHandleTableEntryInfo =
    val mutable HandleValue: nativeint
    val mutable HandleCount: unativeint
    val mutable PointerCount: unativeint
    val mutable GrantedAccess: uint32
    val mutable ObjectTypeIndex: uint32
    val mutable HandleAttributes: uint32
    val mutable Reserved: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private WinByHandleFileInformation =
    val mutable dwFileAttributes: uint32
    val mutable ftCreationTimeLow: uint32
    val mutable ftCreationTimeHigh: uint32
    val mutable ftLastAccessTimeLow: uint32
    val mutable ftLastAccessTimeHigh: uint32
    val mutable ftLastWriteTimeLow: uint32
    val mutable ftLastWriteTimeHigh: uint32
    val mutable dwVolumeSerialNumber: uint32
    val mutable nFileSizeHigh: uint32
    val mutable nFileSizeLow: uint32
    val mutable nNumberOfLinks: uint32
    val mutable nFileIndexHigh: uint32
    val mutable nFileIndexLow: uint32

[<NoComparison; NoEquality>]
type private WinSnapshot =
    { AllDiskFiles: HashSet<struct (nativeint * uint32 * uint64)>
      HasPreExistingUserFiles: bool }

[<NoComparison; NoEquality>]
type private PosixSnapshot =
    { AllFds: HashSet<string>
      HasPreExistingRegularFiles: bool }

[<Struct; NoComparison; NoEquality>]
type RunHandleBaseline =
    private
        { WinHandles: WinSnapshot voption
          PosixFds: PosixSnapshot voption
          Collections: struct (int * int) voption }

let emptyBaseline: RunHandleBaseline =
    { WinHandles = ValueNone
      PosixFds = ValueNone
      Collections = ValueNone }

[<DllImport("ntdll.dll")>]
extern int private NtQueryInformationProcess(
    nativeint ProcessHandle,
    int ProcessInformationClass,
    nativeint ProcessInformation,
    uint32 ProcessInformationLength,
    uint32& ReturnLength)

[<DllImport("kernel32.dll", SetLastError = true)>]
extern uint32 private GetFileType(nativeint hFile)

[<DllImport("kernel32.dll", SetLastError = true)>]
extern bool private GetFileInformationByHandle(nativeint hFile, WinByHandleFileInformation& lpFileInformation)

[<DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)>]
extern uint32 private GetFileAttributesW(string lpFileName)

[<DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)>]
extern uint32 private GetFinalPathNameByHandleW(nativeint hFile, nativeint lpszFilePath, uint32 cchFilePath, uint32 dwFlags)

[<DllImport("psapi.dll", SetLastError = true)>]
extern bool private EmptyWorkingSet(nativeint hProcess)

let emptyCurrentWorkingSet () =
    if OperatingSystem.IsWindows() then
        try
            EmptyWorkingSet(nativeint -1) |> ignore
        with _ ->
            ()

let private headerSize = Marshal.SizeOf<WinProcessHandleSnapshotHeader>()
let private entrySize = Marshal.SizeOf<WinProcessHandleTableEntryInfo>()

let private tryRegularDiskIdentity (hFile: nativeint) : struct (nativeint * uint32 * uint64) voption =
    if GetFileType hFile <> 1u then
        ValueNone
    else
        let mutable info = Unchecked.defaultof<WinByHandleFileInformation>

        if GetFileInformationByHandle(hFile, &info) then
            if (info.dwFileAttributes &&& 0x10u) <> 0u then
                ValueNone
            else
                let fileIndex = (uint64 info.nFileIndexHigh <<< 32) ||| uint64 info.nFileIndexLow
                ValueSome(struct (hFile, info.dwVolumeSerialNumber, fileIndex))
        else
            // Directory handles opened with FILE_TRAVERSE (e.g. CurrentDirectory) fail
            // GetFileInformationByHandle; check path attributes so directories do not force Gen-2.
            let buf = Marshal.AllocHGlobal 2048

            try
                let len = GetFinalPathNameByHandleW(hFile, buf, 1024u, 0u)

                if len > 0u && len < 1024u then
                    let path = Marshal.PtrToStringUni(buf, int len)
                    let attrs = GetFileAttributesW path

                    if attrs <> 0xFFFFFFFFu && (attrs &&& 0x10u) <> 0u then
                        ValueNone
                    else
                        ValueSome(struct (hFile, 0xFFFFFFFFu, uint64 (path.GetHashCode())))
                else
                    ValueSome(struct (hFile, 0xFFFFFFFFu, 0UL))
            finally
                Marshal.FreeHGlobal buf

let private baselineSync = obj ()
let mutable private baselineHandlesOpt: HashSet<struct (nativeint * uint32 * uint64)> voption = ValueNone
let mutable private builtinSeeded = false
let mutable private assemblyLoadHooked = false
let mutable private baselineEpoch = 0L
let private pendingDefaultAsmCandidates = Dictionary<struct (uint32 * uint64), int64 * HashSet<nativeint>>()

let private posixRuntimeBaseline = HashSet<string>(StringComparer.Ordinal)
let mutable private posixBaselineSeeded = false
let mutable private posixBaselineEpoch = 0L
let private pendingPosixAsmCandidates = Dictionary<string, int64 * HashSet<string>>(StringComparer.Ordinal)

let private listRegularDiskFiles () : ResizeArray<struct (nativeint * uint32 * uint64)> voption =
    let mutable size = 32768u
    let mutable retLen = 0u
    let mutable buf = Marshal.AllocHGlobal(int size)

    try
        let mutable status = NtQueryInformationProcess(-1n, 51, buf, size, &retLen)

        while status = 0xC0000004 do
            Marshal.FreeHGlobal buf
            size <- max (size * 2u) (retLen + 4096u)
            buf <- Marshal.AllocHGlobal(int size)
            status <- NtQueryInformationProcess(-1n, 51, buf, size, &retLen)

        if status <> 0 then
            ValueNone
        else
            let count = int (Marshal.ReadIntPtr(buf, 0))
            let list = ResizeArray<struct (nativeint * uint32 * uint64)>()

            for i = 0 to count - 1 do
                let h = Marshal.ReadIntPtr(buf, headerSize + i * entrySize)

                match tryRegularDiskIdentity h with
                | ValueSome id -> list.Add id
                | ValueNone -> ()

            ValueSome list
    finally
        Marshal.FreeHGlobal buf

let private resolveCanonicalPath (path: string) =
    let full = Path.GetFullPath path

    try
        match File.ResolveLinkTarget(full, true) with
        | null -> full
        | info -> info.FullName
    with _ ->
        full

let pathComparer =
    if OperatingSystem.IsWindows() then
        StringComparer.OrdinalIgnoreCase
    else
        StringComparer.Ordinal

let pathComparison =
    if OperatingSystem.IsWindows() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private runtimeTrustedRoots =
    let roots = HashSet<string>(pathComparer)

    let addDir (dir: string) =
        if not (String.IsNullOrEmpty dir) then
            let full =
                Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + string Path.DirectorySeparatorChar

            roots.Add full |> ignore
            let canonical = resolveCanonicalPath dir

            let canonicalNorm =
                canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + string Path.DirectorySeparatorChar

            roots.Add canonicalNorm |> ignore

    addDir (Path.GetDirectoryName(typeof<obj>.Assembly.Location))
    [| for r in roots -> r |]

let private bundledTrustedAssemblies =
    let appDir =
        let dir = Path.GetDirectoryName(typeof<FsiEvaluationSession>.Assembly.Location)
        if String.IsNullOrEmpty dir then "" else Path.GetFullPath dir

    let names =
        [ "FSharp.DependencyManager.Nuget.dll"
          "FSharp.Compiler.Interactive.Settings.dll"
          "FSharp.Compiler.Service.dll"
          "FSharp.Core.dll"
          "Fsion.Protocol.dll" ]

    let set = HashSet<string>(pathComparer)

    if appDir.Length > 0 then
        for name in names do
            let p = Path.Combine(appDir, name)
            set.Add p |> ignore
            set.Add(resolveCanonicalPath p) |> ignore

    set

let private isTrustedRuntimeAssemblyPath (fullPath: string) =
    (runtimeTrustedRoots |> Array.exists (fun root -> fullPath.StartsWith(root, pathComparison)))
    || bundledTrustedAssemblies.Contains fullPath

let isTrustedRuntimeAssembly (assembly: Assembly) =
    try
        if assembly.IsDynamic then
            false
        else
            let location = assembly.Location
            not (String.IsNullOrEmpty location) && isTrustedRuntimeAssemblyPath (Path.GetFullPath location)
    with _ ->
        false

let private tryDefaultAssemblyLocation (asm: Assembly) =
    if not asm.IsDynamic && Object.ReferenceEquals(AssemblyLoadContext.GetLoadContext asm, AssemblyLoadContext.Default) then
        let loc =
            try
                asm.Location
            with _ ->
                ""

        if String.IsNullOrEmpty loc then
            ValueNone
        else
            let fullLoc = Path.GetFullPath loc
            if isTrustedRuntimeAssemblyPath fullLoc then ValueSome fullLoc else ValueNone
    else
        ValueNone

[<AllowNullLiteral>]
type TaintTurnState() =
    let managedPaths = HashSet<string>(pathComparer)
    let allowedRoots = ResizeArray<string>()

    member val LoadedUntrusted = false with get, set
    member val UntrustedAssembly = "" with get, set

    member _.AllowPath(path: string) =
        if not (String.IsNullOrWhiteSpace path) then
            try
                managedPaths.Add(Path.GetFullPath path) |> ignore
            with _ ->
                ()

    member _.AllowRoot(root: string) =
        if not (String.IsNullOrWhiteSpace root) then
            try
                let full =
                    Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + string Path.DirectorySeparatorChar

                allowedRoots.Add full
            with _ ->
                ()

    member _.IsAllowed(fullPath: string) =
        managedPaths.Contains fullPath
        || allowedRoots |> Seq.exists (fun root -> fullPath.StartsWith(root, pathComparison))

let private taintState = AsyncLocal<TaintTurnState>()

let beginTaintTurn (managedPaths: string seq) (allowedRoots: string seq) : TaintTurnState =
    let state = TaintTurnState()

    for path in managedPaths do
        state.AllowPath path

    for root in allowedRoots do
        state.AllowRoot root

    taintState.Value <- state
    state

let endTaintTurn () =
    taintState.Value <- null

let addManagedPaths (paths: string seq) =
    match taintState.Value with
    | null -> ()
    | state ->
        for path in paths do
            state.AllowPath path

let nugetAssemblyRoots (environment: (string * string)[]) : string list =
    let get key =
        environment
        |> Array.tryFind (fun (name, _) -> String.Equals(name, key, StringComparison.OrdinalIgnoreCase))
        |> Option.bind (fun (_, value) -> if String.IsNullOrWhiteSpace value then None else Some value)

    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    let packages =
        match get "NUGET_PACKAGES" with
        | Some value -> value
        | None ->
            match Environment.GetEnvironmentVariable "NUGET_PACKAGES" with
            | value when not (String.IsNullOrWhiteSpace value) -> value
            | _ -> Path.Combine(home, ".nuget", "packages")

    let fsionCache =
        match get "FSION_CACHE_DIR" with
        | Some value -> Some value
        | None ->
            let local = Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData

            match Environment.GetEnvironmentVariable "XDG_CACHE_HOME" with
            | value when not (String.IsNullOrWhiteSpace value) -> Some(Path.Combine(value, "fsion", "nuget-cache"))
            | _ when OperatingSystem.IsWindows() && not (String.IsNullOrEmpty local) ->
                Some(Path.Combine(local, "fsion", "nuget-cache"))
            | _ when not (String.IsNullOrEmpty home) -> Some(Path.Combine(home, ".cache", "fsion", "nuget-cache"))
            | _ -> None

    [ packages ]
    @ (fsionCache |> Option.toList)
    |> List.filter (fun value -> not (String.IsNullOrWhiteSpace value))

// An assembly loaded into a non-collectible context outlives every script that can reference it,
// so the only safe reactor response is retiring this generation after the run.
let private noteAssemblyLoaded (assembly: Assembly) =
    match taintState.Value with
    | null -> ()
    | state ->
        try
            if not assembly.IsCollectible then
                let location =
                    try
                        assembly.Location
                    with _ ->
                        ""

                let allowed =
                    if String.IsNullOrEmpty location then
                        false
                    else
                        let fullLocation = Path.GetFullPath location
                        isTrustedRuntimeAssembly assembly || state.IsAllowed fullLocation

                if not allowed then
                    let name =
                        try
                            assembly.GetName().Name
                        with _ ->
                            "<unknown>"

                    state.UntrustedAssembly <-
                        name + " @ " + (if String.IsNullOrEmpty location then "<loaded-from-bytes>" else location)

                    state.LoadedUntrusted <- true
        with _ ->
            ()

// Track exact `(HandleValue, dwVolumeSerialNumber, FileIndex)` triples opened by CoreCLR when
// loading trusted runtime/bundled assemblies so user handles on renamed/replaced files are never
// misclassified as runtime handles.
let private recordHandleBaselineForAssembly (asm: Assembly) =
    if OperatingSystem.IsWindows() then
        try
            match tryDefaultAssemblyLocation asm with
            | ValueNone -> ()
            | ValueSome fullLoc ->
                match listRegularDiskFiles () with
                | ValueSome current ->
                    let capChars = 1024u
                    let pathBuf = Marshal.AllocHGlobal(int capChars * 2)

                    try
                        lock baselineSync (fun () ->
                            match baselineHandlesOpt with
                            | ValueSome baseline ->
                                let matched = ResizeArray<struct (nativeint * uint32 * uint64)>()

                                for id in current do
                                    let struct (h, vol, _) = id

                                    if vol <> 0xFFFFFFFFu then
                                        let len = GetFinalPathNameByHandleW(h, pathBuf, capChars, 0u)

                                        if len > 0u && len < capChars then
                                            let raw = Marshal.PtrToStringUni(pathBuf, int len)

                                            let normalized =
                                                if raw.StartsWith(@"\\?\", StringComparison.Ordinal) then
                                                    raw.Substring 4
                                                else
                                                    raw

                                            if String.Equals(normalized, fullLoc, StringComparison.OrdinalIgnoreCase) then
                                                matched.Add id

                                let distinctFiles = HashSet<struct (uint32 * uint64)>()

                                for id in matched do
                                    let struct (_, vol, fileIdx) = id
                                    distinctFiles.Add(struct (vol, fileIdx)) |> ignore

                                if matched.Count = 1 && not (baseline.Contains matched.[0]) then
                                    baseline.Add matched.[0] |> ignore
                                elif matched.Count > 1 && distinctFiles.Count = 1 then
                                    let registeredEpoch = Interlocked.Increment(&baselineEpoch)

                                    for id in matched do
                                        let struct (h, vol, fileIdx) = id
                                        let fileKey = struct (vol, fileIdx)

                                        let set =
                                            match pendingDefaultAsmCandidates.TryGetValue fileKey with
                                            | true, (_, existing) ->
                                                pendingDefaultAsmCandidates.[fileKey] <- (registeredEpoch, existing)
                                                existing
                                            | false, _ ->
                                                let created = HashSet<nativeint>()
                                                pendingDefaultAsmCandidates.[fileKey] <- (registeredEpoch, created)
                                                created

                                        set.Add h |> ignore
                            | ValueNone -> ())
                    finally
                        Marshal.FreeHGlobal pathBuf
                | ValueNone -> ()
        with _ ->
            ()

let private recordPosixBaseline () =
    if not (OperatingSystem.IsWindows()) then
        lock baselineSync (fun () ->
            if not posixBaselineSeeded then
                posixBaselineSeeded <- true

                if Directory.Exists "/proc/self/fd" then
                    try
                        for entry in Directory.GetFileSystemEntries "/proc/self/fd" do
                            let name = Path.GetFileName entry

                            try
                                match File.ResolveLinkTarget(entry, false) with
                                | null -> ()
                                | info ->
                                    let target = info.FullName

                                    if
                                        name <> "0"
                                        && name <> "1"
                                        && name <> "2"
                                        && target.StartsWith("/", StringComparison.Ordinal)
                                    then
                                        posixRuntimeBaseline.Add(name + "\t" + target) |> ignore
                            with _ ->
                                ()
                    with _ ->
                        ())

let private recordPosixHandleForAssembly (asm: Assembly) =
    if OperatingSystem.IsLinux() then
        try
            match tryDefaultAssemblyLocation asm with
            | ValueSome fullLoc when Directory.Exists "/proc/self/fd" ->
                let canonicalLoc = resolveCanonicalPath fullLoc
                let matched = ResizeArray<string>()

                for entry in Directory.GetFileSystemEntries "/proc/self/fd" do
                    let name = Path.GetFileName entry

                    try
                        match File.ResolveLinkTarget(entry, false) with
                        | null -> ()
                        | info ->
                            if
                                String.Equals(info.FullName, fullLoc, StringComparison.Ordinal)
                                || String.Equals(info.FullName, canonicalLoc, StringComparison.Ordinal)
                            then
                                matched.Add(name + "\t" + info.FullName)
                    with _ ->
                        ()

                lock baselineSync (fun () ->
                    if matched.Count = 1 then
                        posixRuntimeBaseline.Add matched.[0] |> ignore
                    elif matched.Count > 1 then
                        let registeredEpoch = Interlocked.Increment(&posixBaselineEpoch)

                        let targetKey =
                            let idx = matched.[0].IndexOf('\t')
                            if idx >= 0 then matched.[0].Substring(idx + 1) else canonicalLoc

                        match pendingPosixAsmCandidates.TryGetValue targetKey with
                        | true, (_, existing) ->
                            for key in matched do
                                existing.Add key |> ignore

                            pendingPosixAsmCandidates.[targetKey] <- (registeredEpoch, existing)
                        | false, _ ->
                            let created = HashSet<string>(matched, StringComparer.Ordinal)
                            pendingPosixAsmCandidates.[targetKey] <- (registeredEpoch, created)
                    else
                        let registeredEpoch = Interlocked.Increment(&posixBaselineEpoch)

                        if not (pendingPosixAsmCandidates.ContainsKey canonicalLoc) then
                            pendingPosixAsmCandidates.[canonicalLoc] <-
                                (registeredEpoch, HashSet<string>(StringComparer.Ordinal)))
            | _ -> ()
        with _ ->
            ()

let initializeBaseline () =
    lock baselineSync (fun () ->
        if not assemblyLoadHooked then
            assemblyLoadHooked <- true

            AppDomain.CurrentDomain.AssemblyLoad.Add(fun args ->
                noteAssemblyLoaded args.LoadedAssembly

                if OperatingSystem.IsWindows() then
                    recordHandleBaselineForAssembly args.LoadedAssembly
                elif OperatingSystem.IsLinux() then
                    recordPosixHandleForAssembly args.LoadedAssembly))

    if OperatingSystem.IsWindows() then
        lock baselineSync (fun () ->
            match listRegularDiskFiles () with
            | ValueSome list ->
                let hs = HashSet<struct (nativeint * uint32 * uint64)>()

                for id in list do
                    let struct (_, vol, _) = id

                    if vol <> 0xFFFFFFFFu then
                        hs.Add id |> ignore

                baselineHandlesOpt <- ValueSome hs
            | ValueNone -> ())

let recordBuiltinWarmBaseline () =
    if OperatingSystem.IsWindows() then
        lock baselineSync (fun () ->
            if not builtinSeeded then
                builtinSeeded <- true

                match listRegularDiskFiles () with
                | ValueSome list ->
                    let hs =
                        match baselineHandlesOpt with
                        | ValueSome existing -> existing
                        | ValueNone -> HashSet<struct (nativeint * uint32 * uint64)>()

                    for id in list do
                        let struct (_, vol, _) = id

                        if vol <> 0xFFFFFFFFu then
                            hs.Add id |> ignore

                    baselineHandlesOpt <- ValueSome hs
                | ValueNone -> ())
    else
        recordPosixBaseline ()

let private winSnapshot () : WinSnapshot voption =
    if not (OperatingSystem.IsWindows()) then
        ValueNone
    else
        let snapshotEpoch = Volatile.Read(&baselineEpoch)

        match listRegularDiskFiles () with
        | ValueNone -> ValueNone
        | ValueSome current ->
            lock baselineSync (fun () ->
                match baselineHandlesOpt with
                | ValueNone -> ValueNone
                | ValueSome baseline ->
                    if pendingDefaultAsmCandidates.Count > 0 then
                        let countsByFile =
                            Dictionary<struct (uint32 * uint64), ResizeArray<struct (nativeint * uint32 * uint64)>>()

                        for id in current do
                            let struct (_, vol, fileIdx) = id
                            let fileKey = struct (vol, fileIdx)

                            if pendingDefaultAsmCandidates.ContainsKey fileKey then
                                let list =
                                    match countsByFile.TryGetValue fileKey with
                                    | true, existing -> existing
                                    | false, _ ->
                                        let created = ResizeArray()
                                        countsByFile.[fileKey] <- created
                                        created

                                list.Add id

                        let resolved = ResizeArray<struct (uint32 * uint64)>()

                        for KeyValue(fileKey, (registeredEpoch, candidateHandles)) in pendingDefaultAsmCandidates do
                            // Only promote using a handle snapshot captured AFTER registration so a
                            // pre-registration snapshot cannot promote a user handle before CoreCLR opens its PE handle.
                            if snapshotEpoch >= registeredEpoch then
                                match countsByFile.TryGetValue fileKey with
                                | true, live when live.Count = 1 ->
                                    let struct (h, _, _) as soleId = live.[0]

                                    if candidateHandles.Contains h then
                                        baseline.Add soleId |> ignore
                                        resolved.Add fileKey
                                | _ -> ()

                        for key in resolved do
                            pendingDefaultAsmCandidates.Remove key |> ignore

                    let hs = HashSet<struct (nativeint * uint32 * uint64)>()
                    let seenFiles = HashSet<struct (uint32 * uint64)>()
                    let mutable hasUserFiles = false

                    for id in current do
                        hs.Add id |> ignore
                        let struct (_, vol, fileIdx) = id
                        let fileKey = struct (vol, fileIdx)
                        let duplicateFile = not (seenFiles.Add fileKey)

                        if vol = 0xFFFFFFFFu || duplicateFile || not (baseline.Contains id) then
                            hasUserFiles <- true

                    ValueSome
                        { AllDiskFiles = hs
                          HasPreExistingUserFiles = hasUserFiles })

let private posixFdSnapshot () : PosixSnapshot voption =
    if OperatingSystem.IsWindows() then
        ValueNone
    else
        try
            let dir =
                if Directory.Exists "/proc/self/fd" then
                    Some("/proc/self/fd", true)
                elif Directory.Exists "/dev/fd" then
                    Some("/dev/fd", false)
                else
                    None

            match dir with
            | None -> ValueNone
            | Some (d, isProcFd) ->
                let snapshotEpoch = Volatile.Read(&posixBaselineEpoch)
                let entries = ResizeArray<struct (string * string * bool * bool)>()
                let liveByTarget = Dictionary<string, ResizeArray<string>>(StringComparer.Ordinal)

                for entry in Directory.GetFileSystemEntries d do
                    let name = Path.GetFileName entry
                    let mutable target = ""
                    let mutable resolved = false
                    let mutable vanished = false

                    try
                        match File.ResolveLinkTarget(entry, false) with
                        | null -> ()
                        | info ->
                            target <- info.FullName
                            resolved <- true

                            if
                                isProcFd
                                && name <> "0"
                                && name <> "1"
                                && name <> "2"
                                && target.StartsWith("/", StringComparison.Ordinal)
                            then
                                let list =
                                    match liveByTarget.TryGetValue target with
                                    | true, existing -> existing
                                    | false, _ ->
                                        let created = ResizeArray<string>()
                                        liveByTarget.[target] <- created
                                        created

                                list.Add(name + "\t" + target)
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException ->
                        // On Linux `/proc/self/fd`, enumeration includes its own directory FD which
                        // is already closed (`ENOENT`) by the time `ResolveLinkTarget` inspects it.
                        vanished <- true
                    | _ -> ()

                    entries.Add(struct (name, target, resolved, vanished))

                if isProcFd then
                    lock baselineSync (fun () ->
                        if pendingPosixAsmCandidates.Count > 0 then
                            let resolvedTargets = ResizeArray<string>()

                            for KeyValue(targetPath, (registeredEpoch, candidateKeys)) in pendingPosixAsmCandidates do
                                if snapshotEpoch >= registeredEpoch then
                                    match liveByTarget.TryGetValue targetPath with
                                    | true, live when live.Count > 0 && live.Count <= 2 ->
                                        if candidateKeys.Count = 0 || (live |> Seq.forall candidateKeys.Contains) then
                                            for k in live do
                                                posixRuntimeBaseline.Add k |> ignore

                                            resolvedTargets.Add targetPath
                                    | _ -> ()

                            for t in resolvedTargets do
                                pendingPosixAsmCandidates.Remove t |> ignore)

                let hs = HashSet<string>(StringComparer.Ordinal)
                let mutable hasReg = false

                for struct (name, target, resolved, vanished) in entries do
                    if
                        resolved
                        && name <> "0"
                        && name <> "1"
                        && name <> "2"
                        && target.StartsWith("/", StringComparison.Ordinal)
                    then
                        if File.Exists target && not (Directory.Exists target) then
                            let key = name + "\t" + target

                            let isBaseline =
                                isProcFd
                                && lock baselineSync (fun () ->
                                    posixRuntimeBaseline.Contains key
                                    || (isTrustedRuntimeAssemblyPath target
                                        && match liveByTarget.TryGetValue target with
                                           | true, live -> live.Count <= 2
                                           | _ -> false))

                            if not isBaseline then
                                hasReg <- true

                    // On non-`/proc/self/fd` (e.g. macOS `/dev/fd`), an unresolved live non-stdio fd > 2
                    // cannot be proven non-regular; conservatively treat it as a possible regular file.
                    if not resolved && not vanished && (not isProcFd) && name <> "0" && name <> "1" && name <> "2" then
                        hasReg <- true

                    if not vanished then
                        hs.Add(name + "\t" + target) |> ignore

                ValueSome
                    { AllFds = hs
                      HasPreExistingRegularFiles = hasReg }
        with _ ->
            ValueNone

let private hasNewHandle (baseline: RunHandleBaseline) : bool =
    if OperatingSystem.IsWindows() then
        match baseline.WinHandles with
        | ValueNone -> true
        | ValueSome before when before.HasPreExistingUserFiles -> true
        | ValueSome before ->
            match listRegularDiskFiles () with
            | ValueNone -> true
            | ValueSome after ->
                let mutable found = false

                for id in after do
                    if not found && not (before.AllDiskFiles.Contains id) then
                        found <- true

                found
    else
        match baseline.PosixFds with
        | ValueNone -> true
        | ValueSome before when before.HasPreExistingRegularFiles -> true
        | ValueSome before ->
            match posixFdSnapshot () with
            | ValueNone -> true
            | ValueSome after ->
                let mutable found = false

                for fd in after.AllFds do
                    if not found && not (before.AllFds.Contains fd) then
                        found <- true

                found

let captureBeforeRun () : RunHandleBaseline =
    { WinHandles = winSnapshot ()
      PosixFds = posixFdSnapshot ()
      Collections = ValueSome(struct (GC.CollectionCount 0, GC.CollectionCount 1)) }

let sweepFinalizers () =
    GC.Collect(2, GCCollectionMode.Forced, true, false)
    GC.WaitForPendingFinalizers()
    GC.Collect(2, GCCollectionMode.Forced, true, false)

let sweepTransientFinalizers (baseline: RunHandleBaseline) =
    if not (hasNewHandle baseline) then
        ()
    else
        let collect generation = GC.Collect(generation, GCCollectionMode.Forced, true, false)
        let mutable collectedGen2 = false

        match baseline.Collections with
        | ValueSome(struct (gen0, gen1)) when GC.CollectionCount 1 = gen1 ->
            let collectGen1 () =
                collect 1

                if GC.CollectionCount 1 <> gen1 + 1 then
                    collect 2
                    collectedGen2 <- true

            if GC.CollectionCount 0 = gen0 then
                collect 0

                if GC.CollectionCount 0 <> gen0 + 1 then
                    collectGen1 ()
            else
                collectGen1 ()
        | _ ->
            collect 2
            collectedGen2 <- true

        GC.WaitForPendingFinalizers()

        if not collectedGen2 && hasNewHandle baseline then
            collect 2
            GC.WaitForPendingFinalizers()
