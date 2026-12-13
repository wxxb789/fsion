module Fsion.Tests.SessionTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Xunit.Abstractions
open Fsion.Tests.TestInfra
open Fsiond.ProcessStateGate
open Fsiond.RuntimeGuards
open Fsiond.SessionLifecycle

type SessionTests(output: ITestOutputHelper) =
    [<Fact>]
    member _.``named sessions preserve bindings across turns and stay isolated from stateless and other ids`` () =
        withContext "session-continuity" (fun context directory ->
            let define = context.Run([ "--session"; "alpha"; "-e"; "let data = [1 .. 1000]" ], timeoutMs = 120000)
            Assert.Equal(0, define.ExitCode)
            let daemonPid = context.DaemonPid()
            Assert.True(daemonPid.IsSome, "daemon was not reported as running")

            let second =
                context.Run([ "--session"; "alpha"; "-e"; "printfn \"%d\" (List.sum data)" ], timeoutMs = 60000)

            Assert.Equal(0, second.ExitCode)
            Assert.Equal("500500" + Environment.NewLine, second.Stdout)

            writeFile (Path.Combine(directory, "sub")) "only_in_sub.fsx" ("printfn \"sub\"" + Environment.NewLine)

            let changeDir =
                context.Run([ "--session"; "alpha"; "-e"; "#cd \"sub\"" ], timeoutMs = 60000)

            Assert.Equal(0, changeDir.ExitCode)

            let escapedLoad =
                context.Run([ "--session"; "alpha"; "-e"; "#load \"only_in_sub.fsx\"" ], timeoutMs = 60000)

            Assert.Equal(1, escapedLoad.ExitCode)
            Assert.Contains("FS0078", escapedLoad.Stderr)

            let stateless = context.Run([ "-e"; "printfn \"%d\" (List.sum data)" ], timeoutMs = 60000)
            Assert.Equal(1, stateless.ExitCode)
            Assert.Contains("FS0039", stateless.Stderr)

            let other = context.Run([ "--session"; "beta"; "-e"; "printfn \"%d\" (List.sum data)" ], timeoutMs = 60000)
            Assert.Equal(1, other.ExitCode)
            Assert.Contains("FS0039", other.Stderr)

            Assert.Equal(daemonPid, context.DaemonPid()))

    [<Fact>]
    member _.``session reset discards old bindings and keeps the recreated session usable`` () =
        withContext "session-reset" (fun context _ ->
            let define = context.Run([ "--session"; "alpha"; "-e"; "let data = 41" ], timeoutMs = 120000)
            Assert.Equal(0, define.ExitCode)

            let reset =
                context.Run(
                    [ "--session"; "alpha"; "--reset"; "-e"; "let fresh = 7\nprintfn \"%d\" fresh" ],
                    timeoutMs = 60000
                )

            Assert.Equal(0, reset.ExitCode)
            Assert.Equal("7" + Environment.NewLine, reset.Stdout)

            let gone = context.Run([ "--session"; "alpha"; "-e"; "printfn \"%d\" data" ], timeoutMs = 60000)
            Assert.Equal(1, gone.ExitCode)
            Assert.Contains("FS0039", gone.Stderr)

            let kept = context.Run([ "--session"; "alpha"; "-e"; "printfn \"%d\" fresh" ], timeoutMs = 60000)
            Assert.Equal(0, kept.ExitCode)
            Assert.Equal("7" + Environment.NewLine, kept.Stdout))

    [<Fact>]
    member _.``session idle ttl evicts and unloads the abandoned named session`` () =
        withContext "session-ttl" (fun context _ ->
            let warmup = context.Run([ "--session-ttl"; "0.05"; "warmup" ], timeoutMs = 120000)
            Assert.Equal(0, warmup.ExitCode)

            let define = context.Run([ "--session"; "alpha"; "-e"; "let data = [1 .. 1000]" ], timeoutMs = 60000)
            Assert.Equal(0, define.ExitCode)

            let first =
                context.Metrics(30000)
                |> Option.defaultWith (fun () -> failwith "fsiond did not answer GetMetrics")

            Assert.Equal(1, first.NamedSessions)

            let deadline = DateTime.UtcNow.AddSeconds(60.0)
            let mutable named = first.NamedSessions

            while named > 0 && DateTime.UtcNow < deadline do
                Thread.Sleep 500

                match context.Metrics 30000 with
                | Some metrics -> named <- metrics.NamedSessions
                | None -> ()

            Assert.Equal(0, named)

            Thread.Sleep 1000

            let settleDeadline = DateTime.UtcNow.AddSeconds(60.0)

            let mutable settled =
                context.Metrics(30000)
                |> Option.defaultWith (fun () -> failwith "fsiond did not answer GetMetrics")

            // The evicted session's collectible assembly unloads through the cleanup queue and the
            // pool must refill to the warm watermark before the exact assembly census is meaningful.
            while settled.ScriptAssemblies <> settled.PoolTarget && DateTime.UtcNow < settleDeadline do
                Thread.Sleep 500

                match context.Metrics 30000 with
                | Some metrics -> settled <- metrics
                | None -> ()

            output.WriteLine(
                "named sessions after ttl: "
                + string settled.NamedSessions
                + ", scriptAssemblies="
                + string settled.ScriptAssemblies
                + ", poolTarget="
                + string settled.PoolTarget
                + ", aliveDisposedSessions="
                + string settled.AliveDisposedSessions
            )

            Assert.Equal(0, settled.NamedSessions)
            Assert.Equal(0, settled.AliveDisposedSessions)
            Assert.Equal(settled.PoolTarget, settled.ScriptAssemblies)

            let gone =
                context.Run([ "--session"; "alpha"; "-e"; "printfn \"%d\" (List.sum data)" ], timeoutMs = 60000)

            Assert.Equal(1, gone.ExitCode)
            Assert.Contains("FS0039", gone.Stderr))

    [<Fact>]
    member _.``concurrent tombstone writes and TTL or delete empty-dir pruning never drop a written tombstone`` () =
        let endpointName = "fsion-tombstone-race-" + Guid.NewGuid().ToString("N")
        let processState = ProcessStateGate(endpointName)
        use creationGate = new SemaphoreSlim(1, 1)
        let cleaner =
            SessionCleaner(creationGate, processState, captureGlobalState(), (fun () -> true), 0.0, ignore)
        let errors = System.Collections.Concurrent.ConcurrentQueue<string>()
        try
            let store = NamedSessionStore(endpointName, "gen-live", 1.0, cleaner, captureGlobalState(), ignore, errors.Enqueue)
            let rounds = 150
            use start = new Barrier(3)
            let writer =
                Task.Run(fun () ->
                    start.SignalAndWait()
                    for i in 1 .. rounds do
                        let id = sprintf "writer-%d" i
                        store.WriteTombstone id
                        store.DeleteTombstone id)
            let sweeper =
                Task.Run(fun () ->
                    start.SignalAndWait()
                    for i in 1 .. rounds do
                        let id = sprintf "sweep-%d" i
                        match store.Acquire(id, (fun () -> 5000), CancellationToken.None) with
                        | None -> failwith "could not acquire sweep session"
                        | Some entry ->
                            store.WriteTombstone id
                            entry.LastUsedMs <- Environment.TickCount64 - 120000L
                            entry.Gate.Release() |> ignore
                        store.SweepExpired())
            let survivor =
                Task.Run(fun () ->
                    start.SignalAndWait()
                    for i in 1 .. rounds do
                        store.WriteTombstone(sprintf "survivor-%d" i))
            Task.WaitAll([| writer; sweeper; survivor |])
            Assert.Empty(errors)
            let nextGen = NamedSessionStore(endpointName, "gen-next", 1.0, cleaner, captureGlobalState(), ignore, errors.Enqueue)
            for i in 1 .. rounds do
                Assert.True(
                    nextGen.IsGenerationLostBeforeAcquire(sprintf "survivor-%d" i, false),
                    sprintf "survivor-%d lost its tombstone during concurrent directory pruning" i
                )
            store.ClearEndpointTombstones()
        finally
            processState.AbortWedged()
            cleaner.DrainBlocking()
            tryDeleteEndpointTombstones endpointName
