module Fsiond.Program

open System
open System.Globalization
open System.IO
open System.Threading
open Fsion.Ipc
open Fsion.Protocol
open Fsion.PreludeConfig
open Fsiond.Ambient
open Fsiond.Prelude
open Fsiond.RuntimeGuards
open Fsiond.Server
open Fsiond.SessionPool

[<NoComparison>]
type private Options =
    { Endpoint: Endpoint
      IdleTtlMinutes: float
      SessionTtlMinutes: float
      TrimIdleMinutes: float
      Oneshot: bool
      PoolSize: int
      WarmPolicy: WarmPoolPolicy
      LogPath: string option
      Prelude: Spec }

let private parseNonNegativeInt (raw: string) =
    match Int32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, value when value >= 0 -> Some value
    | _ -> None

let private parseNonNegativeInt64 (raw: string) =
    match Int64.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, value when value >= 0L -> Some value
    | _ -> None

let private environmentValue (name: string) =
    match Environment.GetEnvironmentVariable name with
    | null | "" -> None
    | value -> Some value

let private parse (argv: string[]) =
    let mutable endpointName = defaultEndpointName ()
    let mutable endpointSet = false
    let mutable idleTtlMinutes = DefaultIdleTtlMinutes
    let mutable idleTtlSet = false
    let mutable sessionTtlMinutes = DefaultSessionTtlMinutes
    let mutable sessionTtlSet = false
    let mutable oneshot = false
    let mutable poolSize = DefaultPoolSize
    let mutable poolSizeSet = false
    let mutable logPath = None
    let mutable preludePath = None
    let mutable noPrelude = false
    let mutable builtinPrelude = false
    let mutable index = 0
    let mutable valid = true
    while valid && index < argv.Length do
        match argv.[index] with
        | "--endpoint" when index + 1 < argv.Length ->
            endpointName <- argv.[index + 1]
            endpointSet <- true
            index <- index + 2
        | "--idle-ttl" when index + 1 < argv.Length ->
            match parseTtlMinutes argv.[index + 1] with
            | Some value ->
                idleTtlMinutes <- value
                idleTtlSet <- true
                index <- index + 2
            | None -> valid <- false
        | "--pool-size" when index + 1 < argv.Length ->
            match Int32.TryParse(argv.[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | true, value when value >= 0 ->
                poolSize <- value
                poolSizeSet <- true
                index <- index + 2
            | _ -> valid <- false
        | "--session-ttl" when index + 1 < argv.Length ->
            match parseTtlMinutes argv.[index + 1] with
            | Some value ->
                sessionTtlMinutes <- value
                sessionTtlSet <- true
                index <- index + 2
            | None -> valid <- false
        | "--oneshot" ->
            oneshot <- true
            index <- index + 1
        | "--prelude" when index + 1 < argv.Length ->
            preludePath <- Some argv.[index + 1]
            index <- index + 2
        | "--no-prelude" ->
            noPrelude <- true
            index <- index + 1
        | "--builtin-prelude" ->
            builtinPrelude <- true
            index <- index + 1
        | "--log" when index + 1 < argv.Length ->
            logPath <- Some argv.[index + 1]
            index <- index + 2
        | _ -> valid <- false
    if (not valid || ((if noPrelude then 1 else 0) + (if builtinPrelude then 1 else 0) + (if preludePath.IsSome then 1 else 0) > 1)) && argv.Length > 0 then
        Log.error logPath ("invalid arguments: " + String.Join(" ", argv))
        None
    else
        let envEndpoint =
            if endpointSet then
                endpointName
            else
                match Environment.GetEnvironmentVariable PipeEnvironmentVariable with
                | null | "" -> endpointName
                | value -> value
        let envTtl =
            if idleTtlSet then
                idleTtlMinutes
            else
                match Environment.GetEnvironmentVariable IdleTtlEnvironmentVariable with
                | null | "" -> idleTtlMinutes
                | value ->
                    match parseTtlMinutes value with
                    | Some parsed -> parsed
                    | None -> idleTtlMinutes
        let envPoolSize =
            if poolSizeSet then
                poolSize
            else
                match environmentValue PoolSizeEnvironmentVariable |> Option.bind parseNonNegativeInt with
                | Some parsed -> parsed
                | None -> poolSize
        let warmPolicy =
            if oneshot then
                WarmPoolPolicy.fixedDepth 1
            else
                WarmPoolPolicy.resolve
                    envPoolSize
                    (environmentValue WarmDepthEnvironmentVariable |> Option.bind parseNonNegativeInt)
                    (environmentValue MaxWarmDepthEnvironmentVariable |> Option.bind parseNonNegativeInt)
                    (environmentValue WarmDecayMillisecondsEnvironmentVariable
                     |> Option.bind parseNonNegativeInt64)
        let envSessionTtl =
            if sessionTtlSet then
                sessionTtlMinutes
            else
                match Environment.GetEnvironmentVariable SessionTtlEnvironmentVariable with
                | null | "" -> sessionTtlMinutes
                | value ->
                    match parseTtlMinutes value with
                    | Some parsed -> parsed
                    | None -> sessionTtlMinutes
        let envTrimIdle =
            match Environment.GetEnvironmentVariable TrimIdleEnvironmentVariable with
            | null | "" -> DefaultTrimIdleMinutes
            | value ->
                match Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture) with
                | true, parsed ->
                    match clampTrimIdleMinutes parsed with
                    | Some clamped -> clamped
                    | None -> DefaultTrimIdleMinutes
                | _ -> DefaultTrimIdleMinutes
        let configuredPrelude =
            if preludePath.IsSome then
                preludePath
            else
                configuredPreludePath ()
        let prelude =
            if noPrelude then
                Spec.Bare
            elif builtinPrelude then
                Spec.Builtin
            else
                match configuredPrelude |> Option.orElseWith userPreludePath with
                | Some path -> Spec.File(Path.GetFullPath path)
                | None -> Spec.Builtin

        Some
            { Endpoint = { Name = envEndpoint }
              IdleTtlMinutes = envTtl
              SessionTtlMinutes = envSessionTtl
              TrimIdleMinutes = envTrimIdle
              Oneshot = oneshot
              PoolSize = envPoolSize
              WarmPolicy = warmPolicy
              LogPath = logPath
              Prelude = prelude }

let private runDaemon (options: Options) (releaseOwnership: unit -> unit) =
    let serverOptions: Server.Options =
        { Endpoint = options.Endpoint
          IdleTtlMinutes = options.IdleTtlMinutes
          SessionTtlMinutes = options.SessionTtlMinutes
          TrimIdleMinutes = options.TrimIdleMinutes
          Oneshot = options.Oneshot
          PoolSize = options.PoolSize
          WarmPolicy = options.WarmPolicy
          LogPath = options.LogPath
          Prelude = options.Prelude }
    Server.run serverOptions (fun () -> createListener options.Endpoint) releaseOwnership

[<EntryPoint>]
let main argv =
    Log.initialize ()
    match parse argv with
    | None -> 1
    | Some options ->
        let canaryFailure =
            try
                RuntimeGuards.assertReflectionCanary ()
                None
            with ex ->
                Some ex.Message

        match canaryFailure with
        | Some message ->
            Log.error options.LogPath ("FCS reflection canary failed: " + message)
            1
        | None ->
            detachPosixSession ()
            Ambient.install ()
            initializeProcessCaches ()

            if options.Oneshot then
                runDaemon options ignore
            elif isWindows then
                let ownershipName = "Local\\fsion-endpoint-" + sanitizeName options.Endpoint.Name
                let ownership = new Semaphore(1, 1, ownershipName)
                let acquired = ownership.WaitOne(TimeSpan.FromMilliseconds 500.0)

                if not acquired then
                    ownership.Dispose()
                    Log.info options.LogPath "another fsiond owns this endpoint; exiting"
                    0
                else
                    let mutable released = 0

                    let release () =
                        if Interlocked.Exchange(&released, 1) = 0 then
                            try
                                ownership.Release() |> ignore
                            with _ ->
                                ()

                            try
                                ownership.Dispose()
                            with _ ->
                                ()

                    try
                        runDaemon options release
                    finally
                        release ()
            else
                match tryAcquireUnixEndpointLock options.Endpoint with
                | None ->
                    Log.info options.LogPath "another fsiond owns this endpoint; exiting"
                    0
                | Some releaseLock ->
                    try
                        let path = socketPath options.Endpoint
                        if File.Exists path then
                            try
                                File.Delete path
                            with _ ->
                                ()
                        runDaemon options releaseLock
                    finally
                        releaseLock ()
