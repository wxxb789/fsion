namespace Fsion.Harness

module Proc =

    // Every child is started from an argv array (never a shell string). Captured
    // children get MSBuild node-reuse guards, and a timed-out child is killed
    // together with its tree before the pipes are drained with a hard bound.

    open System
    open System.Diagnostics
    open System.Text
    open System.Threading.Tasks

    let private defaultCaptureTimeout = TimeSpan.FromSeconds 120.0
    let private pipeDrainTimeout = TimeSpan.FromSeconds 5.0

    type ProcessResult =
        { ExitCode: int
          Stdout: string
          Stderr: string }

    let combined (result: ProcessResult) : string =
        Output.combined result.Stdout result.Stderr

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
            info.StandardOutputEncoding <- Encoding.UTF8
            info.StandardErrorEncoding <- Encoding.UTF8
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
        let info = startInfo executable arguments workingDirectory false []
        use proc = new Process()
        proc.StartInfo <- info
        if not (proc.Start()) then failwithf "failed to start %s" executable
        proc.WaitForExit()
        proc.ExitCode

    /// Run a child with stdout and stderr captured. A timeout kills the process
    /// tree and bounds the pipe drain so a surviving grandchild cannot hang it.
    let runCapture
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
        let stdoutTask = proc.StandardOutput.ReadToEndAsync()
        let stderrTask = proc.StandardError.ReadToEndAsync()
        let outcome =
            match timeout with
            | None ->
                proc.WaitForExit()
                Ok()
            | Some limit ->
                if proc.WaitForExit(int limit.TotalMilliseconds) then
                    Ok()
                else
                    try proc.Kill true with _ -> ()
                    try Task.WaitAll([| stdoutTask :> Task; stderrTask :> Task |], pipeDrainTimeout) |> ignore with _ -> ()
                    try proc.WaitForExit 5000 |> ignore with _ -> ()
                    Error limit
        match outcome with
        | Error limit ->
            let partial = if stdoutTask.IsCompleted then stdoutTask.Result.Trim() else ""
            let suffix = if String.IsNullOrEmpty partial then "" else ": " + partial
            failwithf "%s timed out after %d seconds%s" executable (int limit.TotalSeconds) suffix
        | Ok() ->
            let stdout = stdoutTask.GetAwaiter().GetResult()
            let stderr = stderrTask.GetAwaiter().GetResult()
            { ExitCode = proc.ExitCode
              Stdout = stdout
              Stderr = stderr }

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
