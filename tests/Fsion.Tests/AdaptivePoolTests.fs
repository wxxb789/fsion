module Fsion.Tests.AdaptivePoolTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Xunit
open Fsion.Protocol
open Fsion.Tests.TestInfra
open Fsiond.Prelude
open Fsiond.ProcessStateGate
open Fsiond.RuntimeGuards
open Fsiond.SessionLifecycle
open Fsiond.SessionPool

let private waitFor (timeoutMs: int) (condition: unit -> bool) =
    let deadline = Environment.TickCount64 + int64 timeoutMs
    let mutable met = condition ()

    while not met && Environment.TickCount64 < deadline do
        Thread.Sleep 25
        met <- condition ()

    Assert.True(met, "condition was not met within " + string timeoutMs + " ms")

let private statusJson (context: FsionContext) (environment: (string * string) list) : JsonDocument =
    let result = context.Run([ "daemon"; "status"; "--json" ], timeoutMs = 30000, extraEnv = environment)
    Assert.True(result.ExitCode = 0, result.Stderr)
    JsonDocument.Parse result.Stdout

[<Collection("Serial")>]
type AdaptivePoolUnitTests() =
    [<Fact>]
    member _.``burst contention scales adaptive target within max and later claims stay warm`` () =
        let endpoint = "fsion-adaptive-unit-" + Guid.NewGuid().ToString("N")
        use creationGate = new SemaphoreSlim(1, 1)
        let processState = ProcessStateGate(endpoint)
        let cleaner =
            SessionCleaner(creationGate, processState, captureGlobalState(), (fun () -> true), 0.0, ignore)

        let policy =
            { MinDepth = 1
              MaxDepth = 3
              IdleDecayMs = 0L }

        let pool =
            SessionPool(Spec.Builtin, false, None, creationGate, processState, cleaner, ref 0, ignore, policy)

        pool.StartBackgroundReplenisher()

        try
            waitFor 60000 (fun () -> pool.PoolCount() = 1 && pool.TargetPoolSize = 1)

            let entered =
                processState.Enter(
                    Directory.GetCurrentDirectory(),
                    environmentSnapshot (),
                    false,
                    Timeout.Infinite,
                    CancellationToken.None
                )

            Assert.True entered

            let mutable claimedForCleanup = []

            try
                let first = pool.Claim(Spec.Builtin, CancellationToken.None)
                claimedForCleanup <- first :: claimedForCleanup
                Assert.Equal(0, pool.ColdClaims)

                let contenders =
                    [| for _ in 1 .. 3 -> Task.Run(fun () -> pool.Claim(Spec.Builtin, CancellationToken.None)) |]

                waitFor 60000 (fun () -> pool.TargetPoolSize = 3)

                for task in contenders do
                    claimedForCleanup <- task.GetAwaiter().GetResult() :: claimedForCleanup
            finally
                processState.Exit()

            waitFor 60000 (fun () -> pool.PoolCount() = 3)
            Assert.Equal(3, pool.TargetPoolSize)

            let coldBefore = pool.ColdClaims

            let warmBurst =
                [| for _ in 1 .. 3 -> Task.Run(fun () -> pool.Claim(Spec.Builtin, CancellationToken.None)) |]
                |> Array.map (fun task -> task.GetAwaiter().GetResult())

            Assert.Equal(coldBefore, pool.ColdClaims)

            for claimed in claimedForCleanup do
                cleaner.Release claimed

            for claimed in warmBurst do
                cleaner.Release claimed
        finally
            processState.AbortWedged()
            cleaner.DrainBlocking()

    [<Fact>]
    member _.``idle decay returns adaptive target and warm count to min depth`` () =
        let endpoint = "fsion-adaptive-decay-unit-" + Guid.NewGuid().ToString("N")
        use creationGate = new SemaphoreSlim(1, 1)
        let processState = ProcessStateGate(endpoint)
        let cleaner =
            SessionCleaner(creationGate, processState, captureGlobalState(), (fun () -> true), 0.0, ignore)

        let policy =
            { MinDepth = 1
              MaxDepth = 3
              IdleDecayMs = 150L }

        let pool =
            SessionPool(Spec.Builtin, false, None, creationGate, processState, cleaner, ref 0, ignore, policy)

        pool.StartBackgroundReplenisher()

        try
            pool.EnsureWarm Spec.Builtin
            Assert.Equal(3, pool.TargetPoolSize)
            Assert.Equal(3, pool.PoolCount())

            waitFor 30000 (fun () -> pool.TargetPoolSize = 1 && pool.PoolCount() = 1)
            cleaner.DrainBlocking()
            Assert.Equal(0, cleaner.AliveDisposedCount())
        finally
            processState.AbortWedged()
            cleaner.DrainBlocking()

    [<Fact>]
    member _.``warm policy caps env overrides within configured pool size`` () =
        let pinned = WarmPoolPolicy.resolve 3 (Some 9) (Some 2) None
        Assert.Equal(3, pinned.MinDepth)
        Assert.Equal(3, pinned.MaxDepth)
        Assert.False(pinned.Adaptive)
        Assert.Equal(0L, pinned.IdleDecayMs)

        let maxCapped = WarmPoolPolicy.resolve 3 None (Some 9) (Some 500L)
        Assert.Equal(1, maxCapped.MinDepth)
        Assert.Equal(3, maxCapped.MaxDepth)
        Assert.True(maxCapped.Adaptive)
        Assert.Equal(500L, maxCapped.IdleDecayMs)

        let disabled = WarmPoolPolicy.resolve 0 (Some 2) (Some 4) (Some 100L)
        Assert.Equal(0, disabled.MinDepth)
        Assert.Equal(0, disabled.MaxDepth)
        Assert.False(disabled.Adaptive)

        let zeroMax = WarmPoolPolicy.resolve 4 None (Some 0) None
        Assert.Equal(0, zeroMax.MinDepth)
        Assert.Equal(0, zeroMax.MaxDepth)
        Assert.False(zeroMax.Adaptive)
        Assert.Equal(DefaultWarmDecayMs, zeroMax.IdleDecayMs)

type AdaptivePoolBlackBoxTests() =
    [<Fact>]
    member _.``burst contention scales warm target and a subsequent burst has no cold claims`` () =
        withContext "adaptive-burst" (fun context directory ->
            let env = [ "FSION_MAX_WARM_DEPTH", "2"; "FSION_WARM_DECAY_MS", "0" ]
            let started = context.Run([ "daemon"; "start" ], timeoutMs = 60000, extraEnv = env)
            Assert.True(started.ExitCode = 0, started.Stderr)

            let initial = context.MetricsOrFail(60000)
            Assert.Equal(1, initial.PoolTarget)
            Assert.Equal(1, initial.PoolWarm)

            use initialStatus = statusJson context env

            Assert.Equal(1, initialStatus.RootElement.GetProperty("warmTarget").GetInt32())
            Assert.Equal(2, initialStatus.RootElement.GetProperty("warmMax").GetInt32())
            Assert.Equal(4, initialStatus.RootElement.GetProperty("poolSize").GetInt32())

            let entered = Path.Combine(directory, "holder-entered.txt")
            let release = Path.Combine(directory, "holder-release.txt")
            let holderCode =
                sprintf
                    "System.IO.File.WriteAllText(@\"%s\", \"1\")\nwhile not (System.IO.File.Exists(@\"%s\")) do System.Threading.Thread.Sleep 20\nSystem.Console.Write(\"A\")"
                    entered
                    release

            let holder = Task.Run(fun () -> context.Run([ "-e"; holderCode ], timeoutMs = 60000, extraEnv = env))
            waitFor 30000 (fun () -> File.Exists entered)

            let contender = context.Run([ "-e"; "System.Console.Write(\"B\")" ], timeoutMs = 60000, extraEnv = env)
            Assert.True(contender.ExitCode = 0, contender.Stderr)
            Assert.Equal("B", contender.Stdout)

            File.WriteAllText(release, "go")
            let holderResult = holder.GetAwaiter().GetResult()
            Assert.True(holderResult.ExitCode = 0, holderResult.Stderr)
            Assert.Equal("A", holderResult.Stdout)

            let scaled = context.MetricsOrFail(60000)
            Assert.Equal(2, scaled.PoolTarget)
            Assert.Equal(2, scaled.PoolWarm)

            use scaledStatus = statusJson context env
            Assert.Equal(2, scaledStatus.RootElement.GetProperty("warmTarget").GetInt32())
            Assert.Equal(2, scaledStatus.RootElement.GetProperty("warmMax").GetInt32())

            let coldBefore = scaled.ColdClaims

            let burst =
                [| for tag in [ "C"; "D" ] ->
                       Task.Run(fun () ->
                           context.Run(
                               [ "-e"; sprintf "System.Threading.Thread.Sleep 300\nSystem.Console.Write(\"%s\")" tag ],
                               timeoutMs = 60000,
                               extraEnv = env
                           )) |]

            for tag, task in List.zip [ "C"; "D" ] (Array.toList burst) do
                let result = task.GetAwaiter().GetResult()
                Assert.True(result.ExitCode = 0, result.Stderr)
                Assert.Equal(tag, result.Stdout)

            let after = context.MetricsOrFail(60000)
            Assert.Equal(coldBefore, after.ColdClaims)
            Assert.Equal(2, after.PoolTarget)
            Assert.Equal(2, after.PoolWarm))

    [<Fact>]
    member _.``idle decay returns warm target count and script assemblies to baseline`` () =
        withContext "adaptive-decay" (fun context _ ->
            let env = [ "FSION_WARM_DECAY_MS", "4000" ]
            let warm = context.Run([ "warmup" ], timeoutMs = 120000, extraEnv = env)
            Assert.True(warm.ExitCode = 0, warm.Stderr)

            use warmStatus = statusJson context env
            Assert.Equal(4, warmStatus.RootElement.GetProperty("warmTarget").GetInt32())
            Assert.Equal(4, warmStatus.RootElement.GetProperty("warmMax").GetInt32())

            let waitForDecay () =
                let deadline = Environment.TickCount64 + 30000L
                let mutable decayed = false

                while not decayed && Environment.TickCount64 < deadline do
                    use status = statusJson context env
                    decayed <- status.RootElement.GetProperty("warmTarget").GetInt32() = 1

                    if not decayed then
                        Thread.Sleep 100

                Assert.True(decayed, "warmTarget did not decay to 1 within 30000 ms")

            waitForDecay ()

            let decayed = context.MetricsOrFail(60000)
            Assert.Equal(1, decayed.PoolTarget)
            Assert.Equal(1, decayed.PoolWarm)
            Assert.Equal(0, decayed.AliveDisposedSessions)
            Assert.True(
                decayed.ScriptAssemblies <= 1,
                "extra script assemblies stayed loaded after idle decay: " + string decayed.ScriptAssemblies
            )

            use decayedStatus = statusJson context env
            Assert.Equal(1, decayedStatus.RootElement.GetProperty("warmTarget").GetInt32())
            Assert.Equal(4, decayedStatus.RootElement.GetProperty("warmMax").GetInt32()))

    [<Fact>]
    member _.``explicit FSION_WARM_DEPTH pins fixed depth and zero disables warm pooling`` () =
        withContext "adaptive-pin" (fun context _ ->
            let env = [ "FSION_WARM_DEPTH", "2"; "FSION_MAX_WARM_DEPTH", "4"; "FSION_WARM_DECAY_MS", "0" ]
            let warm = context.Run([ "warmup" ], timeoutMs = 120000, extraEnv = env)
            Assert.True(warm.ExitCode = 0, warm.Stderr)

            let initial = context.MetricsOrFail(60000)
            Assert.Equal(2, initial.PoolTarget)
            Assert.Equal(2, initial.PoolWarm)

            let burst =
                [| for tag in [ "P1"; "P2"; "P3"; "P4" ] ->
                       Task.Run(fun () ->
                           context.Run(
                               [ "-e"; sprintf "System.Threading.Thread.Sleep 200\nSystem.Console.Write(\"%s\")" tag ],
                               timeoutMs = 60000,
                               extraEnv = env
                           )) |]

            for task in burst do
                Assert.True(task.GetAwaiter().GetResult().ExitCode = 0)

            let after = context.MetricsOrFail(60000)
            Assert.Equal(2, after.PoolTarget)

            use pinnedStatus = statusJson context env
            Assert.Equal(2, pinnedStatus.RootElement.GetProperty("warmTarget").GetInt32())
            Assert.Equal(2, pinnedStatus.RootElement.GetProperty("warmMax").GetInt32())

            withContext "adaptive-pin-zero" (fun zeroContext _ ->
                let zeroEnv = [ "FSION_WARM_DEPTH", "0" ]
                let zeroWarm = zeroContext.Run([ "warmup" ], timeoutMs = 120000, extraEnv = zeroEnv)
                Assert.Equal(0, zeroWarm.ExitCode)
                Assert.Contains("warm=False", zeroWarm.Stdout)

                let zeroBefore = zeroContext.MetricsOrFail(30000)
                Assert.Equal(0, zeroBefore.PoolTarget)
                Assert.Equal(0, zeroBefore.PoolWarm)

                let cold = zeroContext.Run([ "-e"; "System.Console.Write(\"cold\")" ], timeoutMs = 120000, extraEnv = zeroEnv)
                Assert.True(cold.ExitCode = 0, cold.Stderr)
                Assert.Equal("cold", cold.Stdout)

                let zeroAfter = zeroContext.MetricsOrFail(30000)
                Assert.Equal(0, zeroAfter.PoolTarget)
                Assert.Equal(0, zeroAfter.PoolWarm)
                Assert.True(zeroAfter.ColdClaims > zeroBefore.ColdClaims)

                use zeroStatus = statusJson zeroContext zeroEnv
                Assert.Equal(0, zeroStatus.RootElement.GetProperty("warmTarget").GetInt32())
                Assert.Equal(0, zeroStatus.RootElement.GetProperty("warmMax").GetInt32()))

            withContext "adaptive-pin-clamped" (fun clampContext _ ->
                let clampEnv = [ "FSION_WARM_DEPTH", "9"; "FSION_MAX_WARM_DEPTH", "99"; "FSION_WARM_DECAY_MS", "0" ]
                let clamped = clampContext.Run([ "--pool-size"; "2"; "warmup" ], timeoutMs = 120000, extraEnv = clampEnv)
                Assert.True(clamped.ExitCode = 0, clamped.Stderr)

                use clampedStatus = statusJson clampContext clampEnv
                Assert.Equal(2, clampedStatus.RootElement.GetProperty("poolSize").GetInt32())
                Assert.Equal(2, clampedStatus.RootElement.GetProperty("warmTarget").GetInt32())
                Assert.Equal(2, clampedStatus.RootElement.GetProperty("warmMax").GetInt32())))
