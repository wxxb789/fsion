module Fsion.Harness.Tests.ProcTests

open System
open System.Diagnostics
open System.IO
open System.Text
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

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
        let script =
            "import sys\n"
            + "sys.stdout.write('O' * 200000)\n"
            + "sys.stderr.write('E' * 200000)\n"
            + "sys.stdout.flush()\n"
            + "sys.stderr.flush()\n"

        let python = if OperatingSystem.IsWindows() then "python" else "python3"
        let res = Proc.runCaptureBounded 4096 repositoryRoot [] (Some(TimeSpan.FromSeconds 30.0)) python [ "-c"; script ]
        Assert.Equal(0, res.ExitCode)
        Assert.True res.Truncated
        Assert.Contains("bytes elided", res.Stdout)
        Assert.Contains("bytes elided", res.Stderr)

    [<Fact>]
    member _.TimedOutChildTreeIsKilled() =
        use temp = new TempDirectory()
        let childPidFile = Path.Combine(temp.Path, "grandchild.pid")
        let python = if OperatingSystem.IsWindows() then "python" else "python3"

        let script =
            "import pathlib, subprocess, sys, time\n"
            + "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])\n"
            + "pathlib.Path(sys.argv[1]).write_text(str(p.pid), encoding='utf-8')\n"
            + "time.sleep(60)\n"

        let timedResult =
            Proc.tryRunCaptureBounded
                Proc.MaxCaptureBytes
                temp.Path
                []
                (Some(TimeSpan.FromSeconds 1.5))
                python
                [ "-c"; script; childPidFile ]

        Assert.True timedResult.TimedOut
        Assert.Equal(-1, timedResult.ExitCode)

        if File.Exists childPidFile then
            let grandchildPid = int (File.ReadAllText(childPidFile).Trim())
            let deadline = DateTime.UtcNow.AddSeconds 5.0
            let mutable stillAlive = true

            while stillAlive && DateTime.UtcNow < deadline do
                try
                    use p = Process.GetProcessById grandchildPid
                    stillAlive <- not p.HasExited
                    if stillAlive then System.Threading.Thread.Sleep 50
                with
                | :? ArgumentException -> stillAlive <- false
                | :? InvalidOperationException -> stillAlive <- false

            Assert.False(stillAlive, sprintf "grandchild process %d survived tryRunCaptureBounded timeout kill" grandchildPid)

        let childPidFile2 = Path.Combine(temp.Path, "grandchild2.pid")

        let ex =
            Assert.Throws<Exception>(fun () ->
                Proc.runCapture temp.Path [] (Some(TimeSpan.FromSeconds 1.5)) python [ "-c"; script; childPidFile2 ]
                |> ignore)

        Assert.Contains("timed out", ex.Message)

        if File.Exists childPidFile2 then
            let grandchildPid = int (File.ReadAllText(childPidFile2).Trim())
            let deadline = DateTime.UtcNow.AddSeconds 5.0
            let mutable stillAlive = true

            while stillAlive && DateTime.UtcNow < deadline do
                try
                    use p = Process.GetProcessById grandchildPid
                    stillAlive <- not p.HasExited
                    if stillAlive then System.Threading.Thread.Sleep 50
                with
                | :? ArgumentException -> stillAlive <- false
                | :? InvalidOperationException -> stillAlive <- false

            Assert.False(stillAlive, sprintf "grandchild process %d survived process-tree timeout kill" grandchildPid)
