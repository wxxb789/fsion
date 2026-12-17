module Fsion.Tests.LoadGraphTests

open System
open System.IO
open Xunit
open Fsion.Tests.TestInfra

let private preludeEnv (path: string) = [ "FSION_PRELUDE", path ]

[<Fact>]
let ``editing a transitively loaded file refreshes the warm pool without a daemon restart`` () =
    withContext "load-graph-refresh" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let library = Path.Combine(directory, "lib.fsx")
        let nested = Path.Combine(directory, "nested.fsx")

        writeFile directory "prelude.fsx" "#load \"lib.fsx\"\n"
        writeFile
            directory
            "lib.fsx"
            "module Lib\n\n#load \"nested.fsx\"\n\nlet version = Nested.version\n"
        writeFile directory "nested.fsx" "module Nested\n\nlet version = \"v1\"\n"

        let environment = preludeEnv prelude
        let first = context.Run([ "-e"; "printfn \"dep=%s\" Lib.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("dep=v1", first.Stdout.Trim())

        let pidBefore = context.DaemonPid(extraEnv = environment)
        Assert.True(pidBefore.IsSome)

        writeFile directory "nested.fsx" "module Nested\n\nlet version = \"v2\"\n"

        let second = context.Run([ "-e"; "printfn \"dep=%s\" Lib.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("dep=v2", second.Stdout.Trim())
        Assert.Equal(pidBefore, context.DaemonPid(extraEnv = environment)))

[<Fact>]
let ``editing the prelude itself still refreshes alongside the graph`` () =
    withContext "load-graph-root" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile directory "prelude.fsx" "let rootValue = \"root-1\"\n"
        let first = context.Run([ "-e"; "printfn \"%s\" rootValue" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("root-1", first.Stdout.Trim())

        writeFile directory "prelude.fsx" "let rootValue = \"root-2\"\n"
        let second = context.Run([ "-e"; "printfn \"%s\" rootValue" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("root-2", second.Stdout.Trim()))

[<Fact>]
let ``a cyclic load graph terminates without hanging or killing the daemon`` () =
    withContext "load-graph-cycle" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile directory "prelude.fsx" "#load \"cycle-a.fsx\"\n"
        writeFile directory "cycle-a.fsx" "#load \"cycle-b.fsx\"\n\nlet a = 1\n"
        writeFile directory "cycle-b.fsx" "#load \"cycle-a.fsx\"\n\nlet b = 2\n"

        // The process must terminate (a hang fails runProcess); FSI may reject the cycle.
        let attempt = context.Run([ "-e"; "printfn \"cycle-ok\"" ], timeoutMs = 120000, extraEnv = environment)
        Assert.True(attempt.ExitCode = 0 || attempt.ExitCode = 1)

        let recovered =
            context.Run([ "--no-prelude"; "-e"; "printfn \"RECOVERED\"" ], timeoutMs = 120000, extraEnv = environment)

        Assert.Equal(0, recovered.ExitCode)
        Assert.Equal("RECOVERED", recovered.Stdout.Trim()))

[<Fact>]
let ``triple-quoted and multi-file load directives stay in the dependency graph`` () =
    withContext "load-graph-forms" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")

        writeFile
            directory
            "prelude.fsx"
            ("#load \"\"\"forms-a.fsx\"\"\"\n"
             + "#load \"forms-b.fsx\" \"forms-c.fsx\"\n")

        writeFile directory "forms-a.fsx" "module FormsA\n\nlet value = \"a1\"\n"
        writeFile directory "forms-b.fsx" "module FormsB\n\nlet value = \"b1\"\n"
        writeFile directory "forms-c.fsx" "module FormsC\n\nlet value = \"c1\"\n"

        let environment = preludeEnv prelude

        let first =
            context.Run(
                [ "-e"; "printfn \"%s|%s|%s\" FormsA.value FormsB.value FormsC.value" ],
                timeoutMs = 240000,
                extraEnv = environment
            )

        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("a1|b1|c1", first.Stdout.Trim())

        writeFile directory "forms-c.fsx" "module FormsC\n\nlet value = \"c2\"\n"

        let second =
            context.Run(
                [ "-e"; "printfn \"%s|%s|%s\" FormsA.value FormsB.value FormsC.value" ],
                timeoutMs = 240000,
                extraEnv = environment
            )

        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("a1|b1|c2", second.Stdout.Trim()))

[<Fact>]
let ``regular string escapes resolve load targets and refresh on edit`` () =
    withContext "load-graph-escapes" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile directory "prelude.fsx" "#load \"\\u006cib.fsx\"\n"
        writeFile directory "lib.fsx" "module Lib\n\nlet version = \"v1\"\n"

        let first = context.Run([ "-e"; "printfn \"dep=%s\" Lib.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("dep=v1", first.Stdout.Trim())

        let pidBefore = context.DaemonPid(extraEnv = environment)
        Assert.True(pidBefore.IsSome)

        writeFile directory "lib.fsx" "module Lib\n\nlet version = \"v2\"\n"

        let second = context.Run([ "-e"; "printfn \"dep=%s\" Lib.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("dep=v2", second.Stdout.Trim())
        Assert.Equal(pidBefore, context.DaemonPid(extraEnv = environment)))

[<Fact>]
let ``include directories resolve load targets and refresh on edit`` () =
    withContext "load-graph-include" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile directory "prelude.fsx" "#I \"lib\"\n#load \"dep.fsx\"\n"
        writeFile directory "lib/dep.fsx" "module Dep\n\nlet version = \"v1\"\n"

        let first = context.Run([ "-e"; "printfn \"dep=%s\" Dep.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("dep=v1", first.Stdout.Trim())

        let pidBefore = context.DaemonPid(extraEnv = environment)
        Assert.True(pidBefore.IsSome)

        writeFile directory "lib/dep.fsx" "module Dep\n\nlet version = \"v2\"\n"

        let second = context.Run([ "-e"; "printfn \"dep=%s\" Dep.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("dep=v2", second.Stdout.Trim())
        Assert.Equal(pidBefore, context.DaemonPid(extraEnv = environment)))

[<Fact>]
let ``include directories accumulate across sibling loads and refresh on edit`` () =
    withContext "load-graph-sibling-include" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile directory "prelude.fsx" "#load \"setup.fsx\"\n#load \"consumer.fsx\"\n"
        writeFile directory "setup.fsx" "#I \"lib\"\n"
        writeFile directory "consumer.fsx" "module Sibling\n\n#load \"dep.fsx\"\n\nlet version = Dep.version\n"
        writeFile directory "lib/dep.fsx" "module Dep\n\nlet version = \"v1\"\n"

        let first = context.Run([ "-e"; "printfn \"dep=%s\" Sibling.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("dep=v1", first.Stdout.Trim())

        let pidBefore = context.DaemonPid(extraEnv = environment)
        Assert.True(pidBefore.IsSome)

        writeFile directory "lib/dep.fsx" "module Dep\n\nlet version = \"v2\"\n"

        let second = context.Run([ "-e"; "printfn \"dep=%s\" Sibling.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("dep=v2", second.Stdout.Trim())
        Assert.Equal(pidBefore, context.DaemonPid(extraEnv = environment)))

[<Fact>]
let ``block comments do not contribute include directories to the load graph`` () =
    withContext "load-graph-comment" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile directory "prelude.fsx" "(*\n#I \"decoy\"\n*)\n#I \"actual\"\n#load \"dep.fsx\"\n"
        writeFile directory "actual/dep.fsx" "module Dep\n\nlet version = \"actual-1\"\n"
        writeFile directory "decoy/dep.fsx" "module Dep\n\nlet version = \"decoy-1\"\n"

        let first = context.Run([ "-e"; "printfn \"dep=%s\" Dep.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("dep=actual-1", first.Stdout.Trim())

        let pidBefore = context.DaemonPid(extraEnv = environment)
        Assert.True(pidBefore.IsSome)

        writeFile directory "actual/dep.fsx" "module Dep\n\nlet version = \"actual-2\"\n"

        let second = context.Run([ "-e"; "printfn \"dep=%s\" Dep.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("dep=actual-2", second.Stdout.Trim())
        Assert.Equal(pidBefore, context.DaemonPid(extraEnv = environment)))

[<Fact>]
let ``nested comments and triple-quoted strings do not contribute load directives`` () =
    withContext "load-graph-nested-comment" (fun context directory ->
        let prelude = Path.Combine(directory, "prelude.fsx")
        let environment = preludeEnv prelude

        writeFile
            directory
            "prelude.fsx"
            ("(* outer\n"
             + "(* nested *)\n"
             + "#load \"decoy.fsx\"\n"
             + "#I \"decoy\"\n"
             + "*)\n"
             + "let ignored = \"\"\"\n"
             + "#load \"decoy.fsx\"\n"
             + "#I \"decoy\"\n"
             + "\"\"\"\n"
             + "#I \"actual\"\n"
             + "#load \"dep.fsx\"\n")

        writeFile directory "actual/dep.fsx" "module Dep\n\nlet version = \"actual-1\"\n"
        writeFile directory "decoy/dep.fsx" "module Dep\n\nlet version = \"decoy-1\"\n"
        writeFile directory "decoy.fsx" "module Decoy\n\nlet value = \"decoy\"\n"

        let first = context.Run([ "-e"; "printfn \"dep=%s\" Dep.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(first.ExitCode = 0, first.Stderr)
        Assert.Equal("dep=actual-1", first.Stdout.Trim())

        let pidBefore = context.DaemonPid(extraEnv = environment)
        Assert.True(pidBefore.IsSome)

        writeFile directory "actual/dep.fsx" "module Dep\n\nlet version = \"actual-2\"\n"

        let second = context.Run([ "-e"; "printfn \"dep=%s\" Dep.version" ], timeoutMs = 240000, extraEnv = environment)
        Assert.True(second.ExitCode = 0, second.Stderr)
        Assert.Equal("dep=actual-2", second.Stdout.Trim())
        Assert.Equal(pidBefore, context.DaemonPid(extraEnv = environment)))
