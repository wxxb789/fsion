module Fsion.Protocol

open System
open System.Buffers
open System.Globalization
open System.IO
open System.Threading
open System.Text

let [<Literal>] ProtocolVersion = 8

let [<Literal>] PipeEnvironmentVariable = "FSION_PIPE"

let [<Literal>] IdleTtlEnvironmentVariable = "FSION_IDLE_TTL_MINUTES"

let [<Literal>] PoolSizeEnvironmentVariable = "FSION_POOL_SIZE"

let [<Literal>] DefaultPoolSize = 4

let [<Literal>] WarmDepthEnvironmentVariable = "FSION_WARM_DEPTH"

let [<Literal>] MaxWarmDepthEnvironmentVariable = "FSION_MAX_WARM_DEPTH"

let [<Literal>] WarmDecayMillisecondsEnvironmentVariable = "FSION_WARM_DECAY_MS"

let [<Literal>] DefaultMinWarmDepth = 1

let [<Literal>] DefaultWarmDecayMs = 30000L

let [<Literal>] SessionTtlEnvironmentVariable = "FSION_SESSION_TTL_MINUTES"

let [<Literal>] TrimIdleEnvironmentVariable = "FSION_TRIM_IDLE_MINUTES"

let [<Literal>] DefaultTrimIdleMinutes = 5.0

let [<Literal>] OneShotPipeEnvironmentVariable = "FSION_ONESHOT_PIPE"

let [<Literal>] ParentEndpointEnvironmentVariable = "FSION_ACTIVE_ENDPOINT"

let [<Literal>] ParentRunIdEnvironmentVariable = "FSION_ACTIVE_RUN_ID"

let [<Literal>] DefaultIdleTtlMinutes = 30.0

let [<Literal>] DefaultSessionTtlMinutes = 15.0

let [<Literal>] MinTtlMinutes = 0.001

let [<Literal>] MaxTtlMinutes = 5256000.0

let [<Literal>] MaxFrameLength = 64 * 1024 * 1024

let [<Literal>] MaxCollectionCount = 1000000

let [<Literal>] MaxDiagnosticCount = 100000

let [<Literal>] TimeoutExitCode = 124

type WarmPoolPolicy =
    { MinDepth: int
      MaxDepth: int
      IdleDecayMs: int64 }

    member this.Adaptive = this.MaxDepth > this.MinDepth

module WarmPoolPolicy =
    let fixedDepth (depth: int) =
        let clamped = max 0 depth

        { MinDepth = clamped
          MaxDepth = clamped
          IdleDecayMs = 0L }

    let resolve
        (configuredMax: int)
        (pinnedDepth: int option)
        (maxWarmDepth: int option)
        (idleDecayMs: int64 option)
        =
        let configuredMax = max 0 configuredMax

        if configuredMax = 0 then
            fixedDepth 0
        else
            match pinnedDepth with
            | Some pinned -> fixedDepth (min (max 0 pinned) configuredMax)
            | None ->
                let maxDepth =
                    match maxWarmDepth with
                    | Some value -> min (max 0 value) configuredMax
                    | None -> configuredMax

                let minDepth = if maxDepth > 0 then min DefaultMinWarmDepth maxDepth else 0

                let decayMs =
                    match idleDecayMs with
                    | Some value -> max 0L value
                    | None -> DefaultWarmDecayMs

                { MinDepth = minDepth
                  MaxDepth = maxDepth
                  IdleDecayMs = decayMs }

let targetFrameworkMoniker =
    #if NET11_0_OR_GREATER
    "net11.0"
    #elif NET10_0_OR_GREATER
    "net10.0"
    #else
    "net"
    #endif

type private BuildMarker = class end

let buildFingerprint =
    let asm = typeof<BuildMarker>.Assembly
    let mvid = asm.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8)
    $"p{ProtocolVersion}-{targetFrameworkMoniker}-{mvid}"
let timeoutMessage (timeoutMs: int) =
    "fsion: script timed out after " + string timeoutMs + " ms" + Environment.NewLine

let clampTtlMinutes (minutes: float) : float option =
    if Double.IsFinite minutes && minutes >= MinTtlMinutes then
        Some(min minutes MaxTtlMinutes)
    else
        None

let parseTtlMinutes (raw: string) : float option =
    match Double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture) with
    | true, value -> clampTtlMinutes value
    | _ -> None

let clampTrimIdleMinutes (minutes: float) : float option =
    if Double.IsFinite minutes && minutes >= 0.0 then
        Some(min minutes MaxTtlMinutes)
    else
        None

let ttlMilliseconds (minutes: float) : int64 =
    let clamped = min MaxTtlMinutes (max MinTtlMinutes minutes)
    int64 (Math.Round(clamped * 60000.0, MidpointRounding.AwayFromZero))

let environmentSnapshot () : (string * string)[] =
    let variables = Environment.GetEnvironmentVariables()

    [| for entry in variables.Keys do
         let key = entry :?> string

         if key.Length > 0 && key.IndexOf '=' < 0 then
             key, string variables.[entry] |]

type ExecuteRequest =
    { Mode: string
      Source: string
      WorkingDirectory: string
      Args: string[]
      Environment: (string * string)[]
      IncludeDiagnostics: bool
      SessionId: string option
      Reset: bool
      TimeoutMs: int
      PreludePath: string option
      NoPrelude: bool
      Defines: string[]
      CheckOnly: bool
      StreamOutput: bool }

type ScriptDiagnostic =
    { Code: string
      Number: int
      Severity: string
      Message: string
      File: string
      StartLine: int
      StartColumn: int
      EndLine: int
      EndColumn: int }

type ExecutionResult =
    { ExitCode: int
      StandardOut: string
      StandardError: string
      Diagnostics: ScriptDiagnostic[]
      TimedOut: bool }

type StatusInfo =
    { Pid: int
      Endpoint: string
      UptimeMs: int64
      IdleMs: int64
      Executed: int
      Warm: bool
      ProtocolVersion: int
      TargetFramework: string
      BuildFingerprint: string
      PoolSize: int
      IdleTtlMinutes: float
      SessionTtlMinutes: float
      GenerationId: string
      WarmTarget: int
      WarmMax: int }
type MetricsInfo =
    { PoolTarget: int
      PoolWarm: int
      ColdClaims: int
      Executed: int
      ManagedHeapBytes: int64
      ScriptAssemblies: int
      AliveDisposedSessions: int
      NamedSessions: int }

type Request =
    | Execute of ExecuteRequest
    | GetStatus
    | GetMetrics
    | Shutdown
    | Ping of preludePath: string option * noPrelude: bool * workingDirectory: string * environment: (string * string)[]
    | StdinChunk of data: byte[] * eof: bool

type Response =
    | Executed of ExecutionResult
    | Status of StatusInfo
    | Metrics of MetricsInfo
    | ShuttingDown
    | Pong
    | Failure of message: string
    | StdinReadRequest of maxBytes: int
    | StdoutChunk of data: byte[]
    | StderrChunk of data: byte[]

let private utf8 = UTF8Encoding(false)

let private strictUtf8 = UTF8Encoding(false, true)

let private zeroHeader = [| 0uy; 0uy; 0uy; 0uy |]

let private scratchStorage = new ThreadLocal<byte[]>(fun () -> null)

let private scratch (length: int) =
    let current = scratchStorage.Value

    if isNull current || current.Length < length then
        let created = Array.zeroCreate length
        scratchStorage.Value <- created
        created
    else
        current

let private readStrictBoolean (reader: BinaryReader) =
    match reader.ReadByte() with
    | 0uy -> false
    | 1uy -> true
    | value -> failwith ("invalid boolean byte " + string value)

let private readCount (reader: BinaryReader) (name: string) =
    let count = reader.ReadInt32()

    if count < 0 || count > MaxCollectionCount then
        failwith ("invalid " + name + " count " + string count)

    count

let private ensureConsumed (stream: MemoryStream) =
    if stream.Position <> stream.Length then
        failwith "unexpected trailing bytes"

/// A received frame whose payload still lives in an ArrayPool buffer. Callers must
/// return `Buffer` with `ArrayPool<byte>.Shared.Return` exactly once.
type ReceivedFrame =
    { Buffer: byte[]
      Length: int }

let private writeRequestPayloadWithVersion (version: int) (writer: BinaryWriter) (request: Request) =
    writer.Write version
    match request with
    | Execute payload ->
        writer.Write 1uy
        writer.Write payload.Mode
        writer.Write payload.Source
        writer.Write payload.WorkingDirectory
        writer.Write payload.Args.Length
        for argument in payload.Args do
            writer.Write argument
        writer.Write payload.Environment.Length
        for key, value in payload.Environment do
            writer.Write key
            writer.Write value
        writer.Write payload.IncludeDiagnostics
        writer.Write payload.SessionId.IsSome

        match payload.SessionId with
        | Some sessionId -> writer.Write sessionId
        | None -> ()

        writer.Write payload.Reset
        writer.Write payload.TimeoutMs
        writer.Write payload.NoPrelude
        writer.Write payload.PreludePath.IsSome

        match payload.PreludePath with
        | Some preludePath -> writer.Write preludePath
        | None -> ()
        writer.Write payload.Defines.Length

        for define in payload.Defines do
            writer.Write define

        writer.Write payload.CheckOnly
        writer.Write payload.StreamOutput
    | GetStatus -> writer.Write 2uy
    | GetMetrics -> writer.Write 5uy
    | Shutdown -> writer.Write 3uy
    | Ping (preludePath, noPrelude, workingDirectory, environment) ->
        writer.Write 4uy
        writer.Write noPrelude
        writer.Write preludePath.IsSome

        match preludePath with
        | Some path -> writer.Write path
        | None -> ()

        writer.Write workingDirectory
        writer.Write environment.Length
        for key, value in environment do
            writer.Write key
            writer.Write value
    | StdinChunk (data, eof) ->
        writer.Write 6uy
        writer.Write eof
        writer.Write data.Length
        if data.Length > 0 then
            writer.Write data

let private writeResponsePayloadWithVersion (version: int) (writer: BinaryWriter) (response: Response) =
    writer.Write version

    let writeChunk (kind: byte) (data: byte[]) =
        writer.Write kind
        writer.Write data.Length
        if data.Length > 0 then
            writer.Write data

    match response with
    | Executed result ->
        writer.Write 11uy
        writer.Write result.ExitCode
        writer.Write result.StandardOut
        writer.Write result.StandardError
        writer.Write result.TimedOut
        writer.Write result.Diagnostics.Length
        for diagnostic in result.Diagnostics do
            writer.Write diagnostic.Code
            writer.Write diagnostic.Number
            writer.Write diagnostic.Severity
            writer.Write diagnostic.Message
            writer.Write diagnostic.File
            writer.Write diagnostic.StartLine
            writer.Write diagnostic.StartColumn
            writer.Write diagnostic.EndLine
            writer.Write diagnostic.EndColumn
    | Status status ->
        writer.Write 12uy
        writer.Write status.Pid
        writer.Write status.Endpoint
        writer.Write status.UptimeMs
        writer.Write status.IdleMs
        writer.Write status.Executed
        writer.Write status.Warm
        writer.Write status.ProtocolVersion
        writer.Write status.TargetFramework
        writer.Write status.BuildFingerprint
        writer.Write status.PoolSize
        writer.Write status.IdleTtlMinutes
        writer.Write status.SessionTtlMinutes
        writer.Write status.GenerationId
        if version >= 8 then
            writer.Write status.WarmTarget
            writer.Write status.WarmMax
    | Metrics metrics ->
        writer.Write 16uy
        writer.Write metrics.PoolTarget
        writer.Write metrics.PoolWarm
        writer.Write metrics.ColdClaims
        writer.Write metrics.Executed
        writer.Write metrics.ManagedHeapBytes
        writer.Write metrics.ScriptAssemblies
        writer.Write metrics.AliveDisposedSessions
        writer.Write metrics.NamedSessions
    | ShuttingDown -> writer.Write 13uy
    | Pong -> writer.Write 14uy
    | Failure message ->
        writer.Write 15uy
        writer.Write message
    | StdinReadRequest maxBytes ->
        writer.Write 17uy
        writer.Write maxBytes
    | StdoutChunk data -> writeChunk 18uy data
    | StderrChunk data -> writeChunk 19uy data

let private sendFramedWith (stream: Stream) (write: BinaryWriter -> unit) =
    use frameStream = new MemoryStream(16384)
    frameStream.Write(ReadOnlySpan<byte>(zeroHeader))
    do
        use writer = new BinaryWriter(frameStream, utf8, true)
        write writer
        writer.Flush()
    let totalLength = int frameStream.Length
    let payloadLength = totalLength - 4
    let frame = frameStream.GetBuffer()
    BitConverter.TryWriteBytes(Span<byte>(frame, 0, 4), payloadLength) |> ignore
    stream.Write(frame, 0, totalLength)
    stream.Flush()

let sendRequestWithVersion (version: int) (stream: Stream) (request: Request) =
    sendFramedWith stream (fun writer -> writeRequestPayloadWithVersion version writer request)

let sendRequest (stream: Stream) (request: Request) =
    sendRequestWithVersion ProtocolVersion stream request

let sendResponseWithVersion (version: int) (stream: Stream) (response: Response) =
    sendFramedWith stream (fun writer -> writeResponsePayloadWithVersion version writer response)

let sendResponse (stream: Stream) (response: Response) =
    sendResponseWithVersion ProtocolVersion stream response

let private sendChunkWithVersion (version: int) (stream: Stream) (kind: byte) (data: ArraySegment<byte>) =
    let totalLength = 13 + data.Count
    let header = scratch 16
    BitConverter.TryWriteBytes(Span<byte>(header, 0, 4), totalLength - 4) |> ignore
    BitConverter.TryWriteBytes(Span<byte>(header, 4, 4), version) |> ignore
    header.[8] <- kind
    BitConverter.TryWriteBytes(Span<byte>(header, 9, 4), data.Count) |> ignore
    stream.Write(ReadOnlySpan<byte>(header, 0, 13))

    if data.Count > 0 then
        stream.Write(data.Array, data.Offset, data.Count)

    stream.Flush()

let sendStdoutChunk (stream: Stream) (data: ArraySegment<byte>) =
    sendChunkWithVersion ProtocolVersion stream 18uy data

let sendStderrChunk (stream: Stream) (data: ArraySegment<byte>) =
    sendChunkWithVersion ProtocolVersion stream 19uy data

let private readExactly (buffer: byte[]) (stream: Stream) (count: int) =
    stream.ReadAtLeast(Span<byte>(buffer, 0, count), count, false) = count

let private readFrameHeader (stream: Stream) : int option =
    let header = scratch 16

    if stream.ReadAtLeast(Span<byte>(header, 0, 4), 4, false) = 4 then
        let length = BitConverter.ToInt32(header, 0)
        if length <= 0 || length > MaxFrameLength then
            failwith ("invalid frame length " + string length)
        Some length
    else
        None

/// Read one frame into a pooled buffer. The caller owns the buffer and must return it.
let tryReceiveFramePooled (stream: Stream) : ReceivedFrame option =
    match readFrameHeader stream with
    | None -> None
    | Some length ->
        let buffer = ArrayPool<byte>.Shared.Rent length

        try
            if readExactly buffer stream length then
                Some { Buffer = buffer; Length = length }
            else
                ArrayPool<byte>.Shared.Return buffer
                None
        with _ ->
            ArrayPool<byte>.Shared.Return buffer
            reraise ()

let tryReceiveFrame (stream: Stream) : byte[] option =
    match readFrameHeader stream with
    | None -> None
    | Some length ->
        let payload = Array.zeroCreate length

        if readExactly payload stream length then
            Some payload
        else
            None

// Control requests (`GetStatus` = 2uy, `Shutdown` = 3uy) and control/error responses (`Status` = 12uy,
// `ShuttingDown` = 13uy, `Failure` = 15uy) are decoded regardless of wire `ProtocolVersion` so a newer
// or older `fsion` CLI can always inspect and stop/restart a mismatched `fsiond` on an explicit `--pipe`.
let private parseRequestCore (payload: ArraySegment<byte>) : int * Request =
    use stream = new MemoryStream(payload.Array, payload.Offset, payload.Count, false)
    use reader = new BinaryReader(stream, strictUtf8)
    let version = reader.ReadInt32()
    let kind = reader.ReadByte()
    match kind with
    | 2uy ->
        ensureConsumed stream
        version, GetStatus
    | 3uy ->
        ensureConsumed stream
        version, Shutdown
    | _ ->
        if version <> ProtocolVersion then
            failwith ("unsupported protocol version " + string version + " (expected " + string ProtocolVersion + ")")
        match kind with
        | 1uy ->
            let mode = reader.ReadString()
            let source = reader.ReadString()
            let workingDirectory = reader.ReadString()
            let count = readCount reader "argument"
            let args = Array.init count (fun _ -> reader.ReadString())
            let environmentCount = readCount reader "environment"
            let environment = Array.init environmentCount (fun _ -> reader.ReadString(), reader.ReadString())
            let includeDiagnostics = readStrictBoolean reader
            let hasSession = readStrictBoolean reader
            let sessionId = if hasSession then Some(reader.ReadString()) else None
            let reset = readStrictBoolean reader
            let timeoutMs = reader.ReadInt32()
            let noPrelude = readStrictBoolean reader
            let hasPrelude = readStrictBoolean reader
            let preludePath = if hasPrelude then Some(reader.ReadString()) else None
            // Optional trailing extension: absent bytes mean no defines and a normal run.
            let defines, checkOnly =
                if stream.Position < stream.Length then
                    let defineCount = readCount reader "define"
                    let defines = Array.init defineCount (fun _ -> reader.ReadString())
                    let checkOnly = readStrictBoolean reader
                    defines, checkOnly
                else
                    [||], false
            // Protocol v8 always appends StreamOutput. A v7 payload ends after CheckOnly;
            // accepting it keeps the seam tolerant while the v8 encoder always writes it.
            let streamOutput =
                if stream.Position < stream.Length then
                    readStrictBoolean reader
                else
                    false
            ensureConsumed stream
            version,
            Execute
                { Mode = mode
                  Source = source
                  WorkingDirectory = workingDirectory
                  Args = args
                  Environment = environment
                  IncludeDiagnostics = includeDiagnostics
                  SessionId = sessionId
                  Reset = reset
                  TimeoutMs = timeoutMs
                  PreludePath = preludePath
                  NoPrelude = noPrelude
                  Defines = defines
                  CheckOnly = checkOnly
                  StreamOutput = streamOutput }
        | 5uy ->
            ensureConsumed stream
            version, GetMetrics
        | 4uy ->
            let noPrelude = readStrictBoolean reader
            let hasPrelude = readStrictBoolean reader
            let preludePath = if hasPrelude then Some(reader.ReadString()) else None
            let hasWorkingDirectory = stream.Position < stream.Length
            let workingDirectory = if hasWorkingDirectory then reader.ReadString() else ""
            let envCount = if hasWorkingDirectory then readCount reader "environment" else 0
            let environment = Array.init envCount (fun _ -> reader.ReadString(), reader.ReadString())
            ensureConsumed stream
            version, Ping(preludePath, noPrelude, workingDirectory, environment)
        | 6uy ->
            let eof = readStrictBoolean reader
            let len = reader.ReadInt32()

            if len < 0 || len > MaxFrameLength || int64 len <> stream.Length - stream.Position then
                failwith ("invalid stdin chunk length " + string len)

            let data = if len > 0 then reader.ReadBytes len else [||]
            version, StdinChunk(data, eof)
        | _ -> failwith ("unknown request kind " + string kind)

let parseRequestWithVersionSegment (payload: ArraySegment<byte>) : int * Request =
    parseRequestCore payload

let parseRequestWithVersion (payload: byte[]) : int * Request =
    parseRequestCore (ArraySegment(payload, 0, payload.Length))

let parseRequest (payload: byte[]) : Request = snd (parseRequestWithVersion payload)

let parseResponse (payload: byte[]) : Response =
    use stream = new MemoryStream(payload)
    use reader = new BinaryReader(stream, strictUtf8)
    let version = reader.ReadInt32()
    let kind = reader.ReadByte()
    match kind with
    | 12uy ->
        let pid = reader.ReadInt32()
        let endpoint = reader.ReadString()
        let uptimeMs = reader.ReadInt64()
        let idleMs = reader.ReadInt64()
        let executed = reader.ReadInt32()
        let warm = readStrictBoolean reader
        let protoVer, tfm, fingerprint, poolSize, idleTtl, sessionTtl, genId =
            if stream.Position < stream.Length then
                let pv = reader.ReadInt32()
                let t = reader.ReadString()
                let fp = reader.ReadString()
                let ps = reader.ReadInt32()
                let it = reader.ReadDouble()
                let st = reader.ReadDouble()
                let gid = if stream.Position < stream.Length then reader.ReadString() else ""
                pv, t, fp, ps, it, st, gid
            else
                version, "", "", 0, 0.0, 0.0, ""
        let warmTarget, warmMax =
            if stream.Length - stream.Position >= 8L then
                reader.ReadInt32(), reader.ReadInt32()
            else
                poolSize, poolSize
        Status
            { Pid = pid
              Endpoint = endpoint
              UptimeMs = uptimeMs
              IdleMs = idleMs
              Executed = executed
              Warm = warm
              ProtocolVersion = protoVer
              TargetFramework = tfm
              BuildFingerprint = fingerprint
              PoolSize = poolSize
              IdleTtlMinutes = idleTtl
              SessionTtlMinutes = sessionTtl
              GenerationId = genId
              WarmTarget = warmTarget
              WarmMax = warmMax }
    | 13uy ->
        ensureConsumed stream
        ShuttingDown
    | 15uy ->
        let message = reader.ReadString()
        ensureConsumed stream
        Failure message
    | _ ->
        if version <> ProtocolVersion then
            failwith ("unsupported protocol version " + string version + " (expected " + string ProtocolVersion + ")")
        match kind with
        | 11uy ->
            let exitCode = reader.ReadInt32()
            let standardOut = reader.ReadString()
            let standardError = reader.ReadString()
            let timedOut = readStrictBoolean reader
            let diagnosticsCount = reader.ReadInt32()

            if diagnosticsCount < 0 || diagnosticsCount > MaxDiagnosticCount then
                failwith ("invalid diagnostic count " + string diagnosticsCount)

            let diagnostics =
                Array.init diagnosticsCount (fun _ ->
                    { Code = reader.ReadString()
                      Number = reader.ReadInt32()
                      Severity = reader.ReadString()
                      Message = reader.ReadString()
                      File = reader.ReadString()
                      StartLine = reader.ReadInt32()
                      StartColumn = reader.ReadInt32()
                      EndLine = reader.ReadInt32()
                      EndColumn = reader.ReadInt32() })
            ensureConsumed stream
            Executed
                { ExitCode = exitCode
                  StandardOut = standardOut
                  StandardError = standardError
                  Diagnostics = diagnostics
                  TimedOut = timedOut }
        | 16uy ->
            let poolTarget = reader.ReadInt32()
            let poolWarm = reader.ReadInt32()
            let coldClaims = reader.ReadInt32()
            let executed = reader.ReadInt32()
            let managedHeapBytes = reader.ReadInt64()
            let scriptAssemblies = reader.ReadInt32()
            let aliveDisposedSessions = reader.ReadInt32()
            let namedSessions = reader.ReadInt32()
            ensureConsumed stream
            Metrics
                { PoolTarget = poolTarget
                  PoolWarm = poolWarm
                  ColdClaims = coldClaims
                  Executed = executed
                  ManagedHeapBytes = managedHeapBytes
                  ScriptAssemblies = scriptAssemblies
                  AliveDisposedSessions = aliveDisposedSessions
                  NamedSessions = namedSessions }
        | 14uy ->
            ensureConsumed stream
            Pong
        | 17uy ->
            let maxBytes = reader.ReadInt32()
            ensureConsumed stream
            StdinReadRequest maxBytes
        | 18uy
        | 19uy ->
            let len = reader.ReadInt32()
            let name = if kind = 18uy then "stdout" else "stderr"

            if len < 0 || len > MaxFrameLength || int64 len <> stream.Length - stream.Position then
                failwith ("invalid " + name + " chunk length " + string len)

            let data = if len > 0 then reader.ReadBytes len else [||]
            if kind = 18uy then StdoutChunk data else StderrChunk data
        | _ -> failwith ("unknown response kind " + string kind)
