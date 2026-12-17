namespace Fsion.Harness

module Proc =

    // Every child is started from an argv array (never a shell string). Captured
    // children get MSBuild node-reuse guards, read stdout/stderr concurrently with
    // bounded head+tail retention (MAX_CAPTURE_BYTES), and on timeout kill the
    // entire process tree before draining pipes with a hard bound.

    open System
    open System.Diagnostics
    open System.IO
    open System.Text
    open System.Threading
    open System.Threading.Tasks

    [<Literal>]
    let MaxCaptureBytes = 1048576

    let private defaultCaptureTimeout = TimeSpan.FromSeconds 120.0
    let private pipeDrainTimeout = TimeSpan.FromSeconds 5.0
    let private utf8 = UTF8Encoding(false)

    type ProcessResult =
        { ExitCode: int
          Stdout: string
          Stderr: string
          TimedOut: bool
          Truncated: bool }

    let combined (result: ProcessResult) : string =
        Output.combined result.Stdout result.Stderr

    /// Read a stream asynchronously with bounded head+tail byte capture so a chatty
    /// child cannot exhaust memory or block on an unread pipe buffer.
    let readBoundedStreamAsync (maxBytes: int) (stream: Stream) : Task<string * bool> =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "maxBytes must be positive"

        task {
            let headBudget = maxBytes / 2
            let tailBudget = maxBytes - headBudget
            use headStream = new MemoryStream(min headBudget 4096)
            let tailRing = Array.zeroCreate<byte> tailBudget
            let mutable tailPos = 0
            let mutable tailCount = 0
            let mutable totalBytes = 0L
            let buffer = Array.zeroCreate<byte> 8192
            let mutable keepReading = true

            while keepReading do
                let! read = stream.ReadAsync(buffer, 0, buffer.Length)

                if read = 0 then
                    keepReading <- false
                else
                    totalBytes <- totalBytes + int64 read
                    let mutable offset = 0

                    if headStream.Length < int64 headBudget then
                        let take = min read (headBudget - int headStream.Length)
                        headStream.Write(buffer, 0, take)
                        offset <- take

                    let remaining = read - offset

                    if remaining > 0 && tailBudget > 0 then
                        if remaining >= tailBudget then
                            Buffer.BlockCopy(buffer, offset + remaining - tailBudget, tailRing, 0, tailBudget)
                            tailPos <- 0
                            tailCount <- tailBudget
                        else
                            let firstPart = min remaining (tailBudget - tailPos)
                            Buffer.BlockCopy(buffer, offset, tailRing, tailPos, firstPart)

                            if remaining > firstPart then
                                Buffer.BlockCopy(buffer, offset + firstPart, tailRing, 0, remaining - firstPart)

                            tailPos <- (tailPos + remaining) % tailBudget
                            tailCount <- min tailBudget (tailCount + remaining)

            if totalBytes <= int64 maxBytes then
                let total = int totalBytes
                let combinedBytes = Array.zeroCreate<byte> total
                let headBytes = headStream.ToArray()
                Buffer.BlockCopy(headBytes, 0, combinedBytes, 0, headBytes.Length)

                if tailCount > 0 then
                    let start = (tailPos - tailCount + tailBudget) % tailBudget
                    let firstLen = min tailCount (tailBudget - start)
                    Buffer.BlockCopy(tailRing, start, combinedBytes, headBytes.Length, firstLen)

                    if tailCount > firstLen then
                        Buffer.BlockCopy(tailRing, 0, combinedBytes, headBytes.Length + firstLen, tailCount - firstLen)

                return utf8.GetString(combinedBytes), false
            else
                let tailBytes = Array.zeroCreate<byte> tailCount

                if tailCount > 0 then
                    let start = (tailPos - tailCount + tailBudget) % tailBudget
                    let firstLen = min tailCount (tailBudget - start)
                    Buffer.BlockCopy(tailRing, start, tailBytes, 0, firstLen)

                    if tailCount > firstLen then
                        Buffer.BlockCopy(tailRing, 0, tailBytes, firstLen, tailCount - firstLen)

                let headText = utf8.GetString(headStream.ToArray())
                let tailText = utf8.GetString(tailBytes)
                let elided = totalBytes - int64 headStream.Length - int64 tailCount
                let marker = sprintf "\n[... %d bytes elided ...]\n" elided
                return headText + marker + tailText, true
        }

    let private startInfo
        (executable: string)
        (arguments: string list)
        (workingDirectory: string)
        (redirect: bool)
        (environment: (string * string option) list)
        : ProcessStartInfo =
        let guarded = MsBuild.argumentsFor executable arguments
        let info = ProcessStartInfo executable
        info.UseShellExecute <- false
        info.WorkingDirectory <- workingDirectory

        if redirect then
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true

        for argument in guarded do
            info.ArgumentList.Add argument

        for key, value in environment do
            match value with
            | Some text -> info.Environment.[key] <- text
            | None -> info.Environment.Remove key |> ignore

        for key, value in MsBuild.listEnvironmentFor executable guarded [] do
            info.Environment.[key] <- value

        info

    /// Run a child with its output streamed to this process.
    let runStreaming (workingDirectory: string) (executable: string) (arguments: string list) : int =
        // fsiond has no inherited OS std handles (detached spawn), so a waiting
        // child would write into a void. Redirect and pump through Console.Out/Error,
        // which Ambient maps to the run's writers; a real console keeps inheritance.
        let redirect = Console.IsOutputRedirected || Console.IsErrorRedirected
        let info = startInfo executable arguments workingDirectory redirect []
        use proc = new Process()
        proc.StartInfo <- info
        if not (proc.Start()) then failwithf "failed to start %s" executable
        let mutable pumps: Task[] = [||]
        let mutable cleanup: unit -> unit = ignore

        if redirect then
            let pump (reader: StreamReader) (writer: TextWriter) =
                task {
                    let buffer = Array.zeroCreate<char> 4096
                    let mutable running = true

                    while running do
                        let! read = reader.ReadAsync(buffer, 0, buffer.Length)

                        if read = 0 then
                            running <- false
                        else
                            writer.Write(buffer, 0, read)
                            writer.Flush()
                }

            let stdoutReader = new StreamReader(proc.StandardOutput.BaseStream, utf8)
            let stderrReader = new StreamReader(proc.StandardError.BaseStream, utf8)
            cleanup <- fun () ->
                stdoutReader.Dispose()
                stderrReader.Dispose()
            pumps <-
                [| Task.Run(fun () -> (pump stdoutReader Console.Out) :> Task)
                   Task.Run(fun () -> (pump stderrReader Console.Error) :> Task) |]

        try
            proc.WaitForExit()

            if redirect then
                try
                    Task.WaitAll(pumps, pipeDrainTimeout) |> ignore
                with _ ->
                    ()

            proc.ExitCode
        finally
            cleanup ()


    let private waitForExitResponsive (proc: Process) (timeout: TimeSpan option) : bool =
        match timeout with
        | None ->
            proc.WaitForExitAsync().GetAwaiter().GetResult()
            true
        | Some limit ->
            let effective = if limit <= TimeSpan.Zero then TimeSpan.FromMilliseconds 1.0 else limit
            use cts = new CancellationTokenSource(effective)

            try
                proc.WaitForExitAsync(cts.Token).GetAwaiter().GetResult()
                true
            with
            | :? OperationCanceledException -> proc.HasExited

    let private drainCaptured (task: Task<string * bool>) : string * bool =
        if task.IsCompletedSuccessfully then
            task.GetAwaiter().GetResult()
        else
            "", false

    /// Run a child with bounded async stdout/stderr capture, returning a structured
    /// ProcessResult (including `TimedOut = true` when the deadline expires and
    /// the entire process tree is killed).
    let tryRunCaptureBounded
        (maxCaptureBytes: int)
        (workingDirectory: string)
        (environment: (string * string option) list)
        (timeout: TimeSpan option)
        (executable: string)
        (arguments: string list)
        : ProcessResult =
        let info = startInfo executable arguments workingDirectory true environment
        use proc = new Process()
        proc.StartInfo <- info
        if not (proc.Start()) then failwithf "failed to start %s" executable
        let stdoutTask = readBoundedStreamAsync maxCaptureBytes proc.StandardOutput.BaseStream
        let stderrTask = readBoundedStreamAsync maxCaptureBytes proc.StandardError.BaseStream
        let exitedInTime = waitForExitResponsive proc timeout

        if not exitedInTime then
            try proc.Kill true with _ -> ()
            try Task.WaitAll([| stdoutTask :> Task; stderrTask :> Task |], pipeDrainTimeout) |> ignore with _ -> ()
            try proc.WaitForExit 5000 |> ignore with _ -> ()
            let stdout, outTrunc = drainCaptured stdoutTask
            let stderr, errTrunc = drainCaptured stderrTask

            { ExitCode = -1
              Stdout = stdout
              Stderr = stderr
              TimedOut = true
              Truncated = outTrunc || errTrunc }
        else
            let drained =
                try Task.WaitAll([| stdoutTask :> Task; stderrTask :> Task |], pipeDrainTimeout)
                with _ -> false

            if not drained then
                try proc.Kill true with _ -> ()

            let stdout, outTrunc = drainCaptured stdoutTask
            let stderr, errTrunc = drainCaptured stderrTask

            { ExitCode = proc.ExitCode
              Stdout = stdout
              Stderr = stderr
              TimedOut = false
              Truncated = outTrunc || errTrunc }

    /// Run a child with bounded async stdout/stderr capture. On timeout, kills
    /// the entire process tree, drains pipes with a hard bound, and throws.
    let runCaptureBounded
        (maxCaptureBytes: int)
        (workingDirectory: string)
        (environment: (string * string option) list)
        (timeout: TimeSpan option)
        (executable: string)
        (arguments: string list)
        : ProcessResult =
        let result = tryRunCaptureBounded maxCaptureBytes workingDirectory environment timeout executable arguments

        if result.TimedOut then
            let secs = timeout |> Option.map (fun t -> t.TotalSeconds) |> Option.defaultValue 0.0
            let partial = result.Stdout.Trim()
            let suffix = if String.IsNullOrEmpty partial then "" else ": " + partial
            failwithf "%s timed out after %.1f seconds%s" executable secs suffix
        else
            result

    /// Run a child with stdout and stderr captured up to MaxCaptureBytes per stream.
    let runCapture
        (workingDirectory: string)
        (environment: (string * string option) list)
        (timeout: TimeSpan option)
        (executable: string)
        (arguments: string list)
        : ProcessResult =
        runCaptureBounded MaxCaptureBytes workingDirectory environment timeout executable arguments

    /// Capturing run with no environment override and the default timeout.
    let runCaptureIn (workingDirectory: string) (executable: string) (arguments: string list) : ProcessResult =
        runCapture workingDirectory [] (Some defaultCaptureTimeout) executable arguments

    /// Run a child with its output streamed, failing on a non-zero exit code.
    let runChecked (label: string) (workingDirectory: string) (executable: string) (arguments: string list) : unit =
        printfn ""
        printfn "==> %s" label
        let exitCode = runStreaming workingDirectory executable arguments

        if exitCode <> 0 then
            failwithf "%s exited with code %d" label exitCode
