module Fsion.Ipc

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

type Endpoint = { Name: string }

let isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)

let sanitizeName (name: string) =
    // ASCII-only byte-aligned sanitization matching the standalone Zig client (common.sanitizeChar)
    // so non-ASCII endpoint names (e.g. `--pipe café`) map to the exact same socket filename and hash.
    let bytes = Encoding.UTF8.GetBytes name
    let mapped = Array.zeroCreate<char> bytes.Length
    for i in 0 .. bytes.Length - 1 do
        let b = bytes.[i]
        let isAsciiSafe =
            (b >= byte 'a' && b <= byte 'z')
            || (b >= byte 'A' && b <= byte 'Z')
            || (b >= byte '0' && b <= byte '9')
            || b = byte '-'
            || b = byte '_'
            || b = byte '.'
        mapped.[i] <- if isAsciiSafe then char b else '_'
    new String(mapped)

module private WindowsIdentitySid =
    [<DllImport("ntdll.dll", ExactSpelling = true)>]
    extern int NtOpenProcessToken(nativeint processHandle, uint32 desiredAccess, nativeint& tokenHandle)

    [<DllImport("ntdll.dll", ExactSpelling = true)>]
    extern int NtQueryInformationToken(nativeint tokenHandle, uint32 tokenInfoClass, nativeint tokenInfo, uint32 tokenInfoLength, uint32& returnLength)

    [<DllImport("kernel32.dll", ExactSpelling = true)>]
    extern bool CloseHandle(nativeint handle)

    // Formats a binary Windows SID (Revision, SubAuthorityCount, 6-byte big-endian Authority, N * uint32 SubAuthorities)
    // as "S-<rev>-<auth>-<sub0>-...". Purely uses ntdll/kernel32 so WindowsIdentity / advapi32 is never needed.
    let currentTokenOwnerSid () : string option =
        let mutable token = 0n
        if NtOpenProcessToken(-1n, 0x0008u, &token) < 0 || token = 0n then
            None
        else
            try
                let mutable needed = 0u
                let mutable len = 256u
                let mutable buf = Marshal.AllocHGlobal(int len)
                try
                    let mutable st = NtQueryInformationToken(token, 4u, buf, len, &needed)
                    if st = int 0xC0000023u && needed > len && needed <= 65536u then
                        Marshal.FreeHGlobal(buf)
                        len <- needed
                        buf <- Marshal.AllocHGlobal(int len)
                        st <- NtQueryInformationToken(token, 4u, buf, len, &needed)
                    if st < 0 || needed < uint32 IntPtr.Size then
                        None
                    else
                        let sidPtr = Marshal.ReadIntPtr(buf, 0)
                        if sidPtr = 0n then
                            None
                        else
                            let rev = Marshal.ReadByte(sidPtr, 0)
                            let subCount = int (Marshal.ReadByte(sidPtr, 1))
                            let mutable auth = 0UL
                            for i in 0 .. 5 do
                                auth <- (auth <<< 8) ||| uint64 (Marshal.ReadByte(sidPtr, 2 + i))
                            let sb = StringBuilder(64)
                            sb.Append('S').Append('-').Append(rev).Append('-').Append(auth) |> ignore
                            for i in 0 .. subCount - 1 do
                                let sub = uint32 (Marshal.ReadInt32(sidPtr, 8 + i * 4))
                                sb.Append('-').Append(sub) |> ignore
                            Some(sb.ToString())
                finally
                    Marshal.FreeHGlobal(buf)
            finally
                CloseHandle(token) |> ignore

module private PosixSecurity =
    [<DllImport("libc", EntryPoint = "chmod", SetLastError = true)>]
    extern int chmod(string pathname, uint32 mode)

    [<DllImport("libc", EntryPoint = "geteuid", SetLastError = false)>]
    extern uint32 geteuid()

    [<DllImport("libc", EntryPoint = "flock", SetLastError = true)>]
    extern int flock(int fd, int operation)

    [<DllImport("libc", EntryPoint = "setsid", SetLastError = true)>]
    extern int setsid()

    [<DllImport("libc", EntryPoint = "statx", SetLastError = true)>]
    extern int statx(int dirfd, string pathname, int flags, uint32 mask, nativeint buffer)

    [<DllImport("libc", EntryPoint = "lstat", SetLastError = true)>]
    extern int lstat(string pathname, nativeint buffer)

    [<DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)>]
    extern int lstatInode64(string pathname, nativeint buffer)

    let [<Literal>] LOCK_EX = 2
    let [<Literal>] LOCK_NB = 4
    let [<Literal>] AT_FDCWD = -100
    let [<Literal>] AT_SYMLINK_NOFOLLOW = 0x100
    let [<Literal>] STATX_BASIC_STATS = 0x7ffu
    let [<Literal>] STATX_UID = 0x8u

    let [<Literal>] S_IFMT = 0o170000us
    let [<Literal>] S_IFDIR = 0o040000us

    let private readU16 (buffer: nativeint) (offset: int) =
        uint16 (Marshal.ReadInt32(buffer, offset) &&& 0xFFFF)

    let private requireDirectoryMode (buffer: nativeint) (modeOffset: int) (path: string) =
        if (readU16 buffer modeOffset &&& S_IFMT) <> S_IFDIR then
            raise (UnauthorizedAccessException("POSIX runtime directory is not a real directory: " + path))

    // Linux struct statx has a stable kernel ABI (mode at 28, uid at 20). macOS 64-bit-inode
    // struct stat has mode at 4 and uid at 16; the legacy 32-bit-inode layout used by unversioned
    // lstat on x86_64 has uid at 12. Everything is nofollow so /tmp symlink races fail closed.
    let verifyOwner (path: string) =
        let buffer = Marshal.AllocHGlobal 256

        try
            let euid = geteuid ()

            let verify64 (statCall: nativeint -> int) (uidOffset: int) =
                if statCall buffer <> 0 then
                    raise (UnauthorizedAccessException("failed to stat POSIX runtime directory: " + path))

                requireDirectoryMode buffer 4 path

                if uint32 (Marshal.ReadInt32(buffer, uidOffset)) <> euid then
                    raise (UnauthorizedAccessException("POSIX runtime directory is owned by another user: " + path))

            try
                if OperatingSystem.IsLinux() then
                    if statx(AT_FDCWD, path, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS, buffer) <> 0 then
                        raise (UnauthorizedAccessException("failed to stat POSIX runtime directory: " + path))

                    let mask = uint32 (Marshal.ReadInt32(buffer, 0))

                    if (mask &&& STATX_UID) = 0u then
                        raise (UnauthorizedAccessException("POSIX runtime directory uid is not reported: " + path))

                    requireDirectoryMode buffer 28 path

                    if uint32 (Marshal.ReadInt32(buffer, 20)) <> euid then
                        raise (UnauthorizedAccessException("POSIX runtime directory is owned by another user: " + path))
                elif OperatingSystem.IsMacOS() then
                    if RuntimeInformation.ProcessArchitecture = Architecture.X64 then
                        try
                            verify64 (fun target -> lstatInode64(path, target)) 16
                        with :? EntryPointNotFoundException ->
                            if lstat(path, buffer) <> 0 then
                                raise (UnauthorizedAccessException("failed to stat POSIX runtime directory: " + path))

                            requireDirectoryMode buffer 4 path

                            if uint32 (Marshal.ReadInt32(buffer, 12)) <> euid then
                                raise (
                                    UnauthorizedAccessException(
                                        "POSIX runtime directory is owned by another user: " + path
                                    )
                                )
                    else
                        verify64 (fun target -> lstat(path, target)) 16
            with :? EntryPointNotFoundException ->
                raise (UnauthorizedAccessException("cannot verify POSIX runtime directory ownership: " + path))
        finally
            Marshal.FreeHGlobal buffer

let private defaultUserIdentity () =
    if isWindows then
        match WindowsIdentitySid.currentTokenOwnerSid () with
        | Some sid -> sid
        | None -> sanitizeName Environment.UserName
    else
        try
            "u" + string (PosixSecurity.geteuid ())
        with _ ->
            sanitizeName Environment.UserName

let defaultEndpointName () =
    "fsion-" + defaultUserIdentity () + "-" + sanitizeName Fsion.Protocol.buildFingerprint

let validateEndpointName (name: string) =
    if name.Contains '\\' || name.Contains '/' then
        raise (ArgumentException("pipe name must not contain path separators"))

let private ensurePrivatePosixDirectory (dir: string) =
    if not (OperatingSystem.IsWindows()) then
        let info = DirectoryInfo dir
        if info.Exists && not (isNull info.LinkTarget) then
            raise (UnauthorizedAccessException("refusing symlinked POSIX socket directory: " + dir))
        // Create with 0700 atomically so a concurrent client polling for the newly spawned daemon
        // never observes an intermediate umask (e.g. 0755) window before chmod.
        Directory.CreateDirectory(dir, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute) |> ignore
        if PosixSecurity.chmod(dir, 0o700u) <> 0 then
            raise (UnauthorizedAccessException("failed to set 0700 permissions on POSIX socket directory: " + dir))
        let actualMode = File.GetUnixFileMode dir
        let forbidden = UnixFileMode.GroupRead ||| UnixFileMode.GroupWrite ||| UnixFileMode.GroupExecute ||| UnixFileMode.OtherRead ||| UnixFileMode.OtherWrite ||| UnixFileMode.OtherExecute
        if (actualMode &&& forbidden) <> UnixFileMode.None then
            raise (UnauthorizedAccessException("POSIX socket directory has unsafe permissions: " + dir))

        PosixSecurity.verifyOwner dir
    dir

let private posixUidString () =
    if isWindows then "0"
    else
        try
            string (PosixSecurity.geteuid ())
        with _ ->
            sanitizeName Environment.UserName

let private posixSocketDirectory () =
    let uid = posixUidString ()
    let baseRoot =
        match Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR" with
        | null | "" -> Path.Combine(Path.GetTempPath(), "fsion-" + uid)
        | directory -> Path.Combine(directory, "fsion-" + uid)
    ensurePrivatePosixDirectory baseRoot

let socketPath (endpoint: Endpoint) =
    let baseDirectory = posixSocketDirectory ()
    let sanitized = sanitizeName endpoint.Name
    let candidate = Path.Combine(baseDirectory, sanitized + ".sock")

    if Encoding.UTF8.GetByteCount candidate <= 100 then
        candidate
    else
        let fallbackBase =
            if Encoding.UTF8.GetByteCount(Path.Combine(baseDirectory, "fsion-0123456789abcdef.sock")) <= 100 then
                baseDirectory
            else
                ensurePrivatePosixDirectory (Path.Combine("/tmp", "fsion-" + posixUidString ()))

        let hash =
            SHA256.HashData(Encoding.UTF8.GetBytes sanitized)
            |> Convert.ToHexString
            |> fun value -> value.Substring(0, 16).ToLowerInvariant()

        Path.Combine(fallbackBase, "fsion-" + hash + ".sock")

let runtimeStateDirectory () =
    if isWindows then
        let identity = sanitizeName (defaultUserIdentity ())

        let baseDirectory =
            match Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData with
            | null | "" -> Path.Combine(Path.GetTempPath(), "fsion-" + identity)
            | local -> Path.Combine(local, "fsion")

        let directory = Path.Combine(baseDirectory, "sessions", identity)
        Directory.CreateDirectory directory |> ignore
        directory
    else
        ensurePrivatePosixDirectory (Path.Combine(posixSocketDirectory (), "sessions"))

let tryAcquireUnixEndpointLock (endpoint: Endpoint) : (unit -> unit) option =
    if isWindows then
        Some ignore
    else
        let sock = socketPath endpoint
        let lockPath = sock + ".lock"
        let stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite)
        try
            PosixSecurity.chmod(lockPath, 0o600u) |> ignore
        with _ ->
            ()
        let fd = int (stream.SafeFileHandle.DangerousGetHandle())
        if PosixSecurity.flock(fd, PosixSecurity.LOCK_EX ||| PosixSecurity.LOCK_NB) <> 0 then
            stream.Dispose()
            None
        else
            let mutable released = 0
            Some(fun () ->
                if Interlocked.Exchange(&released, 1) = 0 then
                    try
                        stream.Dispose()
                    with _ ->
                        ())

let detachPosixSession () =
    if not isWindows then
        try
            PosixSecurity.setsid () |> ignore
        with _ ->
            ()

let endpointDisplay (endpoint: Endpoint) =
    if isWindows then endpoint.Name else socketPath endpoint
let connect (endpoint: Endpoint) (timeout: TimeSpan) : Stream =
    validateEndpointName endpoint.Name
    let deadline = DateTime.UtcNow + timeout
    let mutable stream: Stream = null
    let mutable backoffMs = 1
    while isNull stream do
        try
            let candidate =
                if isWindows then
                    let pipe =
                        new NamedPipeClientStream(
                            ".",
                            endpoint.Name,
                            PipeDirection.InOut,
                            PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
                        )
                    try
                        pipe.Connect 250
                        pipe :> Stream
                    with _ ->
                        pipe.Dispose()
                        reraise ()
                else
                    let socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                    try
                        socket.Connect(UnixDomainSocketEndPoint(socketPath endpoint))
                        new NetworkStream(socket, true) :> Stream
                    with _ ->
                        socket.Dispose()
                        reraise ()
            stream <- candidate
        with ex ->
            if DateTime.UtcNow >= deadline then
                raise (TimeoutException("fsiond endpoint '" + endpointDisplay endpoint + "' is not reachable", ex))
            Thread.Sleep backoffMs
            backoffMs <- min 20 (backoffMs * 2)
    stream

let tryConnect (endpoint: Endpoint) (timeout: TimeSpan) : Stream option =
    try
        Some(connect endpoint timeout)
    with _ ->
        None

type IListener =
    inherit IDisposable
    abstract Accept: unit -> Task<Stream>
    abstract Stop: unit -> unit

type private WindowsListener(name: string) =
    let cancellation = new CancellationTokenSource()
    let stopSync = obj ()
    let mutable stopped = false

    let createServer () =
        new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            64,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
        )

    // Keep a standby listening instance ready at all times (starting at construction
    // and replenished immediately on accept) so clients never see a zero-instance
    // ERROR_FILE_NOT_FOUND gap between connections.
    let mutable pending: NamedPipeServerStream option = None
    let mutable standby: NamedPipeServerStream option = Some(createServer ())

    member _.Accept() : Task<Stream> =
        task {
            let server =
                lock stopSync (fun () ->
                    if stopped then
                        raise (OperationCanceledException cancellation.Token)
                    let active =
                        match standby with
                        | Some existing ->
                            standby <- None
                            existing
                        | None -> createServer ()
                    // Pre-create the next standby instance BEFORE waiting on `active`
                    // so a second concurrent client always sees a listening pipe instance
                    // even while `active` is being accepted and handed off.
                    if standby.IsNone then
                        try
                            standby <- Some(createServer ())
                        with _ ->
                            ()
                    pending <- Some active
                    active)
            try
                do! server.WaitForConnectionAsync cancellation.Token
                lock stopSync (fun () ->
                    pending <- None
                    if stopped then
                        server.Dispose()
                        raise (OperationCanceledException cancellation.Token))
                return server :> Stream
            with ex ->
                lock stopSync (fun () -> pending <- None)
                try
                    server.Dispose()
                with _ ->
                    ()
                return raise ex
        }

    member _.Stop() =
        let shouldStop, toDisposePending, toDisposeStandby =
            lock stopSync (fun () ->
                if stopped then
                    false, None, None
                else
                    stopped <- true
                    let current = pending
                    let next = standby
                    pending <- None
                    standby <- None
                    true, current, next)
        if shouldStop then
            cancellation.Cancel()
            for item in [ toDisposePending; toDisposeStandby ] do
                item
                |> Option.iter (fun server ->
                    try
                        server.Dispose()
                    with _ ->
                        ())
    interface IListener with
        member this.Accept() = this.Accept()
        member this.Stop() = this.Stop()
        member this.Dispose() = this.Stop()

type private UnixListener(path: string) =
    let cancellation = new CancellationTokenSource()
    let socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
    let mutable stopped = 0

    do
        socket.Bind(UnixDomainSocketEndPoint path)
        if PosixSecurity.chmod(path, 0o600u) <> 0 then
            socket.Dispose()
            try File.Delete path with _ -> ()
            raise (UnauthorizedAccessException("failed to set 0600 permissions on POSIX socket: " + path))
        socket.Listen 64
    member _.Accept() : Task<Stream> =
        task {
            let! client = socket.AcceptAsync cancellation.Token
            return new NetworkStream(client, true) :> Stream
        }

    member _.Stop() =
        // Idempotent: a second Stop()/Dispose() after stop() already released endpoint
        // ownership must never unlink a replacement daemon's newly bound socket at `path`.
        if Interlocked.Exchange(&stopped, 1) = 0 then
            cancellation.Cancel()
            try
                socket.Dispose()
            with _ ->
                ()
            try
                File.Delete path
            with _ ->
                ()

    interface IListener with
        member this.Accept() = this.Accept()
        member this.Stop() = this.Stop()
        member this.Dispose() = this.Stop()

let createListener (endpoint: Endpoint) : IListener =
    validateEndpointName endpoint.Name

    if isWindows then
        new WindowsListener(endpoint.Name) :> IListener
    else
        new UnixListener(socketPath endpoint) :> IListener

[<Struct; StructLayout(LayoutKind.Sequential)>]
type StartupInfo =
    val mutable Cb: uint32
    val mutable Reserved: nativeint
    val mutable Desktop: nativeint
    val mutable Title: nativeint
    val mutable X: uint32
    val mutable Y: uint32
    val mutable XSize: uint32
    val mutable YSize: uint32
    val mutable XCountChars: uint32
    val mutable YCountChars: uint32
    val mutable FillAttribute: uint32
    val mutable Flags: uint32
    val mutable ShowWindow: uint16
    val mutable Reserved2: uint16
    val mutable Reserved2Ptr: nativeint
    val mutable StdInput: nativeint
    val mutable StdOutput: nativeint
    val mutable StdError: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type ProcessInformation =
    val mutable Process: nativeint
    val mutable Thread: nativeint
    val mutable ProcessId: uint32
    val mutable ThreadId: uint32

[<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)>]
extern bool CreateProcessW(
    string applicationName,
    string commandLine,
    nativeint processAttributes,
    nativeint threadAttributes,
    bool inheritHandles,
    uint32 creationFlags,
    nativeint environment,
    string currentDirectory,
    StartupInfo& startupInfo,
    ProcessInformation& processInformation
)

[<DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)>]
extern bool CloseHandle(nativeint handle)

let private quoteWindowsArgument (value: string) =
    if value.Length = 0 then
        "\"\""
    elif not (value.Contains ' ' || value.Contains '\t' || value.Contains '"') then
        value
    else
        let builder = StringBuilder()
        builder.Append '"' |> ignore
        let mutable backslashes = 0

        for character in value do
            match character with
            | '\\' -> backslashes <- backslashes + 1
            | '"' ->
                builder.Append('\\', backslashes * 2 + 1).Append '"' |> ignore
                backslashes <- 0
            | _ ->
                builder.Append('\\', backslashes).Append character |> ignore
                backslashes <- 0

        builder.Append('\\', backslashes * 2).Append '"' |> ignore
        builder.ToString()

let private windowsEnvironmentBlock (environment: (string * string)[]) =
    environment
    |> Array.sortWith (fun (left, _) (right, _) -> StringComparer.OrdinalIgnoreCase.Compare(left, right))
    |> Array.map (fun (key, value) -> key + "=" + value)
    |> String.concat "\u0000"
    |> fun block -> Marshal.StringToHGlobalUni(block + "\u0000")

// Process.Start sets bInheritHandles=true on Windows, so a long-lived child would inherit
// the caller's stdout/stderr pipe write ends and keep a redirected ReadToEnd blocked after
// the caller exits. CreateProcessW with bInheritHandles=false leaves the child detached.
let private spawnDetachedWindows (executable: string) (arguments: string list) environment =
    let commandLine = executable :: arguments |> List.map quoteWindowsArgument |> String.concat " "
    let mutable startupInfo = Unchecked.defaultof<StartupInfo>
    startupInfo.Cb <- uint32 (Marshal.SizeOf<StartupInfo>())
    let mutable processInformation = Unchecked.defaultof<ProcessInformation>
    let creationFlags = 0x08000000u ||| 0x00000008u

    let environmentBlock = environment |> Option.map windowsEnvironmentBlock |> Option.defaultValue IntPtr.Zero
    let createUnicodeEnvironment = 0x00000400u
    let flags = if environment.IsSome then creationFlags ||| createUnicodeEnvironment else creationFlags

    try
        let created =
            CreateProcessW(
                executable,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                flags,
                environmentBlock,
                Path.GetDirectoryName executable,
                &startupInfo,
                &processInformation
            )

        if not created then
            raise (Win32Exception(Marshal.GetLastWin32Error(), "failed to start " + executable))
    finally
        if environmentBlock <> IntPtr.Zero then
            Marshal.FreeHGlobal environmentBlock

    if processInformation.Process <> IntPtr.Zero then
        CloseHandle processInformation.Process |> ignore

    if processInformation.Thread <> IntPtr.Zero then
        CloseHandle processInformation.Thread |> ignore

let private spawnDetachedManaged (executable: string) (arguments: string list) environment =
    // On POSIX, spawn via `nohup` or direct `Process.Start` with `/dev/null` redirection; `fsiond`
    // itself calls `setsid()` immediately on startup (before opening IPC) so it leaves the caller's
    // process group and survives SIGINT or harness process-group kills. Redirecting stdio to
    // `/dev/null` via `ProcessStartInfo` ensures zero inherited caller pipes.
    let startInfo = ProcessStartInfo(executable)
    startInfo.UseShellExecute <- false
    startInfo.CreateNoWindow <- true
    startInfo.RedirectStandardOutput <- true
    startInfo.RedirectStandardError <- true
    startInfo.RedirectStandardInput <- true
    startInfo.WorkingDirectory <- Path.GetDirectoryName executable

    for argument in arguments do
        startInfo.ArgumentList.Add argument

    environment |> Option.iter (fun variables ->
        startInfo.Environment.Clear()
        for key, value in variables do
            startInfo.Environment.[key] <- value)

    let child = Process.Start startInfo

    if isNull child then
        raise (InvalidOperationException("failed to start " + executable))

    try
        child.StandardInput.Close()
    with _ ->
        ()

    Task.Run(fun () ->
        try
            child.StandardOutput.ReadToEnd() |> ignore
        with _ ->
            ())
    |> ignore

    Task.Run(fun () ->
        try
            child.StandardError.ReadToEnd() |> ignore
        with _ ->
            ())
    |> ignore
let private spawnWithEnvironment executable arguments environment =
    if isWindows then
        spawnDetachedWindows executable arguments environment
    else
        spawnDetachedManaged executable arguments environment

let spawnDetached executable arguments = spawnWithEnvironment executable arguments None

let spawnDetachedWithEnvironment executable arguments environment =
    spawnWithEnvironment executable arguments (Some environment)
