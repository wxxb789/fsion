module Fsion.Harness.Tests.ProcTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

// `dotnet fsi` is the portable child process: it is always present wherever the harness runs.
let private writeScript (directory: string) (name: string) (lines: string list) : string =
    let path = Path.Combine(directory, name)
    File.WriteAllText(path, String.Join("\n", lines) + "\n")
    path

// A shell child that starts a long-lived grandchild sharing its stdout, records the grandchild
// pid, then sleeps; shells start in well under a second even on a loaded host.
let private spawnTreeCommand (pidFile: string) : string * string list =
    if OperatingSystem.IsWindows() then
        "powershell",
        [ "-NoProfile"
          "-NonInteractive"
          "-Command"
          "$p = Start-Process -FilePath ping -ArgumentList '-n','120','127.0.0.1' -NoNewWindow -PassThru; "
          + sprintf "[IO.File]::WriteAllText('%s', [string]$p.Id); Start-Sleep -Seconds 60" (pidFile.Replace("'", "''")) ]
    else
        "sh", [ "-c"; "sleep 120 & echo $! > \"$0\"; sleep 60"; pidFile ]

let private childTimeout = TimeSpan.FromSeconds 10.0

type BoundedCaptureTests() =
    [<Fact>]
    member _.StreamWithinBudgetIsNotTruncated() =
        let payload = "hello-world\nline-two\n"
        use ms = new MemoryStream(Encoding.UTF8.GetBytes payload)
        let text, truncated = (Proc.readBoundedStreamAsync 1024 ms).GetAwaiter().GetResult()
        Assert.False truncated
        Assert.Equal(payload, text)

    [<Fact>]
    member _.OversizedStreamKeepsHeadAndTailWithElisionMarker() =
        let head = String('A', 400)
        let middle = String('M', 500)
        let tail = String('Z', 400)
        let payload = head + middle + tail
        use ms = new MemoryStream(Encoding.UTF8.GetBytes payload)
        let text, truncated = (Proc.readBoundedStreamAsync 200 ms).GetAwaiter().GetResult()
        Assert.True truncated
        Assert.StartsWith(String('A', 100), text)
        Assert.EndsWith(String('Z', 100), text)
        Assert.Contains("[... 1100 bytes elided ...]", text)

    [<Fact>]
    member _.ConcurrentStdoutAndStderrCaptureDoesNotDeadlockAndBoundsLargeOutput() =
        use temp = new TempDirectory()

        let script =
            writeScript
                temp.Path
                "flood.fsx"
                [ "System.Console.Out.Write(System.String('O', 200000))"
                  "System.Console.Error.Write(System.String('E', 200000))" ]

        let res = Proc.runCaptureBounded 4096 temp.Path [] (Some(TimeSpan.FromSeconds 60.0)) "dotnet" [ "fsi"; script ]
        Assert.Equal(0, res.ExitCode)
        Assert.True res.Truncated
        Assert.Contains("bytes elided", res.Stdout)
        Assert.Contains("bytes elided", res.Stderr)

    [<Fact>]
    member _.TimedOutChildTreeIsKilled() =
        use temp = new TempDirectory()
        let structuredPidFile = Path.Combine(temp.Path, "grandchild.pid")
        let throwingPidFile = Path.Combine(temp.Path, "grandchild2.pid")

        let structured =
            Task.Run(fun () ->
                let executable, arguments = spawnTreeCommand structuredPidFile
                Proc.tryRunCaptureBounded Proc.MaxCaptureBytes temp.Path [] (Some childTimeout) executable arguments)

        let throwing =
            Task.Run(fun () ->
                let executable, arguments = spawnTreeCommand throwingPidFile
                Assert.Throws<Exception>(fun () ->
                    Proc.runCapture temp.Path [] (Some childTimeout) executable arguments |> ignore))

        let timedResult = structured.GetAwaiter().GetResult()
        Assert.True timedResult.TimedOut
        Assert.Equal(-1, timedResult.ExitCode)
        Assert.Contains("timed out", throwing.GetAwaiter().GetResult().Message)

        for pidFile in [ structuredPidFile; throwingPidFile ] do
            Assert.True(File.Exists pidFile, "the child script did not spawn its grandchild before the timeout")
            let grandchildPid = int (File.ReadAllText(pidFile).Trim())
            let deadline = DateTime.UtcNow.AddSeconds 5.0
            let mutable stillAlive = true

            while stillAlive && DateTime.UtcNow < deadline do
                try
                    use p = Process.GetProcessById grandchildPid
                    stillAlive <- not p.HasExited
                    if stillAlive then Thread.Sleep 50
                with
                | :? ArgumentException -> stillAlive <- false
                | :? InvalidOperationException -> stillAlive <- false

            Assert.False(stillAlive, sprintf "grandchild process %d survived the timeout tree kill" grandchildPid)
